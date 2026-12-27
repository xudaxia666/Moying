using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Drawing.Imaging;
using ScreenRecorderLib;

namespace NTLauncher;

internal enum TargetKind
{
    Display = 1, Area = 2, Window = 3
}

internal sealed record CaptureTarget(TargetKind Kind, string Device, Rectangle Bounds, IntPtr Window, int Pid, string Title)
{
    public static CaptureTarget Full(Screen s) => new(TargetKind.Display, s.DeviceName, s.Bounds, IntPtr.Zero, 0, "整屏");
    public static CaptureTarget Area(Screen s, Rectangle bounds) => new(TargetKind.Area, s.DeviceName, bounds, IntPtr.Zero, 0, "区域");
    public string SizeText => $"{Bounds.Width} × {Bounds.Height}";
    public static IReadOnlyList<CaptureTarget> Windows()
    {
        var list = new List<CaptureTarget>();
        var allowed = Recorder.GetWindows().Where(w => w.Pid != Environment.ProcessId && !string.IsNullOrWhiteSpace(w.Title))
            .GroupBy(w => w.Handle).ToDictionary(g => g.Key, g => g.First());
        // 枚举实际 Z 顺序；选择层显示后仍能识别它下方原有的窗口。
        EnumWindows((h, _) =>
        {
            if (!allowed.TryGetValue(h, out var w) || IsIconic(h))
            {
                return true;
            }
            if (DwmGetWindowAttribute(h, 9, out var r, Marshal.SizeOf<WinRect>()) != 0 && !GetWindowRect(h, out r))
            {
                return true;
            }
            var bounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            GetWindowThreadProcessId(h, out int owner);
            if (owner != Environment.ProcessId && owner > 0 && bounds.Width >= 16 && bounds.Height >= 16)
            {
                list.Add(new(TargetKind.Window, Screen.FromRectangle(bounds).DeviceName, bounds, h, owner, w.Title));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }
    public bool WindowAvailable()
    {
        if (Window == IntPtr.Zero || !IsWindow(Window) || IsIconic(Window))
        {
            return false;
        }
        GetWindowThreadProcessId(Window, out var pid);
        return pid == Pid;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect
    {
        public int Left, Top, Right, Bottom;
    }
    private delegate bool Visit(IntPtr window, IntPtr arg);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Visit visitor, IntPtr arg);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out WinRect bounds);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out WinRect bounds, int size);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
}

internal sealed partial class RecordingAreaForm : Form, IMessageFilter
{
    private readonly Rectangle desktop = SystemInformation.VirtualScreen;
    private readonly Bitmap? backdrop;
    private readonly PixelLoupe? pixelLoupe;
    private Bitmap? shadedDesktop;
    private (string Text, Rectangle Bounds) selectionHint;
    private Bitmap FrozenDesktop => backdrop ?? throw new InvalidOperationException("长图编辑器没有桌面快照。");
    private IReadOnlyList<CaptureTarget> windows;
    private Point? anchor;
    private Screen? dragDisplay;
    private CaptureTarget? hover;
    private Rectangle drag;
    public CaptureTarget? Choice
    {
        get; private set;
    }

    public RecordingAreaForm(CaptureMode mode = CaptureMode.Recording, IntPtr foreground = default, bool allowScreenshots = true,
        bool allowRecording = true, ScreenshotSettings? settings = null, UiFontSize uiFontSize = UiFontSize.Standard)
    {
        screenshotSettings = settings ?? new();
        Text = AppIdentity.Caption("选择录制范围");
        AutoScaleMode = AutoScaleMode.None;
        Font = UiFonts.For(uiFontSize).Compact;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = desktop;
        TopMost = true;
        ShowInTaskbar = false;
        KeyPreview = true;
        Cursor = Cursors.Cross;
        DoubleBuffered = true;
        SetStyle(ControlStyles.Opaque, true);
        try
        {
            windows = CaptureTarget.Windows();
        }
        catch { windows = Array.Empty<CaptureTarget>(); }
        backdrop = new Bitmap(desktop.Width, desktop.Height, PixelFormat.Format32bppPArgb);
        try
        {
            CaptureDesktopPixels();
        }
        catch { backdrop.Dispose(); throw; }
        UpdateHover(Control.MousePosition);
        InitializeCaptureTools(mode, foreground, allowScreenshots);
        pixelLoupe = new PixelLoupe(FrozenDesktop, desktop.Location, screenshotSettings.CopyColorKey);
        Controls.Add(pixelLoupe);
        modeButtons[CaptureMode.Recording].Enabled = allowRecording;
        ActiveControl = modeButtons[Mode];
        modeBar.LocationChanged += (_, _) => UpdateSelectionHint(MousePosition);
        VisibleChanged += (_, _) =>
        {
            if (Visible)
            {
                UpdateHover(MousePosition);
                UpdateSelectionHint(MousePosition);
            }
        };
        Shown += (_, _) => Application.AddMessageFilter(this);
    }
    private void CaptureDesktopPixels()
    {
        shadedDesktop?.Dispose();
        shadedDesktop = null;
        // 从桌面取 RGB 后一次转为不透明的预乘位图，拖选时可按像素直接复制。
        using var pixels = new Bitmap(desktop.Width, desktop.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(pixels))
        {
            foreach (var screen in Screen.AllScreens)
            {
                var b = screen.Bounds;
                g.CopyFromScreen(b.Location, new Point(b.Left - desktop.Left, b.Top - desktop.Top), b.Size);
            }
        }
        using var target = Graphics.FromImage(FrozenDesktop);
        target.CompositingMode = CompositingMode.SourceCopy;
        target.DrawImageUnscaled(pixels, 0, 0);
    }
    private void UpdateHover(Point screenPoint)
    {
        var window = windows.FirstOrDefault(w => w.Bounds.Contains(screenPoint));
        if (window != null)
        {
            hover = window;
        }
        else if (hover is not { Kind: TargetKind.Display } || !hover.Bounds.Contains(screenPoint))
        {
            hover = CaptureTarget.Full(Screen.FromPoint(screenPoint));
        }
    }

    private Rectangle PreviewBounds()
    {
        var bounds = anchor.HasValue ? drag : hover?.Bounds ?? Rectangle.Empty;
        bounds.Offset(-desktop.Left, -desktop.Top);
        return Rectangle.Intersect(bounds, ClientRectangle);
    }

    private void UpdateSelectionHint(Point screenPoint)
    {
        UpdatePixelLoupe(screenPoint);
        if (editing != null || (anchor.HasValue && Mode != CaptureMode.Recording))
        {
            if (!selectionHint.Bounds.IsEmpty)
            {
                Invalidate(selectionHint.Bounds);
                selectionHint = default;
            }
            return;
        }
        var work = Screen.FromPoint(screenPoint).WorkingArea;
        string text = anchor.HasValue ? $"{drag.Width} × {drag.Height}" : "拖动选区   ·   单击窗口   ·   Enter 整屏   ·   Esc 取消";
        var size = text == selectionHint.Text ? selectionHint.Bounds.Size : TextRenderer.MeasureText(text, Font) + new Size(24, 14);
        var bounds = new Rectangle(work.Left - desktop.Left + (work.Width - size.Width) / 2, modeBar.Bottom + ScalePx(5), size.Width, size.Height);
        if (selectionHint == (text, bounds))
        {
            return;
        }
        if (!selectionHint.Bounds.IsEmpty && selectionHint.Bounds != bounds)
        {
            Invalidate(selectionHint.Bounds);
        }
        selectionHint = (text, bounds);
        Invalidate(bounds);
    }

    private bool UpdatePixelLoupe(Point screenPoint)
    {
        if (pixelLoupe == null || IsDisposed || Disposing)
        {
            return false;
        }
        var display = Screen.FromPoint(screenPoint).Bounds;
        var point = new Point(screenPoint.X - desktop.Left, screenPoint.Y - desktop.Top);
        if (!Visible || annotationMenu != null || Mode == CaptureMode.Recording || !display.Contains(screenPoint) || !ClientRectangle.Contains(point))
        {
            pixelLoupe.Hide();
            return false;
        }
        var avoid = annotationBar.Visible ? annotationBar.Bounds : Rectangle.Empty;
        pixelLoupe.ShowSample(screenPoint, display, editing != null ? range.Size : PreviewBounds().Size, avoid);
        return true;
    }

    bool IMessageFilter.PreFilterMessage(ref Message m)
    {
        if (DocumentInput(ref m)) { return true; }
        const int wmMouseMove = 0x0200, wmLeftDown = 0x0201;
        // 菜单打开时再点入口只收起，点画布不穿透画下一笔。点别的工具仍然一次切换。
        if (m.Msg == wmLeftDown && (annotationMenu?.Trigger ?? dismissedTrigger) is { } trigger)
        {
            dismissedTrigger = null;
            if (m.HWnd == trigger.Handle || m.HWnd == editing?.Handle)
            {
                annotationMenu?.Close();
                return true;
            }
        }
        // 子画布和工具条各自接收鼠标消息，光标经过它们时也要更新取色，同时让原控件继续处理操作。
        if (m.Msg == wmMouseMove && pixelLoupe != null && Visible && Mode != CaptureMode.Recording && m.HWnd != Handle &&
            Control.FromChildHandle(m.HWnd) is Control child && Contains(child))
        {
            TrackSelectionPointer(MousePosition);
        }
        return false;
    }

    private void InvalidateRangeChange(Rectangle previous, Rectangle next)
    {
        if (previous == next)
        {
            return;
        }
        bool shadow = adjusting && shade.Checked;
        int padding = shadow ? ImageFinish.ShadowPadding + radius.Value + ScalePx(1) : ScalePx(2) + 1;
        // 缩放会改变圆角阴影的轮廓，固定一侧的角也可能需要重画。
        if (!previous.IntersectsWith(next) || (shadow && previous.Size != next.Size) ||
            previous.Width <= 0 || previous.Height <= 0 || next.Width <= 0 || next.Height <= 0)
        {
            foreach (var r in new[] { previous, next })
            {
                if (r.Width > 0 && r.Height > 0)
                {
                    Invalidate(Rectangle.Inflate(r, padding, padding));
                }
            }
            return;
        }
        // 两次选区重合时，只有移动的边及其扫过的区域会改变明暗或边框。
        var span = Rectangle.Union(previous, next);
        void Edge(int oldEdge, int newEdge, bool vertical)
        {
            if (oldEdge == newEdge)
            {
                return;
            }
            int start = Math.Min(oldEdge, newEdge), end = Math.Max(oldEdge, newEdge);
            var strip = vertical ? Rectangle.FromLTRB(start, span.Top, end, span.Bottom)
                : Rectangle.FromLTRB(span.Left, start, span.Right, end);
            Invalidate(Rectangle.Inflate(strip, padding, padding));
        }
        Edge(previous.Left, next.Left, true);
        Edge(previous.Right, next.Right, true);
        Edge(previous.Top, next.Top, false);
        Edge(previous.Bottom, next.Bottom, false);
    }
    private void SetDrag(Point point)
    {
        if (anchor is not Point start || dragDisplay == null)
        {
            return;
        }
        var b = Mode == CaptureMode.Screenshot ? desktop : dragDisplay.Bounds;
        int x = Math.Clamp(point.X, b.Left, b.Right), y = Math.Clamp(point.Y, b.Top, b.Bottom);
        int width = Math.Abs(x - start.X), height = Math.Abs(y - start.Y);
        if (Mode == CaptureMode.Recording)
        {
            width -= width % 2;
            height -= height % 2;
        }
        drag = new Rectangle(Math.Min(start.X, x), Math.Min(start.Y, y), width, height);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (editing != null)
        {
            return;
        }
        if (e.Button == MouseButtons.Right)
        {
            Close();
            return;
        }
        if (e.Button != MouseButtons.Left)
        {
            return;
        }
        var previous = PreviewBounds();
        anchor = PointToScreen(e.Location);
        dragDisplay = Screen.FromPoint(anchor.Value);
        Capture = true;
        SetDrag(anchor.Value);
        InvalidateRangeChange(previous, PreviewBounds());
        UpdateSelectionHint(anchor.Value);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        TrackSelectionPointer(PointToScreen(e.Location));
    }

    private void TrackSelectionPointer(Point p)
    {
        if (adjusting)
        {
            UpdateDrag(p);
            UpdatePixelLoupe(p);
            return;
        }
        if (editing != null)
        {
            UpdatePixelLoupe(p);
            return;
        }
        var previous = PreviewBounds();
        if (anchor.HasValue)
        {
            SetDrag(p);
        }
        else
        {
            UpdateHover(p);
        }
        InvalidateRangeChange(previous, PreviewBounds());
        UpdateSelectionHint(p);
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (adjusting)
        {
            FinishAdjustment(PointToScreen(e.Location));
            return;
        }
        if (e.Button != MouseButtons.Left || anchor is not Point start || dragDisplay == null)
        {
            return;
        }
        var end = PointToScreen(e.Location);
        SetDrag(end);
        Capture = false;
        anchor = null;
        int minimum = Mode == CaptureMode.Screenshot ? 3 : 16;
        if (drag.Width >= minimum && drag.Height >= minimum)
        {
            Choice = CaptureTarget.Area(dragDisplay, drag);
        }
        else if (Math.Abs(end.X - start.X) < 7 && Math.Abs(end.Y - start.Y) < 7)
        {
            UpdateHover(end);
            Choice = hover;
        }
        if (Choice != null)
        {
            AcceptRange();
        }
        else
        {
            UpdateHover(end);
            UpdateSelectionHint(end);
            Invalidate();
        }
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (annotationMenu is { Visible: true } menu && keyData == Keys.Escape)
        {
            menu.Close(ToolStripDropDownCloseReason.Keyboard);
            return true;
        }
        if (Control.FromChildHandle(msg.HWnd) is TextBoxBase || ContainsEditingText())
        {
            return base.ProcessCmdKey(ref msg, keyData);
        }
        if (DocumentKey(keyData)) { return true; }
        var copyKey = screenshotSettings.CopyColorKey;
        if (!copyKey.Empty && copyKey.Key == (keyData & Keys.KeyCode) && Shortcut.FromKeyData(keyData) == copyKey &&
            UpdatePixelLoupe(MousePosition))
        {
            // 取色也可单独使用。无论复制成功还是失败，都继续当前悬停、拖选或调整。
            pixelLoupe!.CopyColor();
            return true;
        }
        if (keyData == Keys.Escape)
        {
            Choice = null;
            Close();
            return true;
        }
        if (keyData == Keys.Enter)
        {
            // 初始焦点在当前模式上，此时 Enter 应选整屏；切到其他按钮时仍可用 Enter 操作按钮。
            if (Control.FromChildHandle(msg.HWnd) is Button button && button.Focused &&
                (editing != null || button != modeButtons[Mode]))
            {
                button.PerformClick();
                return true;
            }
            if (editing != null)
            {
                FinishScreenshot();
                return true;
            }
            Capture = false;
            anchor = null;
            Choice = CaptureTarget.Full(Screen.FromPoint(Control.MousePosition));
            AcceptRange();
            return true;
        }
        if (editing != null)
        {
            if (keyData == (Keys.Control | Keys.Z))
            {
                editing.Undo();
                return true;
            }
            if (keyData == (Keys.Control | Keys.S))
            {
                RunImageAction(ImageAction.Save);
                return true;
            }
            if (keyData == (Keys.Control | Keys.C))
            {
                FinishScreenshot();
                return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        if (documentViewport != null)
        {
            base.OnPaint(e);
            return;
        }
        var g = e.Graphics;
        var clip = Rectangle.Intersect(e.ClipRectangle, new Rectangle(Point.Empty, FrozenDesktop.Size));
        if (clip.Width <= 0 || clip.Height <= 0)
        {
            return;
        }
        if (shadedDesktop == null)
        {
            // 桌面快照在选区移动期间固定，遮罩只须在每份快照上合成一次。
            shadedDesktop = (Bitmap)FrozenDesktop.Clone();
            using var background = Graphics.FromImage(shadedDesktop);
            using var shade = new SolidBrush(Color.FromArgb(110, Color.Black));
            background.FillRectangle(shade, 0, 0, shadedDesktop.Width, shadedDesktop.Height);
        }
        var selection = editing == null ? PreviewBounds() : adjusting ? range : Rectangle.Empty;
        var inside = Rectangle.Intersect(clip, selection);
        var state = g.Save();
        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        if (inside.Width <= 0 || inside.Height <= 0)
        {
            g.DrawImage(shadedDesktop, clip, clip, GraphicsUnit.Pixel);
        }
        else
        {
            // 按原像素复制各区域，大选区内部无需先画一遍暗背景。
            void Dim(Rectangle part)
            {
                if (part.Width > 0 && part.Height > 0)
                {
                    g.DrawImage(shadedDesktop, part, part, GraphicsUnit.Pixel);
                }
            }
            Dim(Rectangle.FromLTRB(clip.Left, clip.Top, clip.Right, inside.Top));
            Dim(Rectangle.FromLTRB(clip.Left, inside.Bottom, clip.Right, clip.Bottom));
            Dim(Rectangle.FromLTRB(clip.Left, inside.Top, inside.Left, inside.Bottom));
            Dim(Rectangle.FromLTRB(inside.Right, inside.Top, clip.Right, inside.Bottom));
            g.DrawImage(FrozenDesktop, inside, inside, GraphicsUnit.Pixel);
        }
        g.Restore(state);
        if (editing != null)
        {
            PaintSelection(g);
            return;
        }
        if (selection.Width > 0 && selection.Height > 0)
        {
            using var border = new Pen(Color.FromArgb(51, 168, 255), Math.Max(2, DeviceDpi / 48f)) { Alignment = PenAlignment.Inset };
            g.DrawRectangle(border, selection);
        }
        if (!selectionHint.Bounds.IsEmpty && clip.IntersectsWith(selectionHint.Bounds))
        {
            using var fill = new SolidBrush(CaptureStyle.Hud);
            g.FillRectangle(fill, selectionHint.Bounds);
            TextRenderer.DrawText(g, selectionHint.Text, Font, selectionHint.Bounds, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.PreserveGraphicsClipping);
        }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Application.RemoveMessageFilter(this);
            annotationMenu?.Close();
            redacting?.Cancel();
            hiddenWindow?.Dispose();
            output?.Dispose();
            hoverTips.Dispose();
            shadedDesktop?.Dispose();
            backdrop?.Dispose();
        }
        base.Dispose(disposing);
    }
}
