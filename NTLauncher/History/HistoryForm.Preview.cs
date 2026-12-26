using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace NTLauncher.History;

internal sealed partial class HistoryForm
{
    private readonly System.Windows.Forms.Timer previewDelay = new() { Interval = 400 };
    private readonly System.Windows.Forms.Timer previewExit = new() { Interval = 260 };
    private HistoryPreview? preview;
    private int previewVersion;
    private bool previewLoading;

    private void CancelPreview()
    {
        CancelPendingPreview();
        ClosePreview();
    }

    private void CancelPendingPreview()
    {
        previewDelay.Stop();
        previewVersion++;
    }

    private void ClosePreview()
    {
        previewExit.Stop();
        var window = preview;
        preview = null;
        window?.Dispose();
    }

    private void DelayPreviewExit()
    {
        if (preview == null || preview.Interacting) { return; }
        previewExit.Stop();
        previewExit.Start();
    }

    private void KeepPreview()
    {
        previewExit.Stop();
        CancelPendingPreview();
    }

    private bool CanPreview(HistoryEntry item) =>
        !IsDisposed && !Disposing && Visible && !busy && !scrolling && pressed == default &&
        hover.Action == Command.Copy && hover.Image == item && pointer is Point point && Hit(point).Item == hover;

    private async void PreviewReady(object? sender, EventArgs e)
    {
        // 同时最多读取一张大图。上一张尚未完成时保留定时器，下一次只检查当前鼠标目标。
        if (previewLoading) { return; }
        previewDelay.Stop();
        if (hover.Image is not { } item || !CanPreview(item)) { return; }
        int version = previewVersion;
        previewLoading = true;
        Bitmap? image = null;
        try
        {
            var limit = new Size(P(760), P(720));
            Size originalSize = default;
            image = await Task.Run(() => item.Read(limit, out originalSize), lifetime.Token);
            // 文件读取期间可能已经换图、滚动、点击或关闭。旧请求不能把预览重新弹出来。
            if (version != previewVersion || !CanPreview(item)) { return; }
            var anchor = RectangleToScreen(Rectangle.Intersect(Viewport, Hit(pointer!.Value).Area));
            var work = Screen.FromRectangle(anchor).WorkingArea;
            int pad = P(5);
            var bounds = PreviewBounds(work, Bounds, anchor, image.Size, Horizontal, DeviceDpi);
            if (bounds.IsEmpty) { return; }

            ClosePreview();
            var window = new HistoryPreview(this, item, image, originalSize, pad) { Bounds = bounds };
            image = null; // 从这里开始由浮窗持有并释放位图。
            preview = window;
            window.Show(this);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException
            or ArgumentException or ExternalException or OutOfMemoryException or InvalidOperationException)
        {
            // 悬停是被动操作。图片被移动、损坏或失去访问权限时不打断浏览，主动操作仍由原入口报错。
            if (version == previewVersion) { CancelPreview(); }
        }
        finally
        {
            image?.Dispose();
            previewLoading = false;
        }
    }

    internal static Rectangle PreviewBounds(Rectangle work, Rectangle popup, Rectangle anchor, Size image,
        bool horizontal, int dpi)
    {
        int P(int n) => (int)Math.Round(n * dpi / 96d);
        int gap = P(12), frame = P(5) * 2;
        work.Inflate(-P(8), -P(8));
        int cx = anchor.Left + anchor.Width / 2, cy = anchor.Top + anchor.Height / 2;
        var best = Rectangle.Empty;
        long bestArea = 0;
        // 同样大小时，纵向列表优先在右侧显示，横向列表优先在上方显示。
        DockStyle[] order = horizontal
            ? [DockStyle.Top, DockStyle.Bottom, DockStyle.Right, DockStyle.Left]
            : [DockStyle.Right, DockStyle.Left, DockStyle.Top, DockStyle.Bottom];
        // 只适度放大小尺寸截图，普通截图用原始像素，超出可用范围时等比缩小。
        double zoom = Math.Clamp((double)P(480) / Math.Max(image.Width, image.Height), 1, 3);
        foreach (var side in order)
        {
            int w = work.Width, h = work.Height;
            switch (side)
            {
                case DockStyle.Right: w = work.Right - popup.Right - gap; break;
                case DockStyle.Left: w = popup.Left - work.Left - gap; break;
                case DockStyle.Top: h = popup.Top - work.Top - gap; break;
                case DockStyle.Bottom: h = work.Bottom - popup.Bottom - gap; break;
            }
            w = Math.Min(w, work.Width);
            h = Math.Min(h, work.Height);
            if (w <= frame || h <= frame) { continue; }
            double scale = Math.Min(zoom, Math.Min((double)(w - frame) / image.Width, (double)(h - frame) / image.Height));
            int width = Math.Max(1, (int)Math.Round(image.Width * scale)) + frame;
            int height = Math.Max(1, (int)Math.Round(image.Height * scale)) + frame;
            long area = (long)width * height;
            if (area <= bestArea) { continue; }
            int x = side switch
            {
                DockStyle.Right => popup.Right + gap,
                DockStyle.Left => popup.Left - gap - width,
                _ => Math.Clamp(cx - width / 2, work.Left, work.Right - width)
            };
            int y = side switch
            {
                DockStyle.Top => popup.Top - gap - height,
                DockStyle.Bottom => popup.Bottom + gap,
                _ => Math.Clamp(cy - height / 2, work.Top, work.Bottom - height)
            };
            var candidate = new Rectangle(x, y, width, height);
            if (!work.Contains(candidate) || candidate.IntersectsWith(popup)) { continue; }
            bestArea = area;
            best = candidate;
        }
        return best;
    }

    private sealed class HistoryPreview : Form
    {
        private readonly HistoryForm history;
        private Bitmap image;
        private readonly Size originalSize;
        private readonly int padding;
        private readonly ImageZoom zoomHint;
        private double zoom = 1;
        private PointF offset;
        private Point zoomAnchor;
        private Point? drag;
        private bool inside, readingOriginal;
        internal HistoryEntry Item { get; }
        internal bool Interacting => inside || drag.HasValue;
        private Rectangle View => Rectangle.Inflate(ClientRectangle, -padding, -padding);

        internal HistoryPreview(HistoryForm history, HistoryEntry item, Bitmap image, Size originalSize, int padding)
        {
            this.history = history;
            Item = item;
            this.image = image;
            this.originalSize = originalSize;
            this.padding = padding;
            Text = AccessibleName = AppIdentity.Caption("历史图片预览");
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            SetStyle(ControlStyles.Selectable, false);
            SetStyle(ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, true);
            BackColor = LauncherStyle.Paper;
            zoomHint = new ImageZoom(this, history.fonts.Secondary, ApplyZoom);
        }

        // 允许接收鼠标但不激活窗口，避免左键拖动导致历史窗失焦关闭。Esc 仍由历史窗处理。
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ClassStyle |= 0x20000 | 0x0008; // CS_DROPSHADOW | CS_DBLCLKS
                // 在创建时指定置顶。事后由 WinForms 设置 TopMost 会短暂激活预览，导致历史窗失焦关闭。
                p.ExStyle |= 0x08000000 | 0x80 | 0x08; // WS_EX_NOACTIVATE | TOOLWINDOW | TOPMOST
                return p;
            }
        }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyFloatingFrame(Handle);
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3;
            if (m.Msg == WM_MOUSEACTIVATE) { m.Result = MA_NOACTIVATE; return; }
            base.WndProc(ref m);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            inside = true;
            history.KeepPreview();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            inside = false;
            history.DelayPreviewExit();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            ZoomAt(e.Location, e.Delta);
            if (e is HandledMouseEventArgs handled) { handled.Handled = true; }
        }

        internal void ZoomAt(Point at, int delta)
        {
            if (delta == 0) { return; }
            history.KeepPreview();
            var area = View;
            double max = Math.Max(8, 2 * Math.Max((double)originalSize.Width / area.Width, (double)originalSize.Height / area.Height));
            zoomAnchor = new Point(Math.Clamp(at.X - area.Left, 0, area.Width), Math.Clamp(at.Y - area.Top, 0, area.Height));
            zoomHint.Wheel(zoom, delta, max, history.ReadZoomStep());
            if (zoomHint.Target > 1 && image.Size != originalSize && !readingOriginal)
            {
                _ = LoadOriginalAsync();
            }
        }

        private void ApplyZoom(double next)
        {
            // 先反算指针在原图中的位置，再以相同的点放大。平移量以窗口像素计，与后台切换原图无关。
            double ratio = next / zoom;
            double x = zoomAnchor.X - (zoomAnchor.X - offset.X) * ratio;
            double y = zoomAnchor.Y - (zoomAnchor.Y - offset.Y) * ratio;
            if (zoomHint.Target == 1 && zoom != 1)
            {
                // 拖动过的图片回到适屏时同步平移，避免最后一帧突然跳回中心。
                double remaining = (next - 1) / (zoom - 1);
                x = offset.X * remaining;
                y = offset.Y * remaining;
            }
            zoom = next;
            PanTo(x, y);
            ShowZoom();
        }

        private async Task LoadOriginalAsync()
        {
            // 普通悬停只保留适屏图。首次放大再读原图，离开后到达的位图立即释放。
            readingOriginal = true;
            Bitmap? original = null;
            try
            {
                original = await Task.Run(() => Item.Read());
                // 即使从原生滚轮消息进入，也只能在绘制线程替换和释放当前位图。
                void Replace()
                {
                    if (IsDisposed || Disposing || history.preview != this) { return; }
                    image.Dispose();
                    image = original;
                    original = null;
                    Invalidate();
                }
                if (InvokeRequired) { Invoke(Replace); }
                else { Replace(); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or ExternalException or OutOfMemoryException or InvalidOperationException)
            {
                // 原文件在预览期间被移走或更改时，仍可查看已经载入的图像。
            }
            finally { original?.Dispose(); readingOriginal = false; }
        }

        private void PanTo(double x, double y)
        {
            // 放大或缩小后都能把边角拖到视口中央，只保留一小段可见区域，避免整图被拖出框外。
            float Limit(double value, int size)
            {
                double scaled = size * zoom;
                double keep = Math.Min(LogicalToDeviceUnits(28), Math.Min(scaled, size) / 2);
                return (float)Math.Clamp(value, keep - scaled, size - keep);
            }
            offset = zoom == 1 ? PointF.Empty : new PointF(Limit(x, View.Width), Limit(y, View.Height));
            Invalidate();
        }

        private void ShowZoom()
        {
            // 100% 指打开预览时的适屏大小，原图异步载入不会改变倍率。按最后一次滚轮操作计时。
            Cursor = zoom == 1 ? Cursors.Default : Cursors.SizeAll;
            zoomHint.Show(zoom);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) { return; }
            history.KeepPreview();
            inside = true;
            bool interrupted = zoomHint.Stop();
            if (e.Clicks == 2)
            {
                drag = null;
                Capture = false;
                zoom = 1;
                offset = PointF.Empty;
                ShowZoom();
                return;
            }
            if (interrupted) { ShowZoom(); }
            drag = e.Location;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            inside = ClientRectangle.Contains(e.Location);
            if (drag is not Point from) { return; }
            drag = e.Location;
            if (zoom != 1) { PanTo(offset.X + e.X - from.X, offset.Y + e.Y - from.Y); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) { return; }
            inside = ClientRectangle.Contains(e.Location);
            drag = null;
            Capture = false;
            Invalidate();
            if (!inside) { history.DelayPreviewExit(); }
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture && drag.HasValue)
            {
                drag = null;
                Invalidate();
                if (!inside && !Disposing) { history.DelayPreviewExit(); }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var area = View;
            var g = e.Graphics;
            if (zoom == 1 && area.Size == image.Size)
            {
                g.DrawImageUnscaled(image, area.Location);
            }
            else
            {
                // 先裁剪到预览框，再按相同倍率反算源图区域，允许四边留白而不拉伸或复制大位图。
                var scaled = new RectangleF(area.Left + offset.X, area.Top + offset.Y,
                    (float)(area.Width * zoom), (float)(area.Height * zoom));
                var visible = RectangleF.Intersect(area, scaled);
                float sx = image.Width / scaled.Width, sy = image.Height / scaled.Height;
                var source = new RectangleF((visible.Left - scaled.Left) * sx, (visible.Top - scaled.Top) * sy,
                    visible.Width * sx, visible.Height * sy);
                g.InterpolationMode = drag.HasValue || zoomHint.Moving ? InterpolationMode.Bilinear : InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(image, visible, source, GraphicsUnit.Pixel);
            }
            zoomHint.Draw(g, area);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                zoomHint.Dispose();
                image.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
