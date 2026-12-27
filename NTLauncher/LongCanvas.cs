using System.Drawing.Drawing2D;

namespace NTLauncher;

internal sealed partial class ScreenshotCanvas
{
    private float? viewScale;
    private PointF viewOrigin;
    private int previewRadius;
    private bool previewShadow;
    private enum DocumentDrag { None, Pan, Mark, Cut }
    private DocumentDrag drag;
    private Point down, panLast, dragOffset;
    private int selected = -1;
    private Stroke? SelectedStroke => selected >= 0 && selected < history.Count ? history[selected] as Stroke : null;
    internal bool HasSelectedStroke => SelectedStroke != null;
    internal bool SpacePan { get; set; }
    internal bool Drawing => gesture != null || drag != DocumentDrag.None;
    internal CutMode Cutting { get; private set; }
    internal Rectangle CutSelection { get; private set; }
    internal event Action? SelectionChanged;
    internal event Action<int, int>? PanDocument;
    internal event Action? EditRequested;

    internal void SetViewport(float scale, PointF location, int radius, bool shadow)
    {
        viewScale = scale;
        viewOrigin = location;
        previewRadius = radius;
        previewShadow = shadow;
        ResetErasePointer();
        UpdateBrushPointer(null);
        PositionTextBox();
        Invalidate();
    }

    internal void DrawThumbnail(Graphics g, Rectangle destination)
    {
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.DrawImage(rendered, destination, 0, 0, rendered.Width, rendered.Height, GraphicsUnit.Pixel);
    }

    private void PaintDocumentFrame(Graphics g, RectangleF target)
    {
        if (!previewShadow && previewRadius == 0) { return; }
        using var transform = g.Transform;
        g.TranslateTransform(target.X, target.Y);
        g.ScaleTransform(ScaleFactor, ScaleFactor);
        if (previewShadow) { ImageFinish.Shadow(g, new Rectangle(Point.Empty, PixelSize), previewRadius); }
        using var outline = ImageFinish.Outline(PixelSize, previewRadius);
        g.SetClip(outline, CombineMode.Intersect);
        g.Transform = transform;
    }

    internal void StartCut(CutMode mode)
    {
        ClearDocumentSelection();
        Cutting = mode;
        Cursor = mode == CutMode.None ? Cursors.Default : Cursors.Cross;
        SelectionChanged?.Invoke();
    }

    internal void ClearDocumentSelection()
    {
        if (!IsDocument) { return; }
        bool notify = HasSelectedStroke || Cutting != CutMode.None;
        selected = -1;
        Cutting = CutMode.None;
        CutSelection = Rectangle.Empty;
        CancelDocumentDrag();
        if (Tool == ScreenshotTool.Select) { Cursor = Cursors.Default; }
        if (notify) { SelectionChanged?.Invoke(); Invalidate(); }
    }

    private Rectangle StrokeBounds(Stroke mark)
    {
        var points = mark.Points;
        var first = points[0];
        Rectangle r;
        if (mark.Kind == ScreenshotTool.Text)
        {
            using var font = new Font("Microsoft YaHei UI", mark.TextSize, FontStyle.Regular, GraphicsUnit.Pixel);
            r = new Rectangle(first, TextRenderer.MeasureText(mark.Caption, font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix));
        }
        else if (mark.Kind == ScreenshotTool.Number)
        {
            int radius = (int)Math.Ceiling(mark.TextSize * Math.Max(.85, mark.Caption.Length * .35));
            r = new Rectangle(first.X - radius, first.Y - radius, 2 * radius, 2 * radius);
        }
        else
        {
            r = Rectangle.FromLTRB(points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X), points.Max(p => p.Y));
            int pad = mark.Kind == ScreenshotTool.Highlight ? Math.Max(5, mark.Thickness * 2) : Math.Max(1, mark.Thickness);
            r.Inflate(pad, pad);
        }
        r.Offset(mark.Offset);
        return r;
    }

    private int HitStroke(Point location)
    {
        if (!ImageBounds.Contains(location)) { return -1; }
        var pixel = ImagePixel(location);
        int tolerance = Math.Max(2, (int)Math.Ceiling(LogicalToDeviceUnits(4) / ScaleFactor));
        for (int i = history.Count - 1; i >= 0; i--)
        {
            if (history[i] is ClearMark) { break; }
            if (history[i] is ImageCut cut) { pixel = cut.ToSource(pixel); continue; }
            if (history[i] is not Stroke mark) { continue; }
            var bounds = StrokeBounds(mark);
            if (!Rectangle.Inflate(bounds, tolerance, tolerance).Contains(pixel.Location)) { continue; }
            if (mark.Kind is ScreenshotTool.Text or ScreenshotTool.Number) { return i; }
            var p = pixel.Location - (Size)mark.Offset;
            var points = mark.Points;
            if (points.Count < 2) { return i; }
            using var path = new GraphicsPath();
            if (mark.Kind is ScreenshotTool.Rectangle or ScreenshotTool.Ellipse)
            {
                var r = Rectangle.FromLTRB(Math.Min(points[0].X, points[^1].X), Math.Min(points[0].Y, points[^1].Y),
                    Math.Max(points[0].X, points[^1].X), Math.Max(points[0].Y, points[^1].Y));
                if (mark.Kind == ScreenshotTool.Rectangle) { path.AddRectangle(r); } else { path.AddEllipse(r); }
                if (mark.Filled && path.IsVisible(p)) { return i; }
            }
            else { path.AddLines(points.ToArray()); }
            using var pen = new Pen(Color.Black, tolerance * 2 + (mark.Kind == ScreenshotTool.Highlight ? Math.Max(10, mark.Thickness * 4) : mark.Thickness));
            if (path.IsOutlineVisible(p, pen)) { return i; }
        }
        return -1;
    }

    private bool HandleDocumentDown(MouseEventArgs e)
    {
        if (!IsDocument || gesture != null) { return false; }
        bool pan = e.Button == MouseButtons.Middle || e.Button == MouseButtons.Left && SpacePan;
        if (!pan && (e.Button != MouseButtons.Left || Tool != ScreenshotTool.Select)) { return false; }
        Focus();
        down = panLast = e.Location;
        dragOffset = Point.Empty;
        if (pan) { drag = DocumentDrag.Pan; }
        else if (Cutting != CutMode.None)
        {
            if (!ImageBounds.Contains(down)) { return true; }
            drag = DocumentDrag.Cut;
            cutStart = ImagePixel(down);
            CutSelection = Rectangle.Empty;
        }
        else
        {
            int hit = HitStroke(down);
            selected = hit;
            drag = hit < 0 ? DocumentDrag.Pan : DocumentDrag.Mark;
            if (hit >= 0 && e.Clicks > 1)
            {
                drag = DocumentDrag.None;
                SelectionChanged?.Invoke();
                BeginInvoke(new Action(() => EditRequested?.Invoke()));
                return true;
            }
        }
        Capture = true;
        Cursor = drag == DocumentDrag.Cut ? Cursors.Cross : Cursors.SizeAll;
        Invalidate();
        return true;
    }

    private Rectangle cutStart;
    private bool HandleDocumentMove(MouseEventArgs e)
    {
        if (drag == DocumentDrag.None) { return false; }
        if (drag == DocumentDrag.Pan)
        {
            PanDocument?.Invoke(panLast.X - e.X, panLast.Y - e.Y);
            panLast = e.Location;
            return true;
        }
        if (drag == DocumentDrag.Cut)
        {
            var range = Rectangle.Union(cutStart, ImagePixel(e.Location));
            CutSelection = Cutting switch
            {
                CutMode.Rows => new Rectangle(0, range.Top, rendered.Width, range.Height),
                CutMode.Columns => new Rectangle(range.Left, 0, range.Width, rendered.Height),
                _ => range
            };
            SelectionChanged?.Invoke();
        }
        else if (SelectedStroke != null)
        {
            // 裁剪过的图层在当时的原图坐标中移动，跨过已删行或列也须扣除断点。
            var from = ImagePixel(down);
            var to = ImagePixel(e.Location);
            for (int i = history.Count - 1; i > selected; i--)
            {
                if (history[i] is ImageCut cut) { from = cut.ToSource(from); to = cut.ToSource(to); }
            }
            dragOffset = to.Location - (Size)from.Location;
        }
        Invalidate();
        return true;
    }

    private bool HandleDocumentUp(MouseEventArgs e)
    {
        if (IsDisposed || drag == DocumentDrag.None) { return false; }
        HandleDocumentMove(e);
        var delta = dragOffset;
        bool move = drag == DocumentDrag.Mark && !delta.IsEmpty;
        CancelDocumentDrag();
        Capture = false;
        if (move && SelectedStroke is { } stroke)
        {
            var next = stroke.Duplicate();
            next.Offset += (Size)delta;
            Commit(new StrokeChange(selected, stroke, next));
        }
        // 等鼠标释放后再展开属性工具，按下瞬间改变视口会把单击误判成拖动。
        SelectionChanged?.Invoke();
        return true;
    }

    private void CancelDocumentDrag()
    {
        if (drag == DocumentDrag.None) { return; }
        drag = DocumentDrag.None;
        dragOffset = Point.Empty;
        Cursor = Cutting == CutMode.None ? Cursors.Default : Cursors.Cross;
        Invalidate();
    }

    internal void DeleteSelectedStroke()
    {
        if (SelectedStroke is not { } mark) { return; }
        int index = selected;
        ClearDocumentSelection();
        Commit(new StrokeChange(index, mark, new DeletedStroke()));
    }

    internal void EditSelectedStroke(Form owner)
    {
        if (SelectedStroke is not { } mark) { return; }
        bool text = mark.Kind is ScreenshotTool.Text or ScreenshotTool.Number;
        using var dialog = new StrokeDialog(owner, mark.Kind, mark.Caption, mark.Ink, text ? (int)mark.TextSize : mark.Thickness, mark.Filled);
        if (WindowVisibility.ShowCaptureDialog(dialog, owner) != DialogResult.OK) { return; }
        var next = mark.Duplicate();
        next.Ink = dialog.Ink;
        if (text)
        {
            next.Caption = dialog.Caption;
            next.TextSize = dialog.Weight;
        }
        else { next.Thickness = dialog.Weight; }
        next.Filled = dialog.Filled;
        Commit(new StrokeChange(selected, mark, next));
    }

    private void PaintDocumentSelection(Graphics g)
    {
        if (!IsDocument) { return; }
        var r = CutSelection;
        if (SelectedStroke is { } mark)
        {
            r = StrokeBounds(mark);
            r.Offset(dragOffset);
            r = CurrentBounds(mark, r);
        }
        if (r.Width <= 0 || r.Height <= 0) { return; }
        var box = Rectangle.Ceiling(new RectangleF(viewOrigin.X + r.X * ScaleFactor, viewOrigin.Y + r.Y * ScaleFactor,
            r.Width * ScaleFactor, r.Height * ScaleFactor));
        if (Cutting == CutMode.Crop)
        {
            using var outside = new Region(ImageBounds);
            outside.Exclude(box);
            using var mask = new SolidBrush(Color.FromArgb(140, Color.Black));
            g.FillRegion(mask, outside);
        }
        bool deleting = Cutting is CutMode.Rows or CutMode.Columns;
        if (deleting)
        {
            using var fill = new SolidBrush(Color.FromArgb(95, Color.Tomato));
            g.FillRectangle(fill, box);
        }
        using var border = new Pen(deleting ? Color.Tomato : Color.DodgerBlue, LogicalToDeviceUnits(2)) { DashStyle = DashStyle.Dash };
        g.DrawRectangle(border, box);
    }
}
