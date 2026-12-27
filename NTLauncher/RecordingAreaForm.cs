using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace NTLauncher;

internal sealed partial class RecordingAreaForm : Form, IMessageFilter
{
    private readonly Rectangle desktop = SystemInformation.VirtualScreen;
    private readonly Bitmap? backdrop;
    private readonly PixelLoupe? pixelLoupe;
    private Bitmap? shadedDesktop;
    private (string Text, Rectangle Bounds) selectionHint;
    private (string Target, bool Fine, bool Chosen, int Index, int Count, string Text) snapHelp;
    private Bitmap FrozenDesktop => backdrop ?? throw new InvalidOperationException("长图编辑器没有桌面快照。");
    private CaptureWindows? windows;
    private Point? anchor;
    private long anchorTime;
    private (Point ScreenPoint, long Time)? snapClick;
    private Screen? dragDisplay;
    private CaptureTarget? hover;
    private Point hoverPoint;
    private bool fineSnap;
    private readonly List<CaptureTarget> snapLevels = [];
    private int snapIndex, snapWheelDelta;
    private bool levelChosen;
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
        backdrop = new Bitmap(desktop.Width, desktop.Height, PixelFormat.Format32bppPArgb);
        try
        {
            CaptureDesktopPixels();
        }
        catch { backdrop.Dispose(); throw; }
        InitializeCaptureTools(mode, foreground, allowScreenshots);
        UpdateHover(MousePosition);
        if (screenshotSettings.ShowPixelLoupe)
        {
            pixelLoupe = new PixelLoupe(FrozenDesktop, desktop.Location, screenshotSettings.CopyColorKey);
            Controls.Add(pixelLoupe);
        }
        modeButtons[CaptureMode.Recording].Enabled = allowRecording;
        ActiveControl = modeButtons[Mode];
        modeBar.LocationChanged += (_, _) => UpdateSelectionHint(MousePosition);
        VisibleChanged += (_, _) =>
        {
            if (Visible)
            {
                fineSnap = (ModifierKeys & Keys.Shift) != 0;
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
        // 选择层尚未显示，窗口层级与本次桌面快照一起冻结。切换“隐藏当前窗口”时也从这里刷新。
        var snapshot = CaptureWindows.Snapshot(desktop);
        // 从桌面取 RGB 后一次转为不透明的预乘位图，拖选时可按像素直接复制。
        using var pixels = new Bitmap(desktop.Width, desktop.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(pixels))
        {
            foreach (var screen in Screen.AllScreens)
            {
                var b = screen.Bounds;
                var source = PhysicalScreenBounds(b);
                var location = new Point(b.Left - desktop.Left, b.Top - desktop.Top);
                if (source.Size == b.Size)
                {
                    g.CopyFromScreen(source.Location, location, b.Size);
                    continue;
                }
                // 系统强制 DPI 虚拟化时，CopyFromScreen 仍读取物理像素，需映射回选区所用的坐标系。
                using var frame = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppRgb);
                using (var raw = Graphics.FromImage(frame)) { raw.CopyFromScreen(source.Location, Point.Empty, source.Size); }
                g.DrawImage(frame, new Rectangle(location, b.Size), new Rectangle(Point.Empty, source.Size), GraphicsUnit.Pixel);
            }
        }
        using var target = Graphics.FromImage(FrozenDesktop);
        target.CompositingMode = CompositingMode.SourceCopy;
        target.DrawImageUnscaled(pixels, 0, 0);
        windows = snapshot;
    }

    private Rectangle PhysicalScreenBounds(Rectangle bounds)
    {
        if (Application.HighDpiMode is HighDpiMode.PerMonitorV2 or HighDpiMode.PerMonitor) { return bounds; }
        var start = bounds.Location;
        var end = new Point(bounds.Right, bounds.Bottom);
        if (!LogicalToPhysicalPointForPerMonitorDPI(Handle, ref start) || !LogicalToPhysicalPointForPerMonitorDPI(Handle, ref end) ||
            end.X <= start.X || end.Y <= start.Y) { return bounds; }
        return Rectangle.FromLTRB(start.X, start.Y, end.X, end.Y);
    }
    [DllImport("user32.dll")] private static extern bool LogicalToPhysicalPointForPerMonitorDPI(IntPtr handle, ref Point point);

    private void UpdateHover(Point screenPoint, int wheelDelta = 0)
    {
        hoverPoint = screenPoint;
        var previousLeaf = snapLevels.Count == 0 ? null : snapLevels[^1];
        var window = windows?.At(screenPoint, Mode, fineSnap || levelChosen, snapLevels);
        if (!fineSnap && levelChosen)
        {
            // 松键后只要指针仍命中原层级就保持蓝框，包括从一个子控件移到同一容器内的另一个。
            // 必须核对快照中的对象，单看矩形会在移入遮挡它的弹窗时误保留旧选区。
            if (snapIndex < snapLevels.Count && ReferenceEquals(snapLevels[snapIndex], hover)) { return; }
            if (snapLevels.Count != 0) { window = snapLevels[0]; }
            snapLevels.Clear();
        }
        // 同一快照、同一命中项内的指针微移和按下复核，都要保留手动选中的层级。
        if (snapLevels.Count == 0 || !ReferenceEquals(previousLeaf, window))
        {
            snapIndex = Math.Max(0, snapLevels.Count - 1);
            snapWheelDelta = 0;
            levelChosen = false;
        }
        if (snapLevels.Count != 0)
        {
            if (wheelDelta != 0)
            {
                // 高精度滚轮累积满一格再切换，反向时丢弃上个方向未满一格的余量。
                if (Math.Sign(wheelDelta) != Math.Sign(snapWheelDelta)) { snapWheelDelta = 0; }
                snapWheelDelta += wheelDelta;
                int step = SystemInformation.MouseWheelScrollDelta;
                int next = Math.Clamp(snapIndex - snapWheelDelta / step, 0, snapLevels.Count - 1);
                if (next != snapIndex)
                {
                    snapIndex = next;
                    levelChosen = true;
                }
                snapWheelDelta %= step;
            }
            window = snapLevels[snapIndex];
        }
        if (window != null)
        {
            hover = window;
        }
        else if (hover is not { Kind: TargetKind.Display } || !hover.Bounds.Contains(screenPoint))
        {
            hover = CaptureTarget.Full(Screen.FromPoint(screenPoint));
        }
    }

    // 指针不动时也要切换蓝框。按下鼠标后锁定原目标，松开 Shift 不影响已经开始的点击或拖选。
    private void SetFineSnap(bool held)
    {
        if (fineSnap == held) { return; }
        fineSnap = held;
        snapWheelDelta = 0;
        if (Mode == CaptureMode.Screenshot && editing == null && anchor == null && Visible)
        {
            TrackSelectionPointer(hoverPoint);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey) { SetFineSnap(true); }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey) { SetFineSnap(false); }
        base.OnKeyUp(e);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        SetFineSnap((ModifierKeys & Keys.Shift) != 0);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        snapClick = null;
        base.OnDeactivate(e);
    }

    private const int ClickTolerance = 7;
    private bool HasDragArea => Math.Min(drag.Width, drag.Height) >= (Mode == CaptureMode.Screenshot ? 3 : 16);

    // 第一击在工作区，第二击在刚创建的画布。两个句柄之间没有系统双击消息，按系统时间和距离补判一次。
    private bool IsSecondSnapClick(Point screenPoint)
    {
        if (snapClick is not { } first || Environment.TickCount64 - first.Time > SystemInformation.DoubleClickTime)
        {
            return false;
        }
        var size = SystemInformation.DoubleClickSize;
        return new Rectangle(first.ScreenPoint.X - size.Width / 2, first.ScreenPoint.Y - size.Height / 2,
            size.Width, size.Height).Contains(screenPoint);
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint buttons, nint point);

    private bool ForwardSnapPress(Message message)
    {
        const int wmLeftDown = 0x0201, wmLeftDouble = 0x0203, wmRightDown = 0x0204, wmMiddleDown = 0x0207;
        if (message.Msg is not (wmLeftDown or wmLeftDouble or wmRightDown or wmMiddleDown) ||
            editing is not { Visible: true } canvas || message.HWnd == canvas.Handle) { return false; }
        if (message.Msg is not (wmLeftDown or wmLeftDouble) || Control.FromHandle(message.HWnd) is not { } receiver ||
            receiver.FindForm() != this || canvas.Tool != ScreenshotTool.Select || annotationMenu != null)
        {
            snapClick = null;
            return false;
        }
        int packed = unchecked((int)message.LParam);
        var screen = receiver.PointToScreen(new Point((short)packed, (short)(packed >> 16)));
        var local = canvas.PointToClient(screen);
        if (!IsSecondSnapClick(screen) || !canvas.ClientRectangle.Contains(local))
        {
            snapClick = null;
            return false;
        }
        // 首击后调整点或工具条可能刚好盖住原落点。只把同一双击的按下交给本画布，拖动、松开仍走原流程。
        SendMessage(canvas.Handle, wmLeftDown, message.WParam, (local.Y << 16) | (local.X & 0xffff));
        return true;
    }

    private Rectangle PreviewBounds()
    {
        // 轻点时保留窗口或桌面的预览，开始拖选才改画手动选区。
        bool dragging = anchor.HasValue && (Mode != CaptureMode.Screenshot || HasDragArea ||
            drag.Width >= ClickTolerance || drag.Height >= ClickTolerance);
        var bounds = dragging ? drag : hover?.Bounds ?? Rectangle.Empty;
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
        string text = anchor.HasValue ? $"{drag.Width} × {drag.Height}" : SelectionHelp();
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

    private string SelectionHelp()
    {
        if (Mode != CaptureMode.Screenshot) { return "拖动选区   ·   单击窗口   ·   Enter 整屏   ·   Esc 取消"; }
        string target = hover switch
        {
            { Kind: TargetKind.Window } => "窗口",
            { Kind: TargetKind.Area } part when part.Bounds != desktop => part.Title,
            _ => "桌面"
        };
        if (snapHelp.Target == target && snapHelp.Fine == fineSnap && snapHelp.Chosen == levelChosen &&
            snapHelp.Index == snapIndex && snapHelp.Count == snapLevels.Count) { return snapHelp.Text; }
        string finish = screenshotSettings.DoubleClickToFinish ? "   ·   双击完成" : "";
        string levels = fineSnap && snapLevels.Count > 1 ? $"   ·   滚轮选层 {snapIndex + 1}/{snapLevels.Count}" : "";
        string finer = (fineSnap, levelChosen) switch
        {
            (true, true) => "   ·   松开 Shift 保留选区",
            (false, true) => "   ·   按住 Shift 继续选层",
            _ when target == "桌面" => "",
            (true, false) => "   ·   松开 Shift 选整窗",
            _ => "   ·   按住 Shift 细选"
        };
        snapHelp = (target, fineSnap, levelChosen, snapIndex, snapLevels.Count,
            $"拖动选区   ·   单击{target}{finish}{levels}{finer}   ·   Enter 整屏   ·   Esc 取消");
        return snapHelp.Text;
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
        if (snapClick != null && ForwardSnapPress(m)) { return true; }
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
        anchorTime = Environment.TickCount64;
        if (Mode == CaptureMode.Screenshot) { UpdateHover(anchor.Value); }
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

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (Mode != CaptureMode.Screenshot || !fineSnap || editing != null || anchor.HasValue ||
            !Visible || !Enabled || !ClientRectangle.Contains(e.Location))
        {
            base.OnMouseWheel(e);
            return;
        }
        if (e is HandledMouseEventArgs handled) { handled.Handled = true; }
        TrackSelectionPointer(PointToScreen(e.Location), e.Delta);
    }

    private void TrackSelectionPointer(Point p, int wheelDelta = 0)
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
            UpdateHover(p, wheelDelta);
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
        if (HasDragArea)
        {
            Choice = CaptureTarget.Area(dragDisplay, drag);
        }
        else if (Math.Abs(end.X - start.X) < ClickTolerance && Math.Abs(end.Y - start.Y) < ClickTolerance)
        {
            // 截图认准按下时高亮的目标，窗口边缘轻微抖动不应选到背后。
            if (Mode != CaptureMode.Screenshot) { UpdateHover(end); }
            Choice = hover;
            if (Mode == CaptureMode.Screenshot && screenshotSettings.DoubleClickToFinish)
            {
                snapClick = (start, anchorTime);
            }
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
