using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace NTLauncher;

internal static class ImageFinish
{
    public const int ShadowPadding = 16;

    public static GraphicsPath Outline(Size size, int radius)
    {
        var path = new GraphicsPath();
        if (size.Width <= 0 || size.Height <= 0)
        {
            return path;
        }
        int r = Math.Clamp(radius, 0, Math.Min(size.Width, size.Height) / 2);
        if (r == 0)
        {
            path.AddRectangle(new Rectangle(Point.Empty, size));
            return path;
        }
        int diameter = r * 2;
        path.AddArc(0, 0, diameter, diameter, 180, 90);
        path.AddArc(size.Width - diameter, 0, diameter, diameter, 270, 90);
        path.AddArc(size.Width - diameter, size.Height - diameter, diameter, diameter, 0, 90);
        path.AddArc(0, size.Height - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void Shadow(Graphics graphics, Rectangle bounds, int radius)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }
        int r = Math.Clamp(radius, 0, Math.Min(bounds.Width, bounds.Height) / 2);
        var state = graphics.Save();
        try
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.CompositingMode = CompositingMode.SourceOver;
            // 阴影只需绘制边缘。跳过大截图实心区域，避免逐层覆盖数百万个不变像素。
            var inner = Rectangle.Inflate(bounds, -r - 1, -r - 1);
            if (inner.Width > 0 && inner.Height > 0)
            {
                graphics.ExcludeClip(inner);
            }
            bounds.Offset(0, 3);
            int previous = 0;
            for (int spread = 11; spread >= 0; spread--)
            {
                int target = (int)Math.Round(66 * Math.Exp(-(spread * spread) / 40.5));
                int alpha = (int)Math.Round((target - previous) * 255f / (255 - previous));
                previous = target;
                if (alpha <= 0)
                {
                    continue;
                }
                var layer = Rectangle.Inflate(bounds, spread, spread);
                using var path = Outline(layer.Size, r + spread);
                using var offset = new Matrix();
                offset.Translate(layer.X, layer.Y);
                path.Transform(offset);
                using var fill = new SolidBrush(Color.FromArgb(alpha, Color.Black));
                graphics.FillPath(fill, path);
            }
        }
        finally { graphics.Restore(state); }
    }

    public static Bitmap Render(Bitmap source, int radius, bool shadow)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (radius <= 0 && !shadow)
        {
            return (Bitmap)source.Clone();
        }
        int pad = shadow ? ShadowPadding : 0;
        var result = new Bitmap(checked(source.Width + 2 * pad), checked(source.Height + 2 * pad), PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(result);
            g.Clear(Color.Transparent);
            var image = new Rectangle(pad, pad, source.Width, source.Height);
            if (shadow)
            {
                Shadow(g, image, radius);
            }
            if (radius <= 0)
            {
                g.DrawImage(source, image, new Rectangle(Point.Empty, source.Size), GraphicsUnit.Pixel);
            }
            else
            {
                g.TranslateTransform(pad, pad);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                using var outline = Outline(source.Size, radius);
                using var pixels = new TextureBrush(source, WrapMode.Clamp);
                g.FillPath(pixels, outline);
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private static readonly SemaphoreSlim ClipboardQueue = new(1, 1);
    private static int pending;
    internal static bool HasPendingOutput => pending != 0;

    // 调用方持有独立快照直至完成。编码在后台执行，剪贴板操作按请求顺序回到原 STA 线程。
    private static async Task<bool> ExportAsync(Form owner, Func<Task> encode, Action? publish, Func<Task>? archive = null)
    {
        if (owner.IsDisposed || owner.Disposing || !owner.Enabled) { return false; }
        pending++;
        bool hideSelection = archive != null && owner is RecordingAreaForm { Visible: true };
        bool completed = false;
        try
        {
            // 选区已合成为独立快照。先收起全屏层再锁定输入，避免编码和归档之间重绘遮罩及工具条。
            if (hideSelection) { owner.Hide(); }
            owner.Enabled = false;
            var turn = publish == null ? null : ClipboardQueue.WaitAsync();
            try
            {
                await encode();
                if (turn != null) { await turn; }
                if (owner.IsDisposed || owner.Disposing) { return false; }
                publish?.Invoke();
            }
            finally
            {
                // 编码失败也须交还自己的顺序。磁盘写入和重试不能阻塞其它窗口使用剪贴板。
                if (turn != null) { await turn; ClipboardQueue.Release(); }
            }
            if (archive != null) { await archive(); }
            completed = !owner.IsDisposed && !owner.Disposing;
            return completed;
        }
        finally
        {
            pending--;
            if (!owner.IsDisposed && !owner.Disposing)
            {
                owner.Enabled = true;
                if (hideSelection && !completed) { owner.Show(); owner.Activate(); }
            }
        }
    }

    public static async Task<bool> CopyAsync(Form owner, Bitmap image, ScreenshotArchive? archive = null,
        Action<DataObject>? writeClipboard = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        using var png = new MemoryStream();
        writeClipboard ??= data => Clipboard.SetDataObject(data, true, 6, 80);
        return await ExportAsync(owner, () => EncodePngAsync(image, png), () => writeClipboard(ImageData(image, png)),
            archive == null ? null : () => WriteArchiveAsync(owner, image, archive, png));
    }

    internal static Task<bool> ArchiveAsync(Form owner, Bitmap image, ScreenshotArchive? archive) =>
        archive == null ? Task.FromResult(true) : ExportAsync(owner, () => Task.CompletedTask, null,
            () => WriteArchiveAsync(owner, image, archive));

    private static async Task WriteArchiveAsync(Form owner, Bitmap image, ScreenshotArchive archive, MemoryStream? encoded = null)
    {
        // 复制时直接复用 PNG。保存失败只重试磁盘写入，不重新显示选区或再次覆盖剪贴板。
        while (!owner.IsDisposed && !owner.Disposing)
        {
            try
            {
                await Task.Run(() => archive.Save(image, archive.CapturedAt, encoded));
                return;
            }
            catch (Exception ex)
            {
                if (owner.IsDisposed || owner.Disposing) { return; }
                if (MessageBox.Show(owner.Visible ? owner : null, "自动保存失败，取消将跳过本次自动保存。\n" + ex.GetBaseException().Message,
                    "截图并保存", MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning) != DialogResult.Retry) { return; }
            }
        }
    }

    private static Task EncodePngAsync(Bitmap image, Stream stream) =>
        Task.Run(() => image.Save(stream, ImageFormat.Png));

    private static DataObject ImageData(Bitmap image, MemoryStream png)
    {
        png.Position = 0;
        var content = new DataObject();
        // 同时提供传统位图和保留 alpha 的 PNG；图像由系统持有，关闭截图或贴图窗口后仍可粘贴。
        content.SetImage(image);
        content.SetData("PNG", false, png);
        return content;
    }

    public static async Task<bool> SaveAsync(Form owner, Bitmap image, bool copyAttachment, ScreenshotArchive? archive = null)
    {
        using var dialog = new SaveFileDialog
        {
            Title = copyAttachment ? "保存并复制图片文件" : "保存截图",
            Filter = "PNG 图片 (*.png)|*.png",
            DefaultExt = "png",
            AddExtension = true,
            FileName = $"截图_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png",
            OverwritePrompt = true,
            RestoreDirectory = true
        };
        if (dialog.ShowDialog(owner) != DialogResult.OK)
        {
            return false;
        }
        string destination = Path.GetFullPath(dialog.FileName);
        return await ExportAsync(owner, () => SavePngAsync(image, destination), copyAttachment ? CopyAttachment : null,
            archive == null ? null : () => WriteArchiveAsync(owner, image, archive));

        void CopyAttachment()
        {
            try
            {
                ClipboardTransfer.CopyFile(destination);
            }
            catch (Exception ex)
            {
                throw new IOException($"图片已保存到 {destination}，复制文件附件失败：{ex.GetBaseException().Message}");
            }
        }
    }

    internal static Task SavePngAsync(Bitmap image, string destination)
    {
        // 在对话框确认后立即记录文件版本，避免线程池排队期间的外部更改被覆盖。
        var existing = new FileInfo(destination);
        var previousTime = existing.Exists ? existing.LastWriteTimeUtc : (DateTime?)null;
        long previousSize = existing.Exists ? existing.Length : 0;
        return Task.Run(() => SavePng(image, existing, previousTime, previousSize));
    }

    private static void SavePng(Bitmap image, FileInfo existing, DateTime? previousTime, long previousSize)
    {
        string temporary = Path.Combine(existing.DirectoryName!, ".screenshot-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            // 先在同一目录完成 PNG 编码，再替换用户确认的文件。编码或写盘失败时保留原件。
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                image.Save(file, ImageFormat.Png);
                file.Flush(true);
            }
            existing.Refresh();
            if (previousTime.HasValue && (!existing.Exists || existing.LastWriteTimeUtc != previousTime || existing.Length != previousSize))
            {
                throw new IOException("保存过程中原文件已变化，请换一个文件名。");
            }
            File.Move(temporary, existing.FullName, previousTime.HasValue);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}

internal sealed class PinnedCaptureForm : Form
{
    internal Func<int> ReadZoomStep { get; init; } = static () => ImageZoom.DefaultStep;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    private readonly Bitmap image;
    private readonly ContextMenuStrip menu = new();
    private readonly Size initialSize;
    private readonly double maximumZoom;
    private readonly ImageZoom zoomHint;
    private readonly ZoomRaster raster = new();
    private bool zoomEnabled;
    private double zoom = 1;
    private Point anchorScreen;
    private PointF anchorFraction;
    private Rectangle lastVisible;
    private Point? grab;
    private Rectangle VisibleArea => Rectangle.Intersect(ClientRectangle, RectangleToClient(Screen.FromControl(this).WorkingArea));

    public PinnedCaptureForm(Bitmap source, Rectangle bounds, bool zoomEnabled = false, UiFontSize size = UiFontSize.Standard)
    {
        ArgumentNullException.ThrowIfNull(source);
        image = (Bitmap)source.Clone();
        zoomHint = new ImageZoom(this, UiFonts.For(size).Secondary, ApplyZoom);
        Text = AppIdentity.Caption("截图贴图");
        AccessibleName = Text;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(39, 42, 49);
        DoubleBuffered = true;
        ResizeRedraw = true;
        SetStyle(ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, true);
        Cursor = Cursors.SizeAll;
        // 显式允许小贴图，避免 Windows 首次显示时按系统最小窗口尺寸拉伸选区。
        MinimumSize = new Size(1, 1);
        Bounds = bounds;
        initialSize = Size;
        // 整窗双缓冲需要与显示尺寸相同的像素空间，限制单帧内存及超长图单边尺寸。
        maximumZoom = Math.Clamp(Math.Min(Math.Sqrt(32_000_000d / Width / Height), 32760d / Math.Max(Width, Height)), 1, 8);
        SetZoomEnabled(zoomEnabled);
        menu.Items.Add("复制图片", null, (_, _) => Run(false));
        menu.Items.Add("另存为…", null, (_, _) => Run(true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("关闭贴图", null, (_, _) => Close());
        ContextMenuStrip = menu;
    }

    internal void SetZoomEnabled(bool enabled)
    {
        if (IsDisposed || zoomEnabled == enabled) { return; }
        zoomEnabled = enabled;
        if (!enabled)
        {
            // 大贴图可能只有角落留在当前工作区，关闭开关时从可见区域还原，避免整张贴图移到屏幕外。
            var visible = VisibleArea;
            ResetZoom(new Point(visible.Left + visible.Width / 2, visible.Top + visible.Height / 2));
            zoomHint.Clear();
        }
    }

    private Size ScaledSize(double factor) => new(Math.Max(1, (int)Math.Round(initialSize.Width * factor)),
        Math.Max(1, (int)Math.Round(initialSize.Height * factor)));

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        const int WM_GETMINMAXINFO = 0x0024;
        if (m.Msg == WM_GETMINMAXINFO && zoomEnabled)
        {
            // 系统默认分别按屏幕限制窗口的宽和高，超宽截图会被压扁。只放宽本贴图的尺寸上限。
            var info = Marshal.PtrToStructure<MinMaxInfo>(m.LParam);
            var limit = ScaledSize(maximumZoom);
            info.MaxTrackSize = new Point(Math.Max(info.MaxTrackSize.X, limit.Width), Math.Max(info.MaxTrackSize.Y, limit.Height));
            Marshal.StructureToPtr(info, m.LParam, false);
        }
    }

    private void SetAnchor(Point point)
    {
        var screen = PointToScreen(point);
        if (anchorScreen == screen && point.X == (int)Math.Round(anchorFraction.X * Width) &&
            point.Y == (int)Math.Round(anchorFraction.Y * Height)) { return; }
        // 相同指针位置复用起始相对坐标，避免连续调整窗口时逐帧取整造成贴图漂移。
        anchorScreen = screen;
        anchorFraction = new PointF((float)point.X / Width, (float)point.Y / Height);
    }

    private void ResetZoom(Point point)
    {
        zoomHint.Stop();
        SetAnchor(point);
        ApplyZoom(1);
    }

    private void ApplyZoom(double factor)
    {
        var size = ScaledSize(factor);
        var at = new Point((int)Math.Round(anchorFraction.X * size.Width), (int)Math.Round(anchorFraction.Y * size.Height));
        // 直接定位避免 WinForms 在 WM_GETMINMAXINFO 之前先按桌面宽高截断目标尺寸。
        const uint keepZOrderAndFocus = 0x0004 | 0x0010;
        if (size != Size && !SetWindowPos(Handle, 0, anchorScreen.X - at.X, anchorScreen.Y - at.Y,
            size.Width, size.Height, keepZOrderAndFocus)) { zoomHint.Stop(); return; }
        zoom = factor;
        if (grab.HasValue) { grab = at; }
        zoomHint.Show(zoom, persistent: zoom > 1);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (!zoomEnabled || !Enabled || e.Delta == 0 || !ClientRectangle.Contains(e.Location)) { base.OnMouseWheel(e); return; }
        SetAnchor(e.Location);
        zoomHint.Wheel(zoom, e.Delta, maximumZoom, ReadZoomStep());
        if (e is HandledMouseEventArgs handled) { handled.Handled = true; }
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        if (zoomHint?.Text.Length > 0 && IsHandleCreated && VisibleArea != lastVisible) { Invalidate(); }
    }
    private async void Run(bool save)
    {
        if (!Enabled || IsDisposed) { return; }
        try
        {
            // 贴图仍会被 WM_PAINT 读取，后台编码不能和窗体共用同一个 GDI+ 对象。
            using var snapshot = (Bitmap)image.Clone();
            if (save) { await ImageFinish.SaveAsync(this, snapshot, false); }
            else { await ImageFinish.CopyAsync(this, snapshot); }
        }
        catch (Exception ex)
        {
            if (!IsDisposed) { MessageBox.Show(this, ex.GetBaseException().Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Information); }
        }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        if (!zoomHint.Moving) { raster.Release(); }
        if (!zoomHint.Moving || !raster.Draw(e.Graphics, image, BackColor, ClientRectangle))
        {
            e.Graphics.InterpolationMode = zoomHint.Moving ? InterpolationMode.Bilinear : InterpolationMode.HighQualityBilinear;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
            e.Graphics.DrawImage(image, ClientRectangle, new Rectangle(Point.Empty, image.Size), GraphicsUnit.Pixel);
        }
        if (zoomHint.Text.Length > 0)
        {
            // 贴图可能部分移出工作区，比例提示仍放在可见部分的右下角。复制和另存为只读取原图。
            lastVisible = VisibleArea;
            zoomHint.Draw(e.Graphics, lastVisible);
        }
        base.OnPaint(e);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            if (zoomEnabled && e.Clicks == 2)
            {
                grab = null;
                Capture = false;
                ResetZoom(e.Location);
                return;
            }
            if (zoomHint.Stop()) { zoomHint.Show(zoom, zoom > 1); }
            grab = e.Location;
            Capture = true;
        }
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (grab is Point p)
        {
            var cursor = MousePosition;
            if (zoomHint.Moving) { anchorScreen = cursor; }
            Location = new Point(cursor.X - p.X, cursor.Y - p.Y);
        }
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
        {
            grab = null;
            Capture = false;
        }
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture)
        {
            grab = null;
        }
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            Close();
            return true;
        }
        if (keyData == (Keys.Control | Keys.C))
        {
            Run(false);
            return true;
        }
        if (keyData == (Keys.Control | Keys.S))
        {
            Run(true);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            menu.Dispose();
            raster.Dispose();
            zoomHint.Dispose();
            image.Dispose();
        }
        base.Dispose(disposing);
    }
}
