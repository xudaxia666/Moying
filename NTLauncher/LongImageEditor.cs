namespace NTLauncher;

internal enum DocumentZoom
{
    FitWidth, FitAll, Actual
}

internal sealed partial class RecordingAreaForm
{
    private readonly Panel? documentViewport;
    private readonly Button? documentZoom;
    private readonly Size documentSize;
    private DocumentZoom documentScale = DocumentZoom.FitWidth;
    private bool arrangingDocument;

    // 滚动长图已经是像素文档，直接复用标注画布和工具条，避免在此处再次截取桌面。
    internal RecordingAreaForm(Bitmap image, ScreenshotSettings? settings = null, UiFontSize uiFontSize = UiFontSize.Standard)
    {
        ArgumentNullException.ThrowIfNull(image);
        screenshotSettings = settings ?? new();
        windows = Array.Empty<CaptureTarget>();
        documentSize = image.Size;
        documentViewport = new Panel { AutoScroll = true, BackColor = Color.FromArgb(34, 34, 34), AccessibleName = "长图画布" };
        Controls.Add(documentViewport);
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.Sizable;
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(42, 42, 42);
        Font = UiFonts.For(uiFontSize).Compact;
        var work = Screen.FromPoint(MousePosition).WorkingArea;
        ClientSize = new Size(Math.Min(ScalePx(830), work.Width - 20), Math.Min(ScalePx(620), work.Height - 60));
        MinimumSize = new Size(Math.Min(ScalePx(410), work.Width), Math.Min(ScalePx(300), work.Height));
        InitializeCaptureTools(CaptureMode.Screenshot, IntPtr.Zero, true);
        Text = AppIdentity.Caption("编辑长截图");
        modeBar.Hide();
        sizeBar.Hide();
        iconButtons[CaptureIcon.Long].Visible = false;
        editBar.WrapContents = true;
        editBar.Show();
        documentZoom = CaptureStyle.Button("适合宽度 ▾", ShowDocumentZoom);
        documentZoom.AccessibleName = "长图缩放";
        Controls.Add(documentZoom);
        var dimensions = new Label { Text = $"{image.Width} × {image.Height}", AutoSize = true, ForeColor = Color.White, Margin = Padding.Empty };
        dimensions.Location = new Point(ScalePx(10), ScalePx(9));
        Controls.Add(dimensions);
        documentZoom.Location = new Point(dimensions.Right + ScalePx(8), ScalePx(4));
        AttachCanvas(image, documentViewport, new Rectangle(Point.Empty, image.Size));
        Use(ScreenshotTool.Select, false);
        Shown += (_, _) =>
        {
            Application.AddMessageFilter(this);
            LayoutDocument();
        };
        Resize += (_, _) => LayoutDocument();
        DpiChanged += (_, _) => BeginInvoke(new Action(LayoutDocument));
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
        canvas.DoubleClick += (_, _) =>
        {
            if (canvas.Tool == ScreenshotTool.Select)
            {
                RunImageAction(ImageAction.Copy);
            }
        };
        iconButtons[CaptureIcon.Undo].Enabled = false;
    }

    private void ShowDocumentZoom()
    {
        if (documentZoom == null)
        {
            return;
        }
        var menu = new ToolbarPopup(documentZoom);
        foreach (var (mode, title) in new[] { (DocumentZoom.FitWidth, "适合宽度"), (DocumentZoom.FitAll, "显示整图"), (DocumentZoom.Actual, "实际像素 100%") })
        {
            menu.AddChoice(title, () => SetDocumentZoom(mode), documentScale == mode);
        }
        menu.Open(preferBelow: true);
    }

    private void SetDocumentZoom(DocumentZoom zoom)
    {
        documentScale = zoom;
        if (documentZoom != null)
        {
            documentZoom.Text = zoom switch
            {
                DocumentZoom.Actual => "实际像素 100% ▾",
                DocumentZoom.FitAll => "显示整图 ▾",
                _ => "适合宽度 ▾"
            };
        }
        LayoutDocument();
    }

    private void LayoutDocument()
    {
        if (arrangingDocument || documentViewport == null || documentZoom == null || editing == null || IsDisposed)
        {
            return;
        }
        arrangingDocument = true;
        try
        {
            int pad = ScalePx(8);
            editBar.MaximumSize = new Size(Math.Max(1, ClientSize.Width - pad * 2), 0);
            editBar.PerformLayout();
            editBar.Location = new Point(Math.Max(0, (ClientSize.Width - editBar.Width) / 2), Math.Max(0, ClientSize.Height - editBar.Height - pad));
            PositionAnnotationBar(ClientRectangle);
            int bottom = annotationBar.Visible ? Math.Min(editBar.Top, annotationBar.Top) : editBar.Top;
            int top = documentZoom.Bottom + pad;
            documentViewport.SetBounds(pad, top, Math.Max(1, ClientSize.Width - pad * 2), Math.Max(1, bottom - top - pad));
            int width = Math.Max(1, documentViewport.Width - SystemInformation.VerticalScrollBarWidth);
            int height = Math.Max(1, documentViewport.Height - SystemInformation.HorizontalScrollBarHeight);
            double factor = documentScale switch
            {
                DocumentZoom.Actual => 1d,
                DocumentZoom.FitAll => Math.Min(1, Math.Min(width / (double)documentSize.Width, height / (double)documentSize.Height)),
                _ => Math.Min(1, width / (double)documentSize.Width)
            };
            var size = new Size(Math.Max(1, (int)Math.Round(documentSize.Width * factor)), Math.Max(1, (int)Math.Round(documentSize.Height * factor)));
            documentViewport.AutoScrollMinSize = size;
            editing.Size = size;
            var scroll = documentViewport.AutoScrollPosition;
            editing.Location = new Point(Math.Max(0, (documentViewport.ClientSize.Width - size.Width) / 2) + scroll.X, scroll.Y);
            editBar.BringToFront();
            if (annotationBar.Visible)
            {
                annotationBar.BringToFront();
            }
        }
        finally { arrangingDocument = false; }
    }
}
