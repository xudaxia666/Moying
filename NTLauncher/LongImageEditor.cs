namespace NTLauncher;

internal enum DocumentZoom
{
    FitWidth, FitAll, Actual, FitHeight, Custom
}

internal sealed partial class RecordingAreaForm
{
    private readonly LongViewport? documentViewport;
    private readonly FlowLayoutPanel? documentHeader, documentOptions;
    private readonly Button? documentZoom, documentRedo, resumeButton, cutApply, selectTool, cropTool, bandTool;
    private readonly Label? dimensions, cutNote;
    private DocumentZoom documentScale = DocumentZoom.FitWidth;
    private float customScale = 1;
    private bool arrangingDocument;
    private bool wheelZoom;
    private Action? resumeCapture;

    protected override void SetVisibleCore(bool value)
    {
        base.SetVisibleCore(value);
        // 隐藏启动后，第一个带标题栏的编辑器可能只在 WinForms 中可见。
        // 仅补显明确打开的长图，不能把续截、归档时主动隐藏的窗口拉回前台。
        if (value && documentViewport != null) { WindowVisibility.EnsureShown(this); }
    }

    internal void ReactivateLongEditor()
    {
        if (IsDisposed || Disposing || !Visible || !Enabled) { return; }
        if (WindowState == FormWindowState.Minimized) { WindowState = FormWindowState.Normal; }
        WindowVisibility.EnsureShown(this);
        Activate();
    }

    internal Func<int>? ReadZoomStep { get; init; }
    internal Action? ResumeCapture
    {
        get => resumeCapture;
        set
        {
            resumeCapture = value;
            if (resumeButton != null) { resumeButton.Visible = value != null; LayoutDocument(); }
        }
    }

    // 滚动长图已经是像素文档，直接复用标注画布和工具条，避免在此处再次截取桌面。
    internal RecordingAreaForm(Bitmap image, ScreenshotSettings? settings = null, UiFontSize uiFontSize = UiFontSize.Standard)
    {
        ArgumentNullException.ThrowIfNull(image);
        screenshotSettings = settings ?? new();
        windows = Array.Empty<CaptureTarget>();
        documentViewport = new LongViewport();
        Controls.Add(documentViewport);
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.Sizable;
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(42, 42, 42);
        Font = UiFonts.For(uiFontSize).Compact;
        var work = Screen.FromPoint(MousePosition).WorkingArea;
        ClientSize = new Size(Math.Min(ScalePx(900), work.Width - ScalePx(20)), Math.Min(ScalePx(680), work.Height - ScalePx(60)));
        MinimumSize = new Size(Math.Min(ScalePx(620), work.Width), Math.Min(ScalePx(440), work.Height));
        InitializeCaptureTools(CaptureMode.Screenshot, IntPtr.Zero, true);
        Text = AppIdentity.Caption("编辑长截图");
        modeBar.Hide();
        sizeBar.Hide();
        iconButtons[CaptureIcon.Long].Visible = false;
        editBar.WrapContents = true;
        editBar.Show();
        documentHeader = Strip(42);
        documentOptions = Strip(42);
        documentHeader.WrapContents = documentOptions.WrapContents = true;
        Controls.AddRange([documentHeader, documentOptions]);
        dimensions = new Label { AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Color.Gainsboro, Margin = new Padding(ScalePx(5)) };
        documentHeader.Controls.Add(dimensions);
        documentZoom = HeaderButton(documentHeader, "适合宽度 ▾", ShowDocumentZoom, "长图缩放 · Ctrl + 滚轮");
        documentZoom.AccessibleName = "长图缩放";
        selectTool = HeaderButton(documentHeader, "选择", () => Use(ScreenshotTool.Select, false), "拖动空白处平移，单击选中标注，双击修改");
        cropTool = HeaderButton(documentHeader, "裁剪", () => StartCut(CutMode.Crop), "拖出保留范围，按 Enter 应用");
        bandTool = HeaderButton(documentHeader, "删段", () => StartCut(editing!.PixelSize.Width > editing.PixelSize.Height ? CutMode.Columns : CutMode.Rows),
            "删除中间一段并拼合两侧，可切换行或列");
        HeaderButton(documentHeader, "外观", () =>
        {
            Use(ScreenshotTool.Select, false);
            sizeBar.Visible = !sizeBar.Visible;
            LayoutDocument();
        }, "圆角与阴影");
        documentRedo = HeaderButton(documentHeader, "重做", () => editing?.Redo(), "重做 · Ctrl+Y");
        documentRedo.Enabled = false;
        resumeButton = HeaderButton(documentHeader, "继续截图", ResumeDocument, "保留编辑并返回滚动截取");
        resumeButton.Visible = false;
        resumeButton.BackColor = CaptureStyle.Blue;
        cutNote = new Label { AutoSize = true, ForeColor = Color.Gainsboro, Anchor = AnchorStyles.Left, Margin = new Padding(ScalePx(4)) };
        documentOptions.Controls.Add(cutNote);
        HeaderButton(documentOptions, "切换行 / 列", () => StartCut(editing!.Cutting == CutMode.Columns ? CutMode.Rows : CutMode.Columns)).Name = "axis";
        cutApply = HeaderButton(documentOptions, "应用", ApplyDocumentCut, "应用 · Enter");
        cutApply.BackColor = CaptureStyle.Blue;
        HeaderButton(documentOptions, "取消", () => editing!.ClearDocumentSelection(), "取消选区 · Esc").Name = "cancel";
        HeaderButton(documentOptions, "修改标注", () => editing!.EditSelectedStroke(this), "修改文字、颜色或粗细").Name = "edit";
        HeaderButton(documentOptions, "删除标注", () => editing!.DeleteSelectedStroke(), "删除 · Delete").Name = "delete";
        documentOptions.Hide();
        AttachCanvas(image, documentViewport, new Rectangle(Point.Empty, new Size(1, 1)));
        documentViewport.Attach(editing!);
        editing!.SelectionChanged += UpdateDocumentSelection;
        editing.EditRequested += () => editing.EditSelectedStroke(this);
        editing.HistoryChanged += (_, _) =>
        {
            documentRedo.Enabled = editing.CanRedo;
            if (dimensions.Text != DimensionsText()) { LayoutDocument(); }
        };
        bool restoring = false;
        void PreviewFrame()
        {
            if (restoring) { return; }
            LayoutDocument();
            if (!radius.Capture) { editing.RecordFrame(radius.Value, shade.Checked); }
        }
        radius.ValueChanged += (_, _) => PreviewFrame();
        radius.MouseCaptureChanged += (_, _) => { if (!radius.Capture) { PreviewFrame(); } };
        shade.CheckedChanged += (_, _) => PreviewFrame();
        editing.FrameRestored += (corner, shadow) =>
        {
            restoring = true;
            try { radius.Value = corner; shade.Checked = shadow; }
            finally { restoring = false; }
            LayoutDocument();
        };
        Use(ScreenshotTool.Select, false);
        Shown += (_, _) =>
        {
            Application.AddMessageFilter(this);
            LayoutDocument();
        };
        Resize += (_, _) => LayoutDocument();
        DpiChanged += (_, _) => BeginInvoke(new Action(() => LayoutDocument()));
        KeyUp += (_, e) => { if (e.KeyCode == Keys.Space) { editing.SpacePan = false; } };
        Deactivate += (_, _) => editing.SpacePan = false;
        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing && ActionTaken == ImageAction.None &&
                (resumeCapture != null || editing.CanUndo || editing.CanRedo || radius.Value > 0 || shade.Checked || ContainsEditingText()))
            {
                e.Cancel = MessageBox.Show(this, "长截图尚未输出，关闭将丢弃本次截图和编辑。确定丢弃吗？",
                    "关闭长截图", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes;
            }
        };
    }

    private sealed class DocumentButton : Button
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Enabled) { base.OnPaint(e); return; }
            // 系统禁用文字在深色工具条上接近黑色，保留可读的灰字并取消蓝色选中态。
            e.Graphics.Clear(Color.FromArgb(52, 54, 58));
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Color.FromArgb(161, 165, 173),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    private Button HeaderButton(FlowLayoutPanel row, string title, Action action, string? tip = null)
    {
        var button = new DocumentButton
        {
            Text = title, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand, UseVisualStyleBackColor = false
        };
        button.Click += (_, _) => action();
        button.AccessibleName = title;
        button.BackColor = Color.FromArgb(60, 62, 66);
        button.ForeColor = Color.White;
        button.FlatAppearance.BorderSize = 0;
        button.Padding = new Padding(ScalePx(5), ScalePx(2), ScalePx(5), ScalePx(2));
        button.Margin = new Padding(ScalePx(2));
        button.MinimumSize = new Size(0, ScalePx(28));
        button.SizeChanged += (_, _) => RoundControl(button, ScalePx(5));
        row.Controls.Add(button);
        if (tip != null) { hoverTips.SetToolTip(button, tip); }
        return button;
    }

    private void ResumeDocument()
    {
        if (editing == null || ResumeCapture == null || editing.Cutting != CutMode.None) { return; }
        Use(ScreenshotTool.Select, false);
        editing.CommitWatermark();
        ResumeCapture();
    }

    internal void RefreshLongImage(Bitmap image)
    {
        editing!.ReplaceLongImage(image);
        LayoutDocument();
    }

    internal void OutputLongImage(ImageAction action, ImageShare? share) => RunImageAction(action, share);

    internal bool DocumentChanged => editing?.CanUndo == true || editing?.CanRedo == true || radius.Value != 0 || shade.Checked;

    private string DimensionsText() => $"{editing!.PixelSize.Width} × {editing.PixelSize.Height}";

    private void StartCut(CutMode mode)
    {
        Use(ScreenshotTool.Select, false);
        sizeBar.Hide();
        editing!.StartCut(mode);
    }

    private void ApplyDocumentCut()
    {
        if (editing == null) { return; }
        var mode = editing.Cutting;
        var selection = editing.CutSelection;
        if (!editing.ApplyCut(mode, selection)) { return; }
        if (mode == CutMode.Crop) { documentViewport!.MoveTo(0, 0); }
        editing.Focus();
    }

    private void UpdateDocumentSelection()
    {
        if (editing == null || documentOptions == null || cutNote == null || cutApply == null) { return; }
        bool cutting = editing.Cutting != CutMode.None;
        bool rows = editing.Cutting == CutMode.Rows, columns = editing.Cutting == CutMode.Columns;
        var s = editing.CutSelection;
        cutNote.Text = !cutting ? "已选中标注" : s.IsEmpty ? (rows ? "拖选要删除的行" : columns ? "拖选要删除的列" : "拖选要保留的区域") :
            rows ? $"删除 {s.Height} 行" : columns ? $"删除 {s.Width} 列" : $"保留 {s.Width} × {s.Height}";
        cutApply.Enabled = !s.IsEmpty && (rows ? s.Height < editing.PixelSize.Height :
            columns ? s.Width < editing.PixelSize.Width : s.Size != editing.PixelSize);
        documentOptions.Controls["axis"]!.Visible = rows || columns;
        documentOptions.Controls["cancel"]!.Visible = cutApply.Visible = cutting;
        documentOptions.Controls["edit"]!.Visible = documentOptions.Controls["delete"]!.Visible = !cutting;
        bool show = cutting || editing.HasSelectedStroke;
        if (documentOptions.Visible == show && editing.Drawing) { return; }
        documentOptions.Visible = show;
        if (show) { sizeBar.Hide(); }
        LayoutDocument();
    }

    private void AttachCanvas(Bitmap image, Control parent, Rectangle bounds)
    {
        var canvas = new ScreenshotCanvas(image, screenshotSettings) { Bounds = bounds, Tool = ScreenshotTool.Select };
        editing = canvas;
        parent.Controls.Add(canvas);
        canvas.HistoryChanged += (_, _) =>
        {
            iconButtons[CaptureIcon.Undo].Enabled = canvas.CanUndo;
            if (canvas.Tool == ScreenshotTool.EraseRedaction && strokeCaption.Text != EraseHint(canvas))
            {
                strokeCaption.Text = EraseHint(canvas);
                LayoutSelection();
            }
            RefreshWatermarkField();
        };
        BindSelection(canvas);
        iconButtons[CaptureIcon.Undo].Enabled = false;
    }

    private void ShowDocumentZoom()
    {
        if (documentZoom == null || documentViewport == null) { return; }
        var menu = new ToolbarPopup(documentZoom);
        foreach (var (mode, title) in new[] { (DocumentZoom.FitWidth, "适合宽度"), (DocumentZoom.FitHeight, "适合高度"),
            (DocumentZoom.FitAll, "显示整图"), (DocumentZoom.Actual, "实际像素 100%") })
        {
            menu.AddChoice(title, () => SetDocumentZoom(mode), documentScale == mode);
        }
        menu.AddDivider();
        menu.AddChoice("放大    Ctrl +", () => ZoomBy(120, null));
        menu.AddChoice("缩小    Ctrl −", () => ZoomBy(-120, null));
        menu.AddChoice("滚轮直接缩放", () => wheelZoom = !wheelZoom, wheelZoom);
        menu.AddChoice("缩略导航", () => { documentViewport.Navigation = !documentViewport.Navigation; LayoutDocument(); }, documentViewport.Navigation);
        menu.Open(preferBelow: true);
    }

    private void SetDocumentZoom(DocumentZoom zoom)
    {
        documentScale = zoom;
        LayoutDocument();
    }

    private void ZoomBy(int steps, Point? anchor)
    {
        if (documentViewport == null || editing!.Drawing) { return; }
        double step = 1 + (ReadZoomStep?.Invoke() ?? ImageZoom.DefaultStep) / 100d;
        customScale = (float)Math.Clamp(documentViewport.ScaleRatio * Math.Pow(step, steps / 120d), .001, 8);
        documentScale = DocumentZoom.Custom;
        LayoutDocument(anchor);
    }

    private bool DocumentInput(ref Message message)
    {
        if (documentViewport == null || !Visible || !Enabled || editing == null || message.Msg != 0x020a) { return false; }
        int packed = unchecked((int)message.LParam);
        var point = documentViewport.PointToClient(new Point((short)packed, (short)(packed >> 16)));
        if (!documentViewport.ClientRectangle.Contains(point) || Control.FromChildHandle(message.HWnd)?.FindForm() != this) { return false; }
        int data = unchecked((int)message.WParam);
        int delta = data >> 16;
        if ((data & 8) != 0 || wheelZoom && (data & 4) == 0) { ZoomBy(delta, point); }
        else if (!editing.Drawing || editing.Cutting != CutMode.None) { documentViewport.ScrollWheel(delta, (data & 4) != 0); }
        return true;
    }

    private bool DocumentKey(Keys key)
    {
        if (documentViewport == null || editing == null) { return false; }
        if (key == Keys.Space && editing.Focused) { editing.SpacePan = true; return true; }
        if (key == Keys.Escape && (editing.HasSelectedStroke || editing.Cutting != CutMode.None)) { editing.ClearDocumentSelection(); return true; }
        if (key == Keys.Enter && editing.Cutting != CutMode.None) { ApplyDocumentCut(); return true; }
        if (key == Keys.Delete && editing.HasSelectedStroke) { editing.DeleteSelectedStroke(); return true; }
        if (key == Keys.F2 && editing.HasSelectedStroke) { editing.EditSelectedStroke(this); return true; }
        if (key == (Keys.Control | Keys.Y) || key == (Keys.Control | Keys.Shift | Keys.Z)) { editing.Redo(); return true; }
        if (key == (Keys.Control | Keys.D0)) { SetDocumentZoom(DocumentZoom.Actual); return true; }
        if (key == (Keys.Control | Keys.Oemplus) || key == (Keys.Control | Keys.Add)) { ZoomBy(120, null); return true; }
        if (key == (Keys.Control | Keys.OemMinus) || key == (Keys.Control | Keys.Subtract)) { ZoomBy(-120, null); return true; }
        return false;
    }

    private void LayoutDocument(Point? anchor = null)
    {
        if (arrangingDocument || documentViewport == null || documentZoom == null || editing == null || IsDisposed || WindowState == FormWindowState.Minimized) { return; }
        arrangingDocument = true;
        try
        {
            int pad = ScalePx(8);
            dimensions!.Text = dimension.Text = DimensionsText();
            documentZoom.Text = documentScale switch
            {
                DocumentZoom.Actual => "100% ▾",
                DocumentZoom.FitHeight => "适合高度 ▾",
                DocumentZoom.FitAll => "显示整图 ▾",
                DocumentZoom.Custom => $"{customScale * 100:0.#}% ▾",
                _ => "适合宽度 ▾"
            };
            void Mark(Button b, bool on) => b.BackColor = on ? CaptureStyle.Blue : Color.FromArgb(60, 62, 66);
            Mark(selectTool!, editing.Tool == ScreenshotTool.Select && editing.Cutting == CutMode.None);
            Mark(cropTool!, editing.Cutting == CutMode.Crop);
            Mark(bandTool!, editing.Cutting is CutMode.Columns or CutMode.Rows);
            resumeButton!.Enabled = editing.Cutting == CutMode.None;
            foreach (var row in new[] { documentHeader!, documentOptions!, editBar })
            {
                row.MaximumSize = new Size(Math.Max(1, ClientSize.Width - 2 * pad), 0);
                row.PerformLayout();
            }
            documentHeader!.Location = new Point(pad, pad);
            int top = documentHeader.Bottom + pad;
            foreach (var row in new[] { documentOptions!, sizeBar })
            {
                if (!row.Visible) { continue; }
                row.Location = new Point(pad, top);
                top = row.Bottom + pad;
            }
            editBar.Location = new Point(Math.Max(0, (ClientSize.Width - editBar.Width) / 2), Math.Max(0, ClientSize.Height - editBar.Height - pad));
            PositionAnnotationBar(ClientRectangle);
            int bottom = annotationBar.Visible ? Math.Min(editBar.Top, annotationBar.Top) : editBar.Top;
            documentViewport.SetBounds(pad, top, Math.Max(1, ClientSize.Width - pad * 2), Math.Max(1, bottom - top - pad));
            documentViewport.Arrange(documentScale, customScale, radius.Value, shade.Checked, anchor);
            editBar.BringToFront();
            if (annotationBar.Visible) { annotationBar.BringToFront(); }
        }
        finally { arrangingDocument = false; }
    }
}
