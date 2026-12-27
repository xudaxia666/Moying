namespace NTLauncher;

// 画布只占可见区域。超长图放大时不创建数万像素的窗口，也不让 WinForms 聚焦时自动滚回原点。
internal sealed class LongViewport : Panel
{
    private readonly VScrollBar vertical = new();
    private readonly HScrollBar horizontal = new();
    private readonly Navigator map = new();
    private ScreenshotCanvas? canvas;
    private Size pixels, area;
    private int radius, pad;
    private Point offset;
    private bool changing;
    private PointF? lastDetail;
    internal float ScaleRatio { get; private set; } = 1;
    internal Point Offset => offset;
    internal Size Area => area;
    internal PointF Center => ToPixel(new Point(area.Width / 2, area.Height / 2));
    internal bool Navigation { get; set; } = true;
    // 拟合比例乘回原图尺寸可能多出约 0.0001 像素。不能因此误开启滚动条并覆盖上次细节位置。
    private int TotalWidth => Math.Max(1, (int)Math.Round((pixels.Width + pad * 2) * ScaleRatio));
    private int TotalHeight => Math.Max(1, (int)Math.Round((pixels.Height + pad * 2) * ScaleRatio));
    private int LeftInset => Math.Max(0, (area.Width - TotalWidth) / 2);
    private int TopInset => Math.Max(0, (area.Height - TotalHeight) / 2);

    internal LongViewport()
    {
        BackColor = Color.FromArgb(28, 29, 32);
        AccessibleName = "长图画布";
        DoubleBuffered = true;
        Controls.AddRange([vertical, horizontal, map]);
        vertical.ValueChanged += (_, _) => { if (!changing) { MoveTo(offset.X, vertical.Value); } };
        horizontal.ValueChanged += (_, _) => { if (!changing) { MoveTo(horizontal.Value, offset.Y); } };
        map.Navigate += (x, y) => MoveTo((int)((x * pixels.Width + pad) * ScaleRatio) - area.Width / 2,
            (int)((y * pixels.Height + pad) * ScaleRatio) - area.Height / 2);
    }

    internal void Attach(ScreenshotCanvas control)
    {
        canvas = control;
        canvas.PanDocument += Pan;
        canvas.HistoryChanged += (_, _) => map.RefreshImage();
        map.Canvas = canvas;
    }

    private PointF ToPixel(Point p) => new((p.X - LeftInset + offset.X) / ScaleRatio - pad,
        (p.Y - TopInset + offset.Y) / ScaleRatio - pad);

    internal void Arrange(DocumentZoom mode, float custom, int corner, bool shadow, Point? mouse = null)
    {
        if (canvas == null || Width < 1 || Height < 1) { return; }
        var anchor = mouse.HasValue ? ToPixel(mouse.Value) : Center;
        bool initial = pixels.IsEmpty;
        bool same = !initial && mouse == null && pixels == canvas.PixelSize;
        bool left = same && TotalWidth > area.Width && offset.X == 0;
        bool top = same && TotalHeight > area.Height && offset.Y == 0;
        bool right = same && TotalWidth > area.Width && offset.X == TotalWidth - area.Width;
        bool bottom = same && TotalHeight > area.Height && offset.Y == TotalHeight - area.Height;
        if (!initial && (TotalWidth > area.Width || TotalHeight > area.Height)) { lastDetail = Center; }
        else if (mouse == null && lastDetail.HasValue) { anchor = lastDetail.Value; }
        pixels = canvas.PixelSize;
        radius = corner;
        pad = shadow ? ImageFinish.ShadowPadding : 0;
        bool across = pixels.Width > pixels.Height;
        int rail = LogicalToDeviceUnits(62);
        bool showMap = Navigation && (across ? Height : Width) > rail * 4;
        map.Visible = showMap;
        int width = Math.Max(1, Width - (showMap && !across ? rail : 0));
        int height = Math.Max(1, Height - (showMap && across ? rail : 0));
        if (showMap)
        {
            map.Bounds = across ? new Rectangle(0, height, width, rail) : new Rectangle(width, 0, rail, height);
        }
        int vs = SystemInformation.VerticalScrollBarWidth, hs = SystemInformation.HorizontalScrollBarHeight;
        float w = pixels.Width + pad * 2, h = pixels.Height + pad * 2;
        float fitWidth = Math.Max(1, width - vs) / w, fitHeight = Math.Max(1, height - hs) / h;
        ScaleRatio = mode switch
        {
            DocumentZoom.Actual => 1,
            DocumentZoom.Custom => custom,
            DocumentZoom.FitAll => Math.Min(1, Math.Min(width / w, height / h)),
            DocumentZoom.FitHeight => Math.Min(1, fitHeight),
            _ => Math.Min(1, fitWidth)
        };
        bool scrollX = TotalWidth > width, scrollY = TotalHeight > height;
        scrollX |= scrollY && TotalWidth > width - vs;
        scrollY |= scrollX && TotalHeight > height - hs;
        area = new Size(Math.Max(1, width - (scrollY ? vs : 0)), Math.Max(1, height - (scrollX ? hs : 0)));
        vertical.Visible = scrollY;
        horizontal.Visible = scrollX;
        vertical.SetBounds(area.Width, 0, vs, area.Height);
        horizontal.SetBounds(0, area.Height, area.Width, hs);
        Point dest = mouse ?? new Point(area.Width / 2, area.Height / 2);
        int x = (int)Math.Round((anchor.X + pad) * ScaleRatio) - dest.X;
        int y = (int)Math.Round((anchor.Y + pad) * ScaleRatio) - dest.Y;
        // 在页首或页尾展开属性条时保持边缘可见，正文中部保持当前中心，滚轮缩放始终以指针为准。
        MoveTo(initial || left ? 0 : right ? TotalWidth : x, initial || top ? 0 : bottom ? TotalHeight : y);
    }

    internal void Pan(int dx, int dy) => MoveTo(offset.X + dx, offset.Y + dy);

    internal void MoveTo(int left, int top)
    {
        if (canvas == null || pixels.IsEmpty) { return; }
        offset = new Point(Math.Clamp(left, 0, Math.Max(0, TotalWidth - area.Width)),
            Math.Clamp(top, 0, Math.Max(0, TotalHeight - area.Height)));
        changing = true;
        try
        {
            void Set(ScrollBar bar, int size, int page, int value)
            {
                bar.Maximum = Math.Max(0, size - 1);
                bar.LargeChange = page;
                bar.SmallChange = LogicalToDeviceUnits(30);
                bar.Value = value;
            }
            Set(horizontal, TotalWidth, area.Width, offset.X);
            Set(vertical, TotalHeight, area.Height, offset.Y);
        }
        finally { changing = false; }
        canvas.SetBounds(LeftInset, TopInset, Math.Min(area.Width, TotalWidth), Math.Min(area.Height, TotalHeight));
        canvas.SetViewport(ScaleRatio, new PointF(pad * ScaleRatio - offset.X, pad * ScaleRatio - offset.Y), radius, pad > 0);
        map.View = new RectangleF((offset.X / ScaleRatio - pad) / pixels.Width, (offset.Y / ScaleRatio - pad) / pixels.Height,
            area.Width / ScaleRatio / pixels.Width, area.Height / ScaleRatio / pixels.Height);
        map.Invalidate();
    }

    internal void ScrollWheel(int delta, bool shift)
    {
        int jump = (int)Math.Round(-delta * LogicalToDeviceUnits(66) / 120d);
        if ((shift || !vertical.Visible) && horizontal.Visible) { Pan(jump, 0); }
        else { Pan(0, jump); }
    }

    private sealed class Navigator : Control
    {
        internal ScreenshotCanvas? Canvas;
        internal RectangleF View;
        private Rectangle image;
        private Bitmap? thumbnail;
        internal event Action<float, float>? Navigate;
        internal Navigator()
        {
            DoubleBuffered = true;
            BackColor = Color.FromArgb(40, 42, 46);
            Cursor = Cursors.Hand;
            AccessibleName = "长图导航，单击或拖动定位";
        }
        internal void RefreshImage()
        {
            thumbnail?.Dispose();
            thumbnail = null;
            Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Canvas == null || Canvas.IsDisposed) { return; }
            int margin = LogicalToDeviceUnits(7);
            Size size = Canvas.PixelSize;
            float ratio = Math.Min((Width - 2 * margin) / (float)size.Width, (Height - 2 * margin) / (float)size.Height);
            int w = Math.Max(1, (int)(size.Width * ratio)), h = Math.Max(1, (int)(size.Height * ratio));
            image = new Rectangle((Width - w) / 2, (Height - h) / 2, w, h);
            if (thumbnail?.Size != image.Size)
            {
                thumbnail?.Dispose();
                thumbnail = new Bitmap(w, h);
                using var g = Graphics.FromImage(thumbnail);
                Canvas.DrawThumbnail(g, new Rectangle(0, 0, w, h));
            }
            e.Graphics.DrawImageUnscaled(thumbnail, image.Location);
            var box = Rectangle.Intersect(image, Rectangle.Ceiling(new RectangleF(image.X + View.Left * w, image.Y + View.Top * h,
                Math.Max(2, View.Width * w), Math.Max(2, View.Height * h))));
            using var mask = new Region(image);
            mask.Exclude(box);
            using var tint = new SolidBrush(Color.FromArgb(105, Color.Black));
            e.Graphics.FillRegion(tint, mask);
            using var border = new Pen(Color.FromArgb(65, 171, 255), LogicalToDeviceUnits(2));
            e.Graphics.DrawRectangle(border, box);
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { Capture = true; OnMouseMove(e); }
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (Capture && !image.IsEmpty)
            {
                Navigate?.Invoke(Math.Clamp((e.X - image.X) / (float)image.Width, 0, 1), Math.Clamp((e.Y - image.Y) / (float)image.Height, 0, 1));
            }
        }
        protected override void OnMouseUp(MouseEventArgs e) => Capture = false;
        protected override void Dispose(bool disposing)
        {
            if (disposing) { thumbnail?.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
