using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace NTLauncher;

internal enum CaptureMode
{
    Screenshot, Recording, Long
}
internal enum ImageAction
{
    None = 0, Copy = 1, Save = 2, Pin = 4, Extract = 5, Translate = 6, Long = 7
}

internal sealed partial class RecordingAreaForm
{
    private readonly FlowLayoutPanel modeBar = Strip(10), editBar = Strip(48), sizeBar = Strip(7);
    private readonly ToolTip hoverTips = new() { ShowAlways = true, InitialDelay = 230, ReshowDelay = 100 };
    private readonly Dictionary<CaptureMode, Button> modeButtons = new();
    private readonly List<(Panel Handle, int X, int Y)> handles = new();
    private readonly Dictionary<CaptureIcon, CaptureIconButton> iconButtons = new();
    private ToolbarPopup? annotationMenu;
    private Control? dismissedTrigger;
    private readonly Label dimension = new() { AutoSize = true }, radiusValue = new() { AutoSize = true };
    private readonly CaptureValueSlider radius = new(0, 48) { AccessibleName = "圆角半径" };
    private readonly CaptureSwitch shade = new(true) { Text = "阴影", AutoSize = true };
    private readonly CaptureSwitch hideWindow = new(false) { Text = "隐藏当前窗口", AutoSize = true };
    private ScreenshotCanvas? editing;
    private ScreenshotSettings screenshotSettings;
    internal ScreenshotArchive? Archive { get; init; }
    internal Action<DataObject>? WriteClipboard { get; init; }
    internal ScreenshotSettings? FinishedSettings { get; private set; }
    private Bitmap? output;
    private WindowHideLease? hiddenWindow;
    private Rectangle range, initialRange;
    private Point initialMouse;
    private int dragX, dragY;
    private bool adjusting;
    private CancellationTokenSource? redacting;
    internal CaptureMode Mode
    {
        get; private set;
    }
    internal ImageAction ActionTaken
    {
        get; private set;
    }
    // 屏幕像素坐标，表示贴图的显示范围或长截图的采集范围。
    internal Rectangle OutputBounds { get; private set; }
    internal Bitmap? TakeOutput()
    {
        var result = output;
        output = null;
        return result;
    }
    internal WindowHideLease? TakeWindowLease()
    {
        var result = hiddenWindow;
        hiddenWindow = null;
        return result;
    }
    private int ScalePx(int value) => Math.Max(1, LogicalToDeviceUnits(value));
    private static FlowLayoutPanel Strip(int gray) => new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, BackColor = Color.FromArgb(gray, gray, gray), ForeColor = Color.White, Cursor = Cursors.Default };
    private static void RoundControl(Control c, int rad)
    {
        if (c.Width <= 1 || c.Height <= 1)
        {
            return;
        }
        using var p = CaptureStyle.Rounded(new RectangleF(0, 0, c.Width, c.Height), Math.Min(rad, Math.Min(c.Width, c.Height) / 2f));
        var old = c.Region;
        c.Region = new Region(p);
        old?.Dispose();
    }
    private void InitializeCaptureTools(CaptureMode mode, IntPtr foreground, bool allowScreenshots)
    {
        Mode = mode;
        hiddenWindow = new WindowHideLease(foreground);
        foreach (var bar in new[] { modeBar, sizeBar, editBar })
        {
            bar.Padding = new Padding(ScalePx(4));
            Controls.Add(bar);
            bar.SizeChanged += (_, _) => RoundControl(bar, ScalePx(8));
        }
        var grip = new Label { Text = "⠿", AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Color.DarkGray, Cursor = Cursors.SizeAll };
        modeBar.Controls.Add(grip);
        Point? offset = null;
        grip.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) { offset = PointToClient(MousePosition) - new Size(modeBar.Location); grip.Capture = true; } };
        grip.MouseMove += (_, _) => { if (offset is Point p) { modeBar.Location = Fit(PointToClient(MousePosition) - new Size(p), modeBar.Size); Invalidate(); } };
        grip.MouseUp += (_, _) => { offset = null; grip.Capture = false; };
        foreach (var (kind, label) in new[] { (CaptureMode.Screenshot, "截图"), (CaptureMode.Recording, "录屏"), (CaptureMode.Long, "长截图") })
        {
            var b = new Button
            {
                Text = label,
                AccessibleName = label + "模式",
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Padding = new Padding(ScalePx(6), 0, ScalePx(6), 0),
                Margin = new Padding(1),
                Cursor = Cursors.Hand,
                Enabled = allowScreenshots || kind == CaptureMode.Recording
            };
            b.FlatAppearance.BorderSize = 0;
            b.Click += (_, _) => SwitchMode(kind);
            modeButtons.Add(kind, b);
            modeBar.Controls.Add(b);
        }
        hideWindow.ForeColor = Color.White;
        hideWindow.Enabled = hiddenWindow.Available;
        hideWindow.Anchor = AnchorStyles.Left;
        hoverTips.SetToolTip(hideWindow, hiddenWindow.Available ? "临时最小化唤起截图时的前台窗口" : "请在要隐藏的应用窗口中按截图快捷键");
        modeBar.Controls.Add(hideWindow);
        hideWindow.CheckedChanged += (_, _) => ChangeHiddenWindow();
        foreach (var c in new Control[] { dimension, new Label { Text = "圆角", AutoSize = true }, radius, radiusValue, shade })
        {
            c.Anchor = AnchorStyles.Left;
            c.ForeColor = Color.White;
            c.Margin = new Padding(ScalePx(4), 0, ScalePx(3), 0);
            sizeBar.Controls.Add(c);
        }
        radius.Size = new Size(ScalePx(78), ScalePx(22));
        radius.BackColor = sizeBar.BackColor;
        if (documentViewport == null)
        {
            radius.Value = screenshotSettings.CornerRadius;
            shade.Checked = screenshotSettings.Shadow;
        }
        radiusValue.Text = radius.Value.ToString();
        radius.ValueChanged += (_, _) => { radiusValue.Text = radius.Value.ToString(); ApplyCanvasCorners(); Invalidate(); };
        shade.CheckedChanged += (_, _) => Invalidate();
        AddIcon(CaptureIcon.Menu, "截图选项", b =>
        {
            if (documentViewport != null)
            {
                MenuAt(b, ("停止绘制", CaptureIcon.Pen, () => Use(ScreenshotTool.Select, false)), ("识别敏感文字并遮盖…", CaptureIcon.Mosaic, PreviewRedaction));
                return;
            }
            MenuAt(b, ("重新选区", CaptureIcon.Rectangle, ResetRange), ("移动选区", CaptureIcon.Menu, () => Use(ScreenshotTool.Select)),
                ("识别敏感文字并遮盖…", CaptureIcon.Mosaic, PreviewRedaction));
        });
        AddIcon(CaptureIcon.Shapes, "形状", _ => Use(lastShape));
        AddIcon(CaptureIcon.Arrow, "箭头", _ => Use(ScreenshotTool.Arrow));
        AddIcon(CaptureIcon.Pen, "画笔", _ => Use(ScreenshotTool.Pen));
        AddToolGroup(CaptureIcon.Number, "序号", "文本 / 序号", () => lastMark);
        Separator();
        AddToolGroup(CaptureIcon.Mosaic, "马赛克", "马赛克 / 高亮 / 水印 / 一键打码 / 消除打码 / 打码规则", () => lastEffect);
        Separator();
        AddIcon(CaptureIcon.Pin, "钉在桌面", _ => RunImageAction(ImageAction.Pin));
        AddIcon(CaptureIcon.Long, "长截图", _ => SwitchMode(CaptureMode.Long));
        AddIcon(CaptureIcon.Translate, "翻译", _ => RunImageAction(ImageAction.Translate));
        AddIcon(CaptureIcon.TextScan, "提取文字", _ => RunImageAction(ImageAction.Extract));
        Separator();
        AddIcon(CaptureIcon.Undo, "撤销 · Ctrl+Z", _ => editing?.Undo());
        AddIcon(CaptureIcon.Share, "分享", b => ShowAnnotationMenu(ImageShare.Menu(b,
            share => RunImageAction(ImageAction.Copy, share),
            message => hoverTips.Show(message, b, 0, b.Height, 3800))));
        AddIcon(CaptureIcon.Save, "保存 · Ctrl+S", _ => RunImageAction(ImageAction.Save));
        Separator();
        AddIcon(CaptureIcon.Cancel, "取消 · Esc", _ => { Choice = null; Close(); });
        AddIcon(CaptureIcon.Done, "完成 · 复制图片", _ => FinishScreenshot());
        InitializeAnnotationBar();
        foreach (var (x, y) in new[] { (-1, -1), (0, -1), (1, -1), (-1, 0), (1, 0), (-1, 1), (0, 1), (1, 1) })
        {
            var h = new Panel { Size = new Size(ScalePx(9), ScalePx(9)), Visible = false, Cursor = x == 0 ? Cursors.SizeNS : y == 0 ? Cursors.SizeWE : x == y ? Cursors.SizeNWSE : Cursors.SizeNESW };
            h.Paint += (_, e) => { e.Graphics.SmoothingMode = SmoothingMode.AntiAlias; using var p = new Pen(Color.DodgerBlue, ScalePx(1)); e.Graphics.FillEllipse(Brushes.White, 1, 1, h.Width - 3, h.Height - 3); e.Graphics.DrawEllipse(p, 1, 1, h.Width - 3, h.Height - 3); };
            using (var circle = new GraphicsPath())
            {
                circle.AddEllipse(0, 0, h.Width, h.Height);
                h.Region = new Region(circle);
            }
            Controls.Add(h);
            handles.Add((h, x, y));
            h.MouseDown += (_, e) =>
            {
                if (e.Button == MouseButtons.Left && editing != null) { BeginAdjustment(h.PointToScreen(e.Location), x, y); }
            };
        }
        editBar.Hide();
        sizeBar.Hide();
        modeBar.PerformLayout();
        MarkMode();
        var w = Screen.FromPoint(MousePosition).WorkingArea;
        modeBar.Location = Fit(new Point(w.Left - desktop.Left + (w.Width - modeBar.PreferredSize.Width) / 2, w.Top - desktop.Top + ScalePx(4)), modeBar.PreferredSize);
    }
    private void MarkMode()
    {
        Text = AppIdentity.Caption(Mode == CaptureMode.Recording ? "选择录制范围" : "截图工作区");
        foreach (var item in modeButtons)
        {
            item.Value.BackColor = item.Key == Mode ? Color.FromArgb(54, 54, 54) : modeBar.BackColor;
        }
    }
    private CaptureIconButton AddIcon(CaptureIcon icon, string name, Action<Button> action)
    {
        var b = new CaptureIconButton(icon, name, ScalePx(32));
        b.Click += (_, _) => action(b);
        editBar.Controls.Add(b);
        hoverTips.SetToolTip(b, name);
        iconButtons.TryAdd(icon, b);
        return b;
    }
    private void AddToolGroup(CaptureIcon group, string title, string options, Func<ScreenshotTool> current)
    {
        var primary = AddIcon(group, title, _ => Use(current()));
        var arrow = AddIcon(CaptureIcon.Chevron, options, owner => ShowToolChoices(owner, group));
        arrow.AccessibleRole = AccessibleRole.ButtonDropDown;
        primary.AccessibleDescription = arrow.AccessibleDescription = "按 ↓ 展开" + options;
        hoverTips.SetToolTip(arrow, "切换" + options);
        void OpenChoices(object? sender, KeyEventArgs e)
        {
            if (e.KeyData is Keys.Down or (Keys.Alt | Keys.Down) or Keys.F4)
            {
                e.SuppressKeyPress = true;
                ShowToolChoices(arrow, group);
            }
        }
        foreach (var button in new[] { primary, arrow })
        {
            button.PreviewKeyDown += (_, e) => { if (e.KeyCode == Keys.Down) { e.IsInputKey = true; } };
            button.KeyDown += OpenChoices;
        }
    }
    private Panel Divider() => new() { BackColor = Color.FromArgb(82, 82, 82), Size = new Size(ScalePx(1), ScalePx(18)), Anchor = AnchorStyles.Left, Margin = new Padding(ScalePx(3), 0, ScalePx(3), 0) };
    private void Separator() => editBar.Controls.Add(Divider());
    private void MenuAt(Control owner, params (string Text, CaptureIcon Icon, Action Action)[] options)
    {
        var menu = new ToolbarPopup(owner, 150, annotation: true);
        foreach (var option in options)
        {
            menu.AddChoice(option.Text, option.Action, icon: option.Icon);
        }
        ShowAnnotationMenu(menu);
    }
    private void Use(ScreenshotTool tool, bool toggle = true)
    {
        if (editing == null)
        {
            return;
        }
        if (documentViewport != null)
        {
            editing.ClearDocumentSelection();
            if (tool != ScreenshotTool.Select) { sizeBar.Hide(); }
        }
        editing.Tool = toggle && editing.Tool == tool ? ScreenshotTool.Select : tool;
        foreach (var pair in iconButtons)
        {
            pair.Value.Selected = editing.Tool switch
            {
                ScreenshotTool.Rectangle or ScreenshotTool.Ellipse => pair.Key == CaptureIcon.Shapes,
                ScreenshotTool.Arrow => pair.Key == CaptureIcon.Arrow,
                ScreenshotTool.Pen => pair.Key == CaptureIcon.Pen,
                ScreenshotTool.Number or ScreenshotTool.Text => pair.Key == CaptureIcon.Number,
                ScreenshotTool.Mosaic or ScreenshotTool.EraseRedaction or ScreenshotTool.Highlight or ScreenshotTool.Watermark => pair.Key == CaptureIcon.Mosaic,
                _ => false
            };
            pair.Value.Invalidate();
        }
        UpdateAnnotationBar();
        LayoutSelection();
        if (editing.Tool == ScreenshotTool.Watermark)
        {
            watermarkField.FocusText();
            UpdatePixelLoupe(MousePosition);
        }
        else
        {
            editing.Focus();
        }
    }
    private bool ContainsEditingText() => watermarkField.TextFocused || editing?.Controls.Cast<Control>().Any(c => c is TextBoxBase && c.Focused) == true;
    private bool ConfirmNewCapture(string mode)
    {
        // 重新采集直接读取桌面，当前截图的遮盖不会跟随。避免用户误以为新内容也已打码。
        if (editing?.HasRedaction != true) { return true; }
        return MessageBox.Show(this, $"切换到{mode}会重新采集屏幕，当前打码不会保留。确定继续吗？",
            "隐私打码", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK;
    }
    private void SwitchMode(CaptureMode next)
    {
        if (Mode == next)
        {
            return;
        }
        if (next != CaptureMode.Screenshot && !ConfirmNewCapture(next == CaptureMode.Long ? "长截图" : "录屏"))
        {
            return;
        }
        Mode = next;
        MarkMode();
        if (editing == null) { UpdateHover(MousePosition); }
        UpdateSelectionHint(MousePosition);
        if (editing != null && Choice != null)
        {
            if (next != CaptureMode.Screenshot && (Choice.Bounds.Width < 16 || Choice.Bounds.Height < 16 ||
                !Screen.AllScreens.Any(s => s.Bounds.Contains(Choice.Bounds))))
            {
                ResetRange();
                hoverTips.Show("请在一块显示器内重新选择至少 16 × 16 像素的区域。", modeBar, 0, modeBar.Height, 2500);
                return;
            }
            AcceptRange();
        }
        else
        {
            Invalidate();
        }
    }
    private void AcceptRange()
    {
        if (Choice == null)
        {
            return;
        }
        if (Mode == CaptureMode.Long && !LongScreenshot.ValidRegion(Choice.Bounds))
        {
            ResetRange();
            hoverTips.Show("请在单个显示器内框选，滚动方向至少 32 像素，另一边至少 16 像素。", modeBar, 0, modeBar.Height, 3000);
            return;
        }
        if (Mode == CaptureMode.Recording)
        {
            if (editing != null && windows != null && Choice.Kind == TargetKind.Window)
            {
                Choice = windows.ForRecording(Choice);
            }
            if (Choice.Kind == TargetKind.Area)
            {
                var b = Choice.Bounds;
                b.Width -= b.Width % 2;
                b.Height -= b.Height % 2;
                Choice = Choice with
                {
                    Bounds = b
                };
            }
            Close();
            return;
        }
        var r = Choice.Bounds;
        r.Offset(-desktop.Left, -desktop.Top);
        r = Rectangle.Intersect(ClientRectangle, r);
        if (r.Width < 1 || r.Height < 1)
        {
            Choice = null;
            return;
        }
        range = r;
        if (Mode == CaptureMode.Long)
        {
            // 首帧随窗口交给长截图，直接移交独立裁剪结果。
            output = FrozenDesktop.Clone(r, PixelFormat.Format32bppArgb);
            OutputBounds = Choice.Bounds;
            ExitWith(ImageAction.Long);
            return;
        }
        if (editing != null)
        {
            return;
        }
        using var crop = FrozenDesktop.Clone(r, PixelFormat.Format32bppArgb);
        AttachCanvas(crop, this, r);
        Use(ScreenshotTool.Select, false);
        sizeBar.Show();
        editBar.Show();
        LayoutSelection();
        editing!.Focus();
        UpdateSelectionHint(MousePosition);
        Invalidate();
    }
    private void ResetRange()
    {
        annotationMenu?.Close();
        redacting?.Cancel();
        if (editing != null)
        {
            screenshotSettings = editing.Settings;
            editing.Dispose();
        }
        editing = null;
        Choice = null;
        range = Rectangle.Empty;
        anchor = null;
        snapClick = null;
        snapLevels.Clear();
        levelChosen = false;
        drag = Rectangle.Empty;
        foreach (var h in handles)
        {
            h.Handle.Hide();
        }
        editBar.Hide();
        annotationBar.Hide();
        sizeBar.Hide();
        UpdateHover(MousePosition);
        UpdateSelectionHint(MousePosition);
        Invalidate();
    }
    private void ShowRedactionRules()
    {
        pixelLoupe?.Hide();
        using var rules = new RedactionRulesForm(Font);
        WindowVisibility.ShowCaptureDialog(rules, this);
        editing?.Focus();
    }

    private void PreviewRedaction() => RunRedaction(automatic: false);
    private void ApplyAutoMosaic() => RunRedaction(automatic: true);

    private async void RunRedaction(bool automatic)
    {
        if (editing == null || redacting != null)
        {
            return;
        }
        var job = new CancellationTokenSource();
        redacting = job;
        pixelLoupe?.Hide();
        try
        {
            var count = await PrivacyRedaction.ApplyAsync(this, editing, automatic, job.Token);
            if (editing == null || IsDisposed || Disposing) { return; }
            editing.Focus();
            if (automatic && count.HasValue)
            {
                var button = autoMosaic.Visible ? autoMosaic : iconButtons[CaptureIcon.Mosaic];
                string message = count == 0 ? "未匹配到敏感文字，请检查是否需要手动打码。"
                    : $"已打码 {count} 处，Ctrl+Z 可撤销。请检查是否有遗漏。";
                hoverTips.Show(message, button, 0, button.Height, 3600);
            }
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { }
        catch (Exception ex) { if (!IsDisposed && !Disposing) { MessageBox.Show(this, ex.Message, "隐私打码"); } }
        finally { redacting = null; job.Dispose(); }
    }
    private void FinishScreenshot() => RunImageAction(ImageAction.Copy);

    private void BindSelection(ScreenshotCanvas canvas)
    {
        // 画布内仍用系统双击消息，自动选区的首击只衔接到画布收到的下一次按下。
        // 真正拖动才隐藏画布并转交外层窗口，第二击拖走、收起菜单或失去捕获都不算完成。
        Point? pressed = null;
        bool clicked = false, second = false;
        canvas.MouseDown += (_, e) =>
        {
            pressed = e.Button == MouseButtons.Left && canvas.Tool == ScreenshotTool.Select
                ? canvas.PointToScreen(e.Location) : null;
            second = pressed is Point point && ((clicked && e.Clicks == 2) || IsSecondSnapClick(point));
            snapClick = null;
            clicked = false;
        };
        canvas.MouseCaptureChanged += (_, _) => { if (!canvas.Capture) { pressed = null; } };
        bool StartMove(Point current)
        {
            if (pressed is not Point start) { return false; }
            var size = SystemInformation.DragSize;
            if (new Rectangle(start.X - size.Width / 2, start.Y - size.Height / 2, size.Width, size.Height).Contains(current))
            {
                return false;
            }
            pressed = null;
            if (documentViewport != null || canvas.Tool != ScreenshotTool.Select) { return false; }
            BeginAdjustment(start, 0, 0);
            return true;
        }
        canvas.MouseMove += (_, e) =>
        {
            if (pressed == null) { return; }
            var current = canvas.PointToScreen(e.Location);
            if (StartMove(current)) { TrackSelectionPointer(current); }
        };
        canvas.MouseUp += (_, e) =>
        {
            if (pressed == null || e.Button != MouseButtons.Left) { return; }
            var current = canvas.PointToScreen(e.Location);
            if (StartMove(current)) { FinishAdjustment(current); return; }
            if (pressed == null || !canvas.ClientRectangle.Contains(e.Location) || canvas.Tool != ScreenshotTool.Select) { return; }
            pressed = null;
            clicked = !second;
            if (second && !canvas.HasSelectedStroke && canvas.Cutting == CutMode.None && !canvas.SpacePan && canvas.Settings.DoubleClickToFinish && redacting == null && annotationMenu == null)
            {
                FinishScreenshot();
            }
        };
    }
    private void BeginAdjustment(Point start, int dx, int dy)
    {
        adjusting = true;
        dragX = dx;
        dragY = dy;
        initialRange = range;
        initialMouse = start;
        Capture = true;
        editing!.Hide();
        UpdatePixelLoupe(start);
        Invalidate();
    }
    private void FinishAdjustment(Point screenPoint)
    {
        if (editing == null || !adjusting)
        {
            return;
        }
        UpdateDrag(screenPoint);
        adjusting = false;
        Capture = false;
        if (range != initialRange)
        {
            using var crop = FrozenDesktop.Clone(range, PixelFormat.Format32bppArgb);
            editing.Reframe(crop, initialRange.Location - new Size(range.Location), moving: dragX == 0 && dragY == 0);
            RefreshWatermarkField();
            var world = range;
            world.Offset(desktop.Location);
            Choice = CaptureTarget.Area(Screen.FromRectangle(world), world);
        }
        editing.Show();
        LayoutSelection();
        UpdatePixelLoupe(screenPoint);
        Invalidate();
    }
    private void UpdateDrag(Point screenPoint)
    {
        if (editing == null)
        {
            return;
        }
        var d = screenPoint - new Size(initialMouse);
        var b = initialRange;
        int left = b.Left, top = b.Top, right = b.Right, bottom = b.Bottom;
        if (dragX == 0 && dragY == 0)
        {
            left = Math.Clamp(left + d.X, 0, Width - b.Width);
            top = Math.Clamp(top + d.Y, 0, Height - b.Height);
            right = left + b.Width;
            bottom = top + b.Height;
        }
        else
        {
            if (dragX < 0)
            {
                left = Math.Clamp(left + d.X, 0, right - Math.Min(12, b.Width));
            }
            if (dragX > 0)
            {
                right = Math.Clamp(right + d.X, left + Math.Min(12, b.Width), Width);
            }
            if (dragY < 0)
            {
                top = Math.Clamp(top + d.Y, 0, bottom - Math.Min(12, b.Height));
            }
            if (dragY > 0)
            {
                bottom = Math.Clamp(bottom + d.Y, top + Math.Min(12, b.Height), Height);
            }
        }
        var next = Rectangle.FromLTRB(left, top, right, bottom);
        if (next == range)
        {
            return;
        }
        var previous = range;
        range = next;
        LayoutSelection();
        InvalidateRangeChange(previous, next);
    }
    private Point Fit(Point location, Size size)
    {
        var display = Screen.FromPoint(new Point(location.X + desktop.X, location.Y + desktop.Y)).Bounds;
        display.Offset(-desktop.X, -desktop.Y);
        return new Point(Math.Clamp(location.X, display.Left, Math.Max(display.Left, display.Right - size.Width)), Math.Clamp(location.Y, display.Top, Math.Max(display.Top, display.Bottom - size.Height)));
    }
    private void LayoutSelection()
    {
        if (documentViewport != null)
        {
            LayoutDocument();
            return;
        }
        if (editing == null)
        {
            return;
        }
        if (!adjusting)
        {
            editing.Bounds = range;
            ApplyCanvasCorners();
        }
        foreach (var h in handles)
        {
            h.Handle.Location = new Point(range.Left + (h.X + 1) * range.Width / 2 - h.Handle.Width / 2, range.Top + (h.Y + 1) * range.Height / 2 - h.Handle.Height / 2);
            if (!adjusting)
            {
                h.Handle.Show();
                h.Handle.BringToFront();
            }
        }
        dimension.Text = $"{range.Width} × {range.Height}";
        int pad = ScalePx(8);
        var world = range;
        world.Offset(desktop.Location);
        var monitor = Screen.FromRectangle(world).Bounds;
        monitor.Offset(-desktop.X, -desktop.Y);
        Point Within(int x, int y, Size s) => new(Math.Clamp(x, monitor.Left, Math.Max(monitor.Left, monitor.Right - s.Width)), Math.Clamp(y, monitor.Top, Math.Max(monitor.Top, monitor.Bottom - s.Height)));
        sizeBar.Location = Within(range.Left, range.Top - sizeBar.Height - pad, sizeBar.Size);
        if (sizeBar.Bounds.IntersectsWith(modeBar.Bounds))
        {
            sizeBar.Location = Within(range.Left, modeBar.Bottom + pad, sizeBar.Size);
        }
        int bottom = range.Bottom + pad;
        if (bottom + editBar.Height > monitor.Bottom)
        {
            bottom = range.Bottom - editBar.Height - pad;
        }
        editBar.Location = Within(range.Right - editBar.Width, bottom, editBar.Size);
        if (!adjusting)
        {
            sizeBar.BringToFront();
            editBar.BringToFront();
            modeBar.BringToFront();
        }
        PositionAnnotationBar(monitor);
        if (pixelLoupe is { Visible: true })
        {
            pixelLoupe.BringToFront();
        }
    }
    private void ApplyCanvasCorners()
    {
        if (documentViewport != null) { return; }
        if (editing == null)
        {
            return;
        }
        var old = editing.Region;
        if (radius.Value == 0)
        {
            editing.Region = null;
        }
        else
        {
            using var p = ImageFinish.Outline(range.Size, radius.Value);
            editing.Region = new Region(p);
        }
        old?.Dispose();
    }
    private void PaintSelection(Graphics g)
    {
        if (shade.Checked)
        {
            var state = g.Save();
            if (adjusting)
            {
                g.ExcludeClip(range);
            }
            ImageFinish.Shadow(g, range, radius.Value);
            g.Restore(state);
        }
        using var p = new Pen(Color.DodgerBlue, ScalePx(1));
        g.DrawRectangle(p, range.Left - 1, range.Top - 1, range.Width + 1, range.Height + 1);
    }
    private async void RunImageAction(ImageAction action, ImageShare? share = null)
    {
        if (editing == null || !Enabled)
        {
            return;
        }
        if (editing.Cutting != CutMode.None)
        {
            hoverTips.Show("请先应用或取消裁剪 / 删段。", cutApply!, 0, cutApply!.Height, 2200);
            return;
        }
        Bitmap? image = null;
        try
        {
            image = editing.RenderImage();
            if (action is not (ImageAction.Extract or ImageAction.Translate) && (radius.Value > 0 || shade.Checked))
            {
                var styled = ImageFinish.Render(image, radius.Value, shade.Checked);
                image.Dispose();
                image = styled;
            }
            if (action == ImageAction.Save)
            {
                if (!await ImageFinish.SaveAsync(this, image, Archive))
                {
                    return;
                }
            }
            else if (action == ImageAction.Copy)
            {
                if (!await ImageFinish.CopyAsync(this, image, Archive, WriteClipboard, share)) { return; }
            }
            else
            {
                if (action == ImageAction.Pin)
                {
                    OutputBounds = GetPinBounds(editing);
                }
                if (!await ImageFinish.ArchiveAsync(this, image, Archive)) { return; }
                output = image;
                image = null;
            }
            // 图片输出成功后才记住样式，取消对话框或复制失败时保留上次完成的参数。
            if (action is ImageAction.Save or ImageAction.Copy)
            {
                FinishedSettings = documentViewport == null
                    ? editing.Settings with { CornerRadius = radius.Value, Shadow = shade.Checked }
                    : editing.Settings;
            }
            ExitWith(action);
            if (share != null && image != null)
            {
                // 等主窗口还原截图前隐藏的窗口，再把焦点交给聊天客户端。
                await Task.Yield();
                share.Open(image);
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed) { MessageBox.Show(this, ex.GetBaseException().Message, "截图", MessageBoxButtons.OK, MessageBoxIcon.Information); }
        }
        finally { image?.Dispose(); }
    }
    private Rectangle GetPinBounds(ScreenshotCanvas canvas)
    {
        // 关闭工作区后画布会被释放，先记录最终选区的屏幕像素坐标，保留跨屏和负坐标。
        var bounds = canvas.RectangleToScreen(canvas.ClientRectangle);
        if (documentViewport != null)
        {
            // 长图可能已滚动到屏幕外，沿用整图适屏显示，尽量贴近当前画布。
            var work = Screen.FromControl(documentViewport).WorkingArea;
            int pad = shade.Checked ? 2 * ImageFinish.ShadowPadding : 0;
            bounds.Size = new Size(canvas.PixelSize.Width + pad, canvas.PixelSize.Height + pad);
            double scale = Math.Min(1, Math.Min(work.Width / (double)bounds.Width, work.Height / (double)bounds.Height));
            bounds.Size = new Size(Math.Max(1, (int)(bounds.Width * scale)), Math.Max(1, (int)(bounds.Height * scale)));
            bounds.X = Math.Clamp(bounds.X, work.Left, work.Right - bounds.Width);
            bounds.Y = Math.Clamp(bounds.Y, work.Top, work.Bottom - bounds.Height);
        }
        else if (shade.Checked)
        {
            // 阴影在原图四周额外留白，向外扩展窗口才能保持正文原位。
            bounds.Inflate(ImageFinish.ShadowPadding, ImageFinish.ShadowPadding);
        }
        return bounds;
    }
    private void ExitWith(ImageAction action)
    {
        ActionTaken = action;
        Close();
    }
    private async void ChangeHiddenWindow()
    {
        if (hiddenWindow == null || !hideWindow.Enabled)
        {
            return;
        }
        hideWindow.Enabled = false;
        try
        {
            Hide();
            hiddenWindow.Set(hideWindow.Checked);
            await Task.Delay(230);
            if (IsDisposed || Disposing)
            {
                return;
            }
            CaptureDesktopPixels();
            UpdateHover(MousePosition);
            UpdateSelectionHint(MousePosition);
            if (editing != null)
            {
                using var crop = FrozenDesktop.Clone(range, PixelFormat.Format32bppArgb);
                editing.Reframe(crop, Point.Empty);
            }
        }
        catch (Exception ex) { if (!IsDisposed) { MessageBox.Show(ex.GetBaseException().Message, "隐藏当前窗口"); } }
        finally { if (!IsDisposed && !Disposing) { hideWindow.Enabled = hiddenWindow.Available; Show(); Activate(); Invalidate(); } }
    }
}

internal sealed class WindowHideLease : IDisposable
{
    private readonly IntPtr handle;
    private readonly int pid;
    private bool hidden, wasMaximized;
    public WindowHideLease(IntPtr h)
    {
        handle = h;
        GetWindowThreadProcessId(h, out pid);
    }
    public bool Available
    {
        get
        {
            if (handle == IntPtr.Zero || handle == GetShellWindow() || handle == GetDesktopWindow() || !IsWindow(handle))
            {
                return false;
            }
            GetWindowThreadProcessId(handle, out int owner);
            var cls = new System.Text.StringBuilder(100);
            GetClassName(handle, cls, cls.Capacity);
            return owner == pid && owner != Environment.ProcessId && cls.ToString() is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW");
        }
    }
    public void Set(bool hide)
    {
        if (!Available || hide == hidden)
        {
            return;
        }
        if (hide)
        {
            if (IsIconic(handle))
            {
                return;
            }
            wasMaximized = IsZoomed(handle);
            hidden = ShowWindowAsync(handle, 6);
        }
        // 最小化可能还在目标线程的队列中，恢复同样排队，避免取消截图后原窗口才最小化。
        else
        {
            ShowWindowAsync(handle, wasMaximized ? 3 : 4);
            hidden = false;
        }
    }
    public void Dispose() => Set(false);
    [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr h, int cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int len);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out int id);
}
