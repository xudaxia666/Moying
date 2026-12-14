using System.Drawing.Drawing2D;

namespace NTLauncher;

internal sealed class CapturePreview : Panel
{
    private readonly Bitmap image;
    private Size scaled;
    private int inset;
    private bool arranging;

    internal DocumentZoom Zoom { get; private set; }
    internal event EventHandler? ZoomChanged;

    internal CapturePreview(Bitmap image)
    {
        this.image = image;
        Zoom = image.Height >= image.Width * 1.6 ? DocumentZoom.FitWidth : DocumentZoom.FitAll;
        BackColor = Color.FromArgb(241, 244, 248);
        DoubleBuffered = true;
        AutoScroll = true;
        SetStyle(ControlStyles.Selectable, true);
        UpdatePreview();
    }

    internal void SetZoom(DocumentZoom zoom)
    {
        if (Zoom == zoom)
        {
            return;
        }
        Zoom = zoom;
        UpdatePreview();
        ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdatePreview();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (arranging || image == null || Width <= 0 || Height <= 0 || Disposing || IsDisposed)
        {
            return;
        }
        arranging = true;
        try
        {
            var previous = scaled;
            var scroll = AutoScrollPosition;
            inset = LogicalToDeviceUnits(12);
            int width = Math.Max(1, Width - inset * 2), height = Math.Max(1, Height - inset * 2);
            double scale = Math.Min(2, width / (double)image.Width);
            if (Zoom == DocumentZoom.Actual)
            {
                scale = 1;
            }
            else if (Zoom == DocumentZoom.FitAll)
            {
                scale = Math.Min(scale, height / (double)image.Height);
            }
            else if (Math.Round(image.Height * scale) > height)
            {
                // 长图按出现纵向滚动条后的可用宽度计算，避免再挤出横向滚动条。
                width = Math.Max(1, width - SystemInformation.GetVerticalScrollBarWidthForDpi(DeviceDpi));
                scale = Math.Min(2, width / (double)image.Width);
            }
            scaled = new Size(Math.Max(1, (int)Math.Round(image.Width * scale)), Math.Max(1, (int)Math.Round(image.Height * scale)));
            AutoScrollMinSize = scaled + new Size(2 * inset, 2 * inset);
            if (!previous.IsEmpty && previous != scaled && !scroll.IsEmpty)
            {
                // 尺寸改变后尽量保留长图原来读到的位置。
                AutoScrollPosition = new Point((int)Math.Round(-scroll.X * (double)scaled.Width / previous.Width),
                    (int)Math.Round(-scroll.Y * (double)scaled.Height / previous.Height));
            }
            Invalidate();
        }
        finally { arranging = false; }
    }

    private Rectangle ImageBounds => new(
        Math.Max(inset, (ClientSize.Width - scaled.Width) / 2) + AutoScrollPosition.X,
        Math.Max(inset, (ClientSize.Height - scaled.Height) / 2) + AutoScrollPosition.Y,
        scaled.Width, scaled.Height);

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        base.OnMouseDown(e);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        var bounds = ImageBounds;
        if (e.Button != MouseButtons.Left || !bounds.Contains(e.Location))
        {
            return;
        }
        SetZoom(Zoom == DocumentZoom.Actual ? DocumentZoom.FitAll : DocumentZoom.Actual);
        if (Zoom == DocumentZoom.Actual)
        {
            AutoScrollPosition = new Point(
                Math.Max(0, inset + (int)((e.X - bounds.X) * (double)image.Width / bounds.Width) - ClientSize.Width / 2),
                Math.Max(0, inset + (int)((e.Y - bounds.Y) * (double)image.Height / bounds.Height) - ClientSize.Height / 2));
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var bounds = ImageBounds;
        var visible = Rectangle.Intersect(bounds, ClientRectangle);
        if (visible.Width <= 0 || visible.Height <= 0)
        {
            return;
        }
        // 只反算可见区域对应的原图像素，滚动时无需创建整幅长图的缩放副本或同尺寸控件。
        float x = image.Width / (float)bounds.Width, y = image.Height / (float)bounds.Height;
        var source = new RectangleF((visible.X - bounds.X) * x, (visible.Y - bounds.Y) * y, visible.Width * x, visible.Height * y);
        e.Graphics.InterpolationMode = scaled == image.Size ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
        e.Graphics.DrawImage(image, visible, source, GraphicsUnit.Pixel);
    }
}
