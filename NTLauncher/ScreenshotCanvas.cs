using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace NTLauncher;

internal enum ScreenshotTool
{
    Select, Rectangle, Ellipse, Arrow, Pen, Highlight, Mosaic, Text, Number, Watermark, EraseRedaction
}

internal sealed partial class ScreenshotCanvas : Control
{
    private abstract class Mark
    {
        public Point Offset
        {
            get; set;
        }

        public void Draw(Graphics graphics)
        {
            var state = graphics.Save();
            try
            {
                graphics.TranslateTransform(Offset.X, Offset.Y);
                Paint(graphics);
            }
            finally { graphics.Restore(state); }
        }

        protected abstract void Paint(Graphics graphics);
    }

    private sealed class ClearMark : Mark
    {
        protected override void Paint(Graphics graphics)
        {
        }
    }

    private sealed class RedactionMark(List<Rectangle> regions, Brush cover, bool automatic) : Mark
    {
        public bool Automatic { get; } = automatic;
        public List<Rectangle> Regions { get; } = regions;

        protected override void Paint(Graphics graphics)
        {
            graphics.SmoothingMode = SmoothingMode.None;
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            foreach (var region in Regions) { graphics.FillRectangle(cover, region); }
        }
    }

    // 手动打码以整笔为单位，自动打码定位到批次中的一个框。坐标始终相对原图层，裁剪后仍能原位撤销。
    private readonly record struct RedactionHit(Mark Layer, Rectangle Region, int Index = 0)
    {
        public Rectangle Bounds => new(Region.Location + (Size)Layer.Offset, Region.Size);
    }

    private sealed class RemoveRedaction(RedactionHit target) : Mark
    {
        public RedactionHit Target { get; } = target;
        public void Apply()
        {
            if (Target.Layer is MosaicStroke stroke) { stroke.Removed = true; }
            else { ((RedactionMark)Target.Layer).Regions.RemoveAt(Target.Index); }
        }
        public void Restore()
        {
            if (Target.Layer is MosaicStroke stroke) { stroke.Removed = false; }
            else { ((RedactionMark)Target.Layer).Regions.Insert(Target.Index, Target.Region); }
        }
        protected override void Paint(Graphics graphics) { }
    }

    private sealed class Watermark(string text, Color color, WatermarkStyle style, Size frame, WatermarkStamp stamp) : Mark
    {
        public string Text { get; } = text;
        public Color Color { get; } = color;
        public WatermarkStyle Style { get; } = style;
        // 以首次添加时的选区为基准，裁剪或撤销时只移动原有图案，不重新排版。
        public Size Frame { get; } = frame;
        public float FontSize => ResolveWatermarkSize(Style, Frame);
        protected override void Paint(Graphics g)
        {
            // 完全透明时保留文字和样式供继续编辑，导出不留下文字或阴影。
            if (Text.Length > 0 && Style.Transparency < 100)
            {
                stamp.Paint(g, this);
            }
        }
    }

    // 选区共享预先旋转的透明字样。密度只改变平铺间距，无须重新栅格化文字。
    private sealed class WatermarkStamp : IDisposable
    {
        private (string Text, int Argb, float FontSize, int Angle) cached;
        private readonly record struct Slice(Bitmap Image, int X, int Y);
        private List<Slice> slices = [];
        private SizeF size;
        private double sine, cosine;

        public void Paint(Graphics g, Watermark mark)
        {
            var style = mark.Style;
            float fontSize = mark.FontSize;
            // 只给水印字样叠加 Alpha，缓存随透明度失效，标注色板仍使用原色。
            int alpha = (int)Math.Round((100 - style.Transparency) * 255d / 100);
            var ink = Color.FromArgb(alpha, mark.Color);
            if (slices.Count == 0 || cached != (mark.Text, ink.ToArgb(), fontSize, style.Angle))
            {
                Build(mark.Text, ink, fontSize, style.Angle);
            }
            // 只缩放空白，密集档也保留文字自身的宽高，长文本不会互相覆盖。
            float gap = fontSize * (style.Density switch
            {
                WatermarkDensity.Sparse => 3f,
                WatermarkDensity.Loose => 1.75f,
                WatermarkDensity.Compact => .55f,
                WatermarkDensity.Dense => .2f,
                _ => 1f
            });
            int stepX = (int)Math.Ceiling(size.Width + gap * 3);
            int stepY = (int)Math.Ceiling(size.Height + gap * 2);
            // 窄选区可能只截到两行之间的空白，尤其是大字号竖排时。将一枚字样对准选区中心。
            if (Math.Min(mark.Frame.Width, mark.Frame.Height) < 2 * stepY)
            {
                g.TranslateTransform((int)Math.Round((mark.Frame.Width - size.Width * cosine - size.Height * sine) / 2),
                    (int)Math.Round((mark.Frame.Height + size.Width * sine - size.Height * cosine) / 2));
            }
            var clip = g.VisibleClipBounds;
            // 将可见区域反转到文字坐标系，正负倾角的极值落在不同的角上。预留阴影和奇数行的半格偏移。
            double minY = clip.Top * cosine + Math.Min(clip.Left * sine, clip.Right * sine);
            double maxY = clip.Bottom * cosine + Math.Max(clip.Left * sine, clip.Right * sine);
            double minX = clip.Left * cosine - Math.Max(clip.Top * sine, clip.Bottom * sine);
            double maxX = clip.Right * cosine - Math.Min(clip.Top * sine, clip.Bottom * sine);
            int firstRow = (int)Math.Floor((minY - size.Height - 4) / stepY);
            int lastRow = (int)Math.Ceiling((maxY + 4) / stepY);
            int firstCol = (int)Math.Floor((minX - size.Width - 4) / stepX) - 1;
            int lastCol = (int)Math.Ceiling((maxX + 4) / stepX);
            for (int row = firstRow; row <= lastRow; row++)
            {
                int y = row * stepY, shift = (row & 1) * (stepX / 2);
                for (int col = firstCol; col <= lastCol; col++)
                {
                    int x = col * stepX + shift;
                    int dx = (int)Math.Round(x * cosine + y * sine);
                    int dy = (int)Math.Round(y * cosine - x * sine);
                    foreach (var part in slices)
                    {
                        int px = dx + part.X, py = dy + part.Y;
                        if (clip.IntersectsWith(new Rectangle(px, py, part.Image.Width, part.Image.Height)))
                        {
                            g.DrawImageUnscaled(part.Image, px, py);
                        }
                    }
                }
            }
        }

        private void Build(string text, Color color, float fontSize, int angle)
        {
            using var font = new Font("Microsoft YaHei UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            using var measure = new Bitmap(1, 1);
            using var graphics = Graphics.FromImage(measure);
            var measured = graphics.MeasureString(text, font);
            // 阴影最多保持原来的深度，文字变淡时按原 Alpha 比例同步淡出，避免加深水印反而压暗文字颜色。
            int shadowAlpha = Math.Min(56, (int)Math.Round(color.A * 56d / 82));
            using var shadow = new SolidBrush(Color.FromArgb(shadowAlpha, Color.Black));
            using var foreground = new SolidBrush(color);
            var next = new List<Slice>();
            var (sin, cos) = Math.SinCos(-angle * Math.PI / 180);
            int width = (int)Math.Ceiling(measured.Width) + 3, height = (int)Math.Ceiling(measured.Height) + 3;
            var bounds = Rectangle.FromLTRB(
                (int)Math.Floor(Math.Min(0, height * sin)) - 2, (int)Math.Floor(Math.Min(0, -width * sin)) - 2,
                (int)Math.Ceiling(width * cos + Math.Max(0, height * sin)) + 2,
                (int)Math.Ceiling(height * cos + Math.Max(0, -width * sin)) + 2);
            // 沿文字的主方向分片，接近竖直时改按 Y 切片，避免除以接近 0 的余弦。
            bool vertical = Math.Abs(sin) > cos;
            int start = vertical ? bounds.Top : bounds.Left, end = vertical ? bounds.Bottom : bounds.Right;
            double along = vertical ? cos : sin, across = vertical ? sin : cos;
            const int sliceWidth = 192;
            try
            {
                // 长字符串倾斜后的外接矩形大多透明。先排版一次，再沿字带切成窄片，避免分配/混合大片空像素。
                using var strip = end - start > sliceWidth ? new Bitmap(width, height, PixelFormat.Format32bppPArgb) : null;
                void Glyphs(Graphics g)
                {
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    g.DrawString(text, font, shadow, 1, 1);
                    g.DrawString(text, font, foreground, 0, 0);
                }
                if (strip != null)
                {
                    using var layout = Graphics.FromImage(strip);
                    Glyphs(layout);
                }
                for (int from = start; from < end; from += sliceWidth)
                {
                    int to = Math.Min(from + sliceWidth, end);
                    // 字带内的原始纵坐标为 x * sin + y * cos，取该片内上下两条边的最远交点。
                    double a = -Math.Max(from * along, to * along) / across;
                    double b = (height - Math.Min(from * along, to * along)) / across;
                    int low = Math.Max(vertical ? bounds.Left : bounds.Top, (int)Math.Floor(Math.Min(a, b)) - 3);
                    int high = Math.Min(vertical ? bounds.Right : bounds.Bottom, (int)Math.Ceiling(Math.Max(a, b)) + 3);
                    var part = vertical ? Rectangle.FromLTRB(low, from, high, to) : Rectangle.FromLTRB(from, low, to, high);
                    var image = new Bitmap(part.Width, part.Height, PixelFormat.Format32bppPArgb);
                    next.Add(new Slice(image, part.X, part.Y));
                    using var g = Graphics.FromImage(image);
                    g.TranslateTransform(-part.X, -part.Y);
                    g.RotateTransform(angle);
                    if (strip == null)
                    {
                        Glyphs(g);
                    }
                    else
                    {
                        g.DrawImage(strip, new Rectangle(Point.Empty, strip.Size), 0, 0, strip.Width, strip.Height, GraphicsUnit.Pixel);
                    }
                }
            }
            catch { foreach (var part in next) { part.Image.Dispose(); } throw; }
            Dispose();
            slices = next;
            cached = (text, color.ToArgb(), fontSize, angle);
            size = measured;
            (sine, cosine) = (sin, cos);
        }
        public void Dispose()
        {
            foreach (var part in slices)
            {
                part.Image.Dispose();
            }
            slices.Clear();
        }
    }

    private abstract class Gesture : Mark
    {
        // 返回原图坐标中的变化范围，缩放和边缘留白统一由画布处理。
        public abstract Rectangle Extend(Rectangle pixel);
        public virtual bool Empty => false;

        protected static Rectangle Segment(Point a, Point b, int pad) =>
            Rectangle.FromLTRB(Math.Min(a.X, b.X) - pad, Math.Min(a.Y, b.Y) - pad,
                Math.Max(a.X, b.X) + pad + 1, Math.Max(a.Y, b.Y) + pad + 1);

        protected static void DrawPath(Graphics g, Pen pen, List<Point> points)
        {
#if NET9_0_OR_GREATER
            // 绘制期间只读当前笔迹，避免每次移动都复制增长中的点集。
            g.DrawLines(pen, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(points));
#else
            g.DrawLines(pen, points.ToArray());
#endif
        }
    }

    private static TextureBrush CreateMosaicTexture()
    {
        // 格纹只取固定的不透明灰阶，完全不读取截图。改变遮盖下的原文不会改变输出色块。
        const int cell = 8, side = 16;
        using var tile = new Bitmap(cell * side, cell * side, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(tile))
        using (var block = new SolidBrush(Color.Black))
        {
            var random = new Random(412);
            for (int y = 0; y < side; y++)
            {
                for (int x = 0; x < side; x++)
                {
                    int gray = 64 + random.Next(7) * 14;
                    block.Color = Color.FromArgb(gray, gray + 4, gray + 8);
                    graphics.FillRectangle(block, x * cell, y * cell, cell, cell);
                }
            }
        }
        return new TextureBrush(tile, WrapMode.Tile);
    }

    private sealed class MosaicStroke(Rectangle start, MosaicMode mode, int diameter, TextureBrush texture) : Gesture
    {
        private readonly Rectangle firstPixel = start;
        private readonly List<Point> points = [Center(start)];
        private Rectangle area = start;
        public bool Removed { get; set; }
        public bool IsBrush => mode == MosaicMode.Brush;
        public Rectangle Bounds => IsBrush ? Rectangle.Inflate(area, (diameter + 1) / 2, (diameter + 1) / 2) : area;

        private static Point Center(Rectangle pixel) => new(pixel.Left + pixel.Width / 2, pixel.Top + pixel.Height / 2);

        public override Rectangle Extend(Rectangle pixel)
        {
            if (mode == MosaicMode.Rectangle)
            {
                // 只保留起点到当前端点的范围，反向拖动和缩回都不会留下之前的预览。
                var previous = area;
                area = Rectangle.Union(firstPixel, pixel);
                return previous == area ? Rectangle.Empty : Rectangle.Union(previous, area);
            }
            var point = Center(pixel);
            var last = points[^1];
            if (point == last) { return Rectangle.Empty; }
            points.Add(point);
            area = Rectangle.Union(area, pixel);
            return Segment(last, point, (diameter + 1) / 2);
        }

        protected override void Paint(Graphics g)
        {
            if (Removed) { return; }
            // 无抗锯齿、无半透明混合。预览、提交和撤销重放共用同一条路径，笔刷两次采样间连续覆盖。
            g.CompositingMode = CompositingMode.SourceCopy;
            g.SmoothingMode = SmoothingMode.None;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            if (mode == MosaicMode.Rectangle)
            {
                g.FillRectangle(texture, area);
                return;
            }
            // 奇数直径的中心落在像素中心，偶数直径落在像素边界，避免 1 px 笔画整体错开一行。
            if (points.Count > 1 && (diameter & 1) != 0) { g.PixelOffsetMode = PixelOffsetMode.None; }
            PaintBrush(g, texture, diameter);
        }

        private void PaintBrush(Graphics g, Brush brush, int width)
        {
            if (points.Count == 1)
            {
                var point = points[0];
                if (width == 1)
                {
                    g.FillRectangle(brush, point.X, point.Y, 1, 1);
                }
                else
                {
                    g.FillEllipse(brush, point.X - width / 2, point.Y - width / 2, width, width);
                }
                return;
            }
            using var pen = new Pen(brush, width)
            {
                StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
            };
            DrawPath(g, pen, points);
        }

        public bool HitTest(Rectangle pixel, ref Bitmap? sample)
        {
            if (Removed || !Bounds.IntersectsWith(pixel)) { return false; }
            if (!IsBrush) { return true; }
            // 只栅格化指针所占的原图像素（通常为 1×1），复用真实笔刷的圆头、转角和奇偶像素对齐。
            // 仅测这一笔的透明度，不从最终画面猜测命中对象，也不把曲线包围盒里的空白当成笔迹。
            if (sample == null || sample.Width < pixel.Width || sample.Height < pixel.Height)
            {
                sample?.Dispose();
                sample = new Bitmap(pixel.Width, pixel.Height, PixelFormat.Format32bppArgb);
            }
            using (var g = Graphics.FromImage(sample))
            {
                g.Clear(Color.Transparent);
                g.TranslateTransform(-pixel.X, -pixel.Y);
                Paint(g);
            }
            for (int y = 0; y < pixel.Height; y++)
            for (int x = 0; x < pixel.Width; x++)
            {
                if (sample.GetPixel(x, y).A != 0) { return true; }
            }
            return false;
        }

        public void Highlight(Graphics g, RectangleF image, float scale)
        {
            var state = g.Save();
            try
            {
                g.SetClip(image, CombineMode.Intersect);
                g.TranslateTransform(image.X + Offset.X * scale, image.Y + Offset.Y * scale);
                g.ScaleTransform(scale, scale);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using var glow = new SolidBrush(Color.FromArgb(155, 53, 188, 255));
                PaintBrush(g, glow, diameter + (int)Math.Ceiling(3 / scale));
            }
            finally { g.Restore(state); }
        }
    }

    private sealed class Stroke(ScreenshotTool kind, Point start, Color color, int width, int textSize) : Gesture
    {
        public ScreenshotTool Kind { get; } = kind;
        public NumberStyle NumberStyle { get; init; }
        public bool Filled { get; set; }
        public Color Ink { get; set; } = color;
        public int Thickness { get; set; } = width;
        // 落笔后只读坐标，修改时只复制样式和位置。
        public Stroke Duplicate() => (Stroke)MemberwiseClone();
        public List<Point> Points { get; } = [start];
        public string Caption { get; set; } = "";
        public float TextSize { get; set; } = textSize;

        public override bool Empty => Kind switch
        {
            ScreenshotTool.Rectangle or ScreenshotTool.Ellipse => Points[0].X == Points[^1].X || Points[0].Y == Points[^1].Y,
            ScreenshotTool.Arrow => Points[0] == Points[^1],
            _ => false
        };

        public override Rectangle Extend(Rectangle pixel)
        {
            Point point = pixel.Location, last = Points[^1];
            if (point == last)
            {
                return Rectangle.Empty;
            }
            bool shape = Kind is ScreenshotTool.Rectangle or ScreenshotTool.Ellipse or ScreenshotTool.Arrow;
            if (shape && Points.Count > 1)
            {
                Points[^1] = point;
            }
            else
            {
                Points.Add(point);
            }
            // 可缩回的形状必须擦除旧轮廓，箭头还要覆盖自定义箭头帽。自由笔只改变末端。
            int pad = Kind == ScreenshotTool.Arrow ? Thickness * 6 : Kind == ScreenshotTool.Highlight ? Math.Max(5, Thickness * 2) : Thickness;
            return shape ? Rectangle.Union(Segment(Points[0], last, pad), Segment(Points[0], point, pad))
                : Segment(last, point, pad);
        }

        protected override void Paint(Graphics g)
        {
            var color = Ink;
            int width = Thickness;
            Point first = Points[0], last = Points[^1];
            var bounds = Rectangle.FromLTRB(Math.Min(first.X, last.X), Math.Min(first.Y, last.Y),
                Math.Max(first.X, last.X), Math.Max(first.Y, last.Y));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(color, width) { LineJoin = LineJoin.Round };
            using var ink = new SolidBrush(color);
            switch (Kind)
            {
                case ScreenshotTool.Rectangle:
                    if (bounds.Width > 0 && bounds.Height > 0)
                    {
                        if (Filled)
                        {
                            // 填充只占拖选范围，不受上一次框线宽度影响。
                            g.SmoothingMode = SmoothingMode.None;
                            g.FillRectangle(ink, bounds);
                        }
                        else { g.DrawRectangle(pen, bounds); }
                    }
                    break;
                case ScreenshotTool.Ellipse:
                    if (bounds.Width > 0 && bounds.Height > 0)
                    {
                        if (Filled) { g.FillEllipse(ink, bounds); }
                        else { g.DrawEllipse(pen, bounds); }
                    }
                    break;
                case ScreenshotTool.Arrow:
                    if (first != last)
                    {
                        using var cap = new AdjustableArrowCap(4, 5, true);
                        pen.CustomEndCap = cap;
                        g.DrawLine(pen, first, last);
                    }
                    break;
                case ScreenshotTool.Highlight:
                case ScreenshotTool.Pen:
                    if (Kind == ScreenshotTool.Highlight)
                    {
                        pen.Color = Color.FromArgb(90, color);
                        pen.Width = Math.Max(10, width * 4);
                    }
                    pen.StartCap = pen.EndCap = LineCap.Round;
                    if (Points.Count > 1)
                    {
                        DrawPath(g, pen, Points);
                    }
                    else
                    {
                        using var dot = new SolidBrush(pen.Color);
                        g.FillEllipse(dot, first.X - pen.Width / 2, first.Y - pen.Width / 2, pen.Width, pen.Width);
                    }
                    break;
                case ScreenshotTool.Text:
                    using (var font = new Font("Microsoft YaHei UI", TextSize, FontStyle.Regular, GraphicsUnit.Pixel))
                    {
                        AnnotationTextBox.DrawCaption(g, Caption, font, ink, first);
                    }
                    break;
                case ScreenshotTool.Number:
                    using (var font = new Font("Segoe UI", TextSize, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    {
                        float diameter = Math.Max(TextSize * 1.6f, g.MeasureString(Caption, font).Width + width * 2);
                        var circle = new RectangleF(first.X - diameter / 2, first.Y - diameter / 2, diameter, diameter);
                        g.FillEllipse(ink, circle);
                        g.DrawString(Caption, font, color.GetBrightness() > .62f ? Brushes.Black : Brushes.White, circle, format);
                    }
                    break;
            }
        }
    }

    private Bitmap original;
    private Bitmap rendered;
    private readonly List<Mark> history = [];
    private readonly WatermarkStamp watermarkStamp = new();
    private Watermark? draft;
    private Bitmap? withoutWatermark;
    private Gesture? gesture;
    private TextureBrush? mosaicTexture;
    private Point? brushPointer;
    private RedactionHit? pressedRedaction;
    private Rectangle eraseOutline;
    private MosaicStroke? hoveredBrush;
    private Bitmap? eraseSample;
    private AnnotationTextBox? editor;
    private Font? editorFont;
    private Point textAnchor;
    private ScreenshotTool tool;
    public ScreenshotSettings Settings { get; private set; }
    public event EventHandler? HistoryChanged;
    internal long ContentVersion
    {
        get; private set;
    }
    internal bool CanRedo => draft == null && redo.Count > 0;
    internal Size PixelSize => rendered.Size;
    public bool CanUndo => draft != null || history.Count != 0;
    public bool FillShape { get; set; }
    public bool HasRedaction => gesture is MosaicStroke ||
        history.Skip(history.FindLastIndex(mark => mark is ClearMark) + 1)
            .Any(mark => mark is MosaicStroke { Removed: false } or RedactionMark { Regions.Count: > 0 });
    public bool HasErasableRedaction => history.Skip(history.FindLastIndex(mark => mark is ClearMark) + 1)
        .Any(mark => mark is MosaicStroke { Removed: false } or RedactionMark { Automatic: true, Regions.Count: > 0 });
    public string WatermarkText => (draft ?? VisibleWatermark())?.Text ?? "";
    public Color WatermarkColor => (draft ?? VisibleWatermark()) is { Text.Length: > 0 } mark ? mark.Color : InkColor;
    public WatermarkStyle WatermarkOptions => draft?.Style ?? Settings.Watermark;
    private static float ResolveWatermarkSize(WatermarkStyle style, Size frame) =>
        style.FontSize == 0 ? Math.Clamp(frame.Width / 24f, 16, 52) : style.FontSize;
    public float WatermarkFontSize => (draft ?? VisibleWatermark())?.FontSize ?? ResolveWatermarkSize(Settings.Watermark, rendered.Size);
    public Color InkColor
    {
        get => Settings.InkColor;
        set => Settings = Settings with { InkColor = value };
    }
    public int TextSize
    {
        get => Settings.TextSize;
        set => Settings = Settings with { TextSize = Math.Clamp(value, 12, 96) };
    }
    public NumberStyle NumberStyle
    {
        get => Settings.NumberStyle;
        set => Settings = Settings with { NumberStyle = value };
    }
    public int StrokeWidth
    {
        get => tool is ScreenshotTool.Rectangle or ScreenshotTool.Ellipse ? Settings.ShapeWidth : Settings.StrokeWidth;
        set
        {
            int width = Math.Clamp(value, 1, 32);
            Settings = tool is ScreenshotTool.Rectangle or ScreenshotTool.Ellipse
                ? Settings with { ShapeWidth = width } : Settings with { StrokeWidth = width };
        }
    }
    public int MosaicBrushSize
    {
        get => Settings.MosaicBrushSize;
        set
        {
            Settings = Settings with { MosaicBrushSize = Math.Clamp(value, 1, ScreenshotSettings.MaxMosaicBrushSize) };
            Invalidate();
        }
    }
    public MosaicMode MosaicMode
    {
        get => Settings.MosaicMode;
        set
        {
            if (value == Settings.MosaicMode) { return; }
            DiscardGesture();
            Settings = Settings with { MosaicMode = value };
            brushPointer = null;
            Invalidate();
        }
    }
    public ScreenshotTool Tool
    {
        get => tool;
        set
        {
            if (tool == value)
            {
                return;
            }
            ClearDocumentSelection();
            EndText(true);
            CommitWatermark();
            DiscardGesture();
            UpdateBrushPointer(null);
            ResetErasePointer();
            tool = value;
            Cursor = value switch
            {
                ScreenshotTool.Select or ScreenshotTool.Watermark or ScreenshotTool.EraseRedaction => Cursors.Default,
                ScreenshotTool.Text => Cursors.IBeam,
                _ => Cursors.Cross
            };
        }
    }

    public ScreenshotCanvas(Bitmap source, ScreenshotSettings settings)
    {
        ArgumentNullException.ThrowIfNull(source);
        Settings = settings;
        original = CopyPixels(source);
        try
        {
            rendered = (Bitmap)original.Clone();
        }
        catch { original.Dispose(); throw; }
        AccessibleName = "截图编辑画布";
        BackColor = Color.FromArgb(35, 38, 44);
        TabStop = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    private static Bitmap CopyPixels(Bitmap source)
    {
        // 桌面裁剪和长图已是独立 ARGB 位图。保留各自的 GDI+ 句柄，首次绘制时才分离像素。
        if (source.PixelFormat == PixelFormat.Format32bppArgb)
        {
            return (Bitmap)source.Clone();
        }
        var copy = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(copy);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(source, new Rectangle(Point.Empty, source.Size), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
            return copy;
        }
        catch { copy.Dispose(); throw; }
    }

    private float ScaleFactor => viewScale ?? Math.Max(.0001f, Math.Min(ClientSize.Width / (float)rendered.Width, ClientSize.Height / (float)rendered.Height));
    private RectangleF ImageBounds
    {
        get
        {
            float scale = ScaleFactor, w = rendered.Width * scale, h = rendered.Height * scale;
            if (viewScale.HasValue) { return new RectangleF(viewOrigin.X, viewOrigin.Y, w, h); }
            return new RectangleF((ClientSize.Width - w) / 2, (ClientSize.Height - h) / 2, w, h);
        }
    }
    private Rectangle ImagePixel(Point location)
    {
        var b = ImageBounds;
        float scale = ScaleFactor;
        int x = Math.Clamp((int)((location.X - b.Left) / scale), 0, rendered.Width - 1);
        int y = Math.Clamp((int)((location.Y - b.Top) / scale), 0, rendered.Height - 1);
        if ((Cutting == CutMode.None && tool is not (ScreenshotTool.Mosaic or ScreenshotTool.EraseRedaction)) || scale >= 1)
        {
            return new Rectangle(x, y, 1, 1);
        }
        // 缩小预览时一个屏幕像素可能对应多个原图像素，框选须覆盖首尾两端的完整像素范围。
        int right = Math.Clamp((int)Math.Ceiling((location.X + 1 - b.Left) / scale), x + 1, rendered.Width);
        int bottom = Math.Clamp((int)Math.Ceiling((location.Y + 1 - b.Top) / scale), y + 1, rendered.Height);
        return Rectangle.FromLTRB(x, y, right, bottom);
    }

    private RectangleF BrushOutline(Point point)
    {
        float size = Math.Max(1, MosaicBrushSize * ScaleFactor);
        return new RectangleF(point.X - size / 2, point.Y - size / 2, size, size);
    }

    private void UpdateBrushPointer(Point? point)
    {
        if (brushPointer == point) { return; }
        int pad = LogicalToDeviceUnits(3);
        if (brushPointer is Point old) { Invalidate(Rectangle.Inflate(Rectangle.Ceiling(BrushOutline(old)), pad, pad)); }
        brushPointer = point;
        if (point is Point next) { Invalidate(Rectangle.Inflate(Rectangle.Ceiling(BrushOutline(next)), pad, pad)); }
    }

    private RedactionHit? FindRedaction(Point location)
    {
        if (!ImageBounds.Contains(location)) { return null; }
        var pixel = ImagePixel(location);
        // 逆序命中最上面的一笔或一处。左侧隐私预览确认的黑色整段遮盖仍不参与消除。
        for (int i = history.Count - 1; i >= 0; i--)
        {
            var mark = history[i];
            if (mark is ClearMark) { break; }
            if (mark is ImageCut cut) { pixel = cut.ToSource(pixel); continue; }
            var local = pixel;
            local.Offset(-mark.Offset.X, -mark.Offset.Y);
            if (mark is MosaicStroke stroke && stroke.HitTest(local, ref eraseSample))
            {
                return new RedactionHit(stroke, stroke.Bounds);
            }
            if (mark is not RedactionMark { Automatic: true } batch) { continue; }
            for (int j = batch.Regions.Count - 1; j >= 0; j--)
            {
                if (batch.Regions[j].IntersectsWith(local)) { return new RedactionHit(batch, batch.Regions[j], j); }
            }
        }
        return null;
    }

    private void ShowEraseOutline(RedactionHit? hit)
    {
        var next = Rectangle.Empty;
        if (hit is { } target)
        {
            var region = CurrentBounds(target.Layer, target.Bounds);
            var image = ImageBounds;
            var scale = ScaleFactor;
            next = Rectangle.Intersect(ClientRectangle, Rectangle.FromLTRB(
                (int)Math.Floor(image.Left + region.Left * scale), (int)Math.Floor(image.Top + region.Top * scale),
                (int)Math.Ceiling(image.Left + region.Right * scale), (int)Math.Ceiling(image.Top + region.Bottom * scale)));
        }
        var brush = hit?.Layer is MosaicStroke { IsBrush: true } stroke && !HasCuts ? stroke : null;
        if (next == eraseOutline && hoveredBrush == brush) { return; }
        int pad = LogicalToDeviceUnits(4);
        if (!eraseOutline.IsEmpty) { Invalidate(Rectangle.Inflate(eraseOutline, pad, pad)); }
        eraseOutline = next;
        hoveredBrush = brush;
        Cursor = next.IsEmpty ? Cursors.Default : Cursors.Hand;
        if (!next.IsEmpty) { Invalidate(Rectangle.Inflate(next, pad, pad)); }
    }

    private void ResetErasePointer()
    {
        pressedRedaction = null;
        ShowEraseOutline(null);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        ResetErasePointer();
        base.OnSizeChanged(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var dest = ImageBounds;
        g.InterpolationMode = ScaleFactor >= 1 ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        var surface = draft == null ? rendered : PreviewBase();
        var clip = g.Save();
        if (viewScale.HasValue) { PaintDocumentFrame(g, dest); }
        if (IsDocument)
        {
            // 放大时目标尺寸可能远大于 GDI 的单边限制，只采样视口内的原图，并为插值保留边缘。
            float k = ScaleFactor;
            var src = RectangleF.Intersect(new RectangleF(0, 0, surface.Width, surface.Height),
                new RectangleF(-dest.Left / k - 2, -dest.Top / k - 2, ClientSize.Width / k + 4, ClientSize.Height / k + 4));
            if (src.Width > 0 && src.Height > 0)
            {
                g.DrawImage(surface, new RectangleF(dest.X + src.X * k, dest.Y + src.Y * k, src.Width * k, src.Height * k),
                    src, GraphicsUnit.Pixel);
            }
        }
        else { g.DrawImage(surface, dest, new RectangleF(0, 0, surface.Width, surface.Height), GraphicsUnit.Pixel); }
        if (draft != null || gesture != null)
        {
            var state = g.Save();
            try
            {
                g.SetClip(dest, CombineMode.Intersect);
                g.TranslateTransform(dest.X, dest.Y);
                g.ScaleTransform(ScaleFactor, ScaleFactor);
                draft?.Draw(g);
                gesture?.Draw(g);
            }
            finally { g.Restore(state); }
        }
        g.Restore(clip);
        PaintDocumentSelection(g);
        // 提示圈只画在控件上，不能写入截图或随撤销记录重放。
        if (brushPointer is Point pointer && tool == ScreenshotTool.Mosaic && MosaicMode == MosaicMode.Brush)
        {
            var circle = BrushOutline(pointer);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var edge = new Pen(Color.FromArgb(190, Color.Black), 3);
            g.DrawEllipse(edge, circle);
            g.DrawEllipse(Pens.White, circle);
        }
        if (hoveredBrush != null)
        {
            hoveredBrush.Highlight(g, dest, ScaleFactor);
        }
        else if (!eraseOutline.IsEmpty)
        {
            // 仅在屏幕预览上描边，导出和撤销重放均不包含高亮提示。
            using var outer = new Pen(Color.FromArgb(205, 12, 37, 60), LogicalToDeviceUnits(4));
            using var inner = new Pen(Color.FromArgb(83, 198, 255), LogicalToDeviceUnits(2));
            g.DrawRectangle(outer, eraseOutline);
            g.DrawRectangle(inner, eraseOutline);
        }
        base.OnPaint(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (HandleDocumentDown(e)) { return; }
        if (tool is ScreenshotTool.Select or ScreenshotTool.Watermark || e.Button != MouseButtons.Left || !ImageBounds.Contains(e.Location))
        {
            return;
        }
        EndText(true);
        Focus();
        if (tool == ScreenshotTool.EraseRedaction)
        {
            pressedRedaction = FindRedaction(e.Location);
            ShowEraseOutline(pressedRedaction);
            return;
        }
        var pixel = ImagePixel(e.Location);
        var point = pixel.Location;
        if (tool == ScreenshotTool.Text)
        {
            BeginText(point);
            return;
        }
        if (tool == ScreenshotTool.Mosaic)
        {
            gesture = new MosaicStroke(pixel, MosaicMode, MosaicBrushSize, mosaicTexture ??= CreateMosaicTexture());
            Capture = true;
            Invalidate();
            return;
        }
        if (tool == ScreenshotTool.Number)
        {
            // 两套序号独立递增。以当前可见历史为准，撤销或清空后不会跳号，切换样式也不会重排旧标记。
            int next = history.Skip(history.FindLastIndex(m => m is ClearMark) + 1).OfType<Stroke>()
                .Count(s => s.Kind == ScreenshotTool.Number && s.NumberStyle == NumberStyle) + 1;
            string Label(int n) => NumberStyle == NumberStyle.Alphabetic ? AlphabeticLabel(n) : n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (IsDocument)
            {
                // 长图允许单独删除或改写序号，按剩余个数直接编号可能与后续仍可见的标记冲突。
                var labels = history.Skip(history.FindLastIndex(m => m is ClearMark) + 1).OfType<Stroke>()
                    .Where(s => s.Kind == ScreenshotTool.Number && s.NumberStyle == NumberStyle).Select(s => s.Caption).ToHashSet();
                while (labels.Contains(Label(next))) { next++; }
            }
            Commit(new Stroke(tool, point, InkColor, 2, TextSize)
            {
                NumberStyle = NumberStyle,
                Caption = Label(next)
            });
            return;
        }
        gesture = new Stroke(tool, point, InkColor, StrokeWidth, TextSize) { Filled = FillShape };
        Capture = true;
        Invalidate();
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (HandleDocumentMove(e)) { return; }
        if (tool == ScreenshotTool.EraseRedaction)
        {
            ShowEraseOutline(FindRedaction(e.Location));
            return;
        }
        if (tool == ScreenshotTool.Mosaic && MosaicMode == MosaicMode.Brush)
        {
            UpdateBrushPointer(ImageBounds.Contains(e.Location) ? e.Location : null);
        }
        if (gesture == null)
        {
            return;
        }
        var dirty = gesture.Extend(ImagePixel(e.Location));
        if (dirty.IsEmpty) { return; }
        var bounds = ImageBounds;
        float scale = ScaleFactor;
        // 向外取整并覆盖抗锯齿边缘；预览仍用完整笔迹绘制，避免高亮叠色及马赛克接缝。
        Invalidate(Rectangle.FromLTRB(
            (int)Math.Floor(bounds.Left + dirty.Left * scale) - 3,
            (int)Math.Floor(bounds.Top + dirty.Top * scale) - 3,
            (int)Math.Ceiling(bounds.Left + dirty.Right * scale) + 3,
            (int)Math.Ceiling(bounds.Top + dirty.Bottom * scale) + 3));
    }
    protected override void OnMouseLeave(EventArgs e)
    {
        UpdateBrushPointer(null);
        ResetErasePointer();
        base.OnMouseLeave(e);
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (HandleDocumentUp(e)) { return; }
        if (e.Button == MouseButtons.Left && tool == ScreenshotTool.EraseRedaction)
        {
            // 按下与释放必须命中同一处，拖过其他打码不会连带消除。
            var pressed = pressedRedaction;
            pressedRedaction = null;
            if (pressed is { } target && FindRedaction(e.Location) == target)
            {
                Commit(new RemoveRedaction(target));
            }
            return;
        }
        if (e.Button != MouseButtons.Left || gesture == null)
        {
            return;
        }
        gesture.Extend(ImagePixel(e.Location));
        EndGesture();
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) { pressedRedaction = null; CancelDocumentDrag(); }
        if (!Capture && gesture != null)
        {
            DiscardGesture();
        }
    }

    private void EndGesture()
    {
        var stroke = gesture;
        if (stroke == null)
        {
            return;
        }
        gesture = null;
        Capture = false;
        if (stroke.Empty)
        {
            Invalidate();
            return;
        }
        Commit(stroke);
    }

    private void DiscardGesture()
    {
        if (gesture == null)
        {
            return;
        }
        gesture = null;
        Capture = false;
        Invalidate();
    }
    private static string AlphabeticLabel(int number)
    {
        string label = "";
        while (number > 0)
        {
            number--;
            label = (char)('A' + number % 26) + label;
            number /= 26;
        }
        return label;
    }

    private void BeginText(Point anchor)
    {
        textAnchor = anchor;
        var box = new AnnotationTextBox { ForeColor = InkColor };
        editor = box;
        Controls.Add(box);
        PositionTextBox();
        box.TextChanged += (_, _) => PositionTextBox();
        box.KeyDown += (_, e) =>
        {
            if (!box.Composing && (e.KeyCode == Keys.Escape || (e.KeyCode == Keys.Enter && !e.Shift)))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                EndText(e.KeyCode != Keys.Escape);
                Focus();
            }
        };
        box.Leave += (_, _) =>
        {
            if (editor == box) { EndText(true); }
        };
        box.Focus();
    }
    private void PositionTextBox()
    {
        if (editor == null)
        {
            return;
        }
        var b = ImageBounds;
        int x = (int)(b.Left + textAnchor.X * ScaleFactor), y = (int)(b.Top + textAnchor.Y * ScaleFactor);
        float size = Math.Max(1, TextSize * ScaleFactor);
        if (editorFont == null || Math.Abs(editorFont.Size - size) > .01f)
        {
            var old = editorFont;
            editorFont = new Font("Microsoft YaHei UI", size, FontStyle.Regular, GraphicsUnit.Pixel);
            editor.Font = editorFont;
            old?.Dispose();
        }
        var desired = editor.ContentSize();
        editor.Bounds = new Rectangle(x, y, Math.Clamp(desired.Width, 1, Math.Max(1, (int)b.Right - x)),
            Math.Clamp(desired.Height, 1, Math.Max(1, (int)b.Bottom - y)));
    }
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        PositionTextBox();
    }
    private void EndText(bool accept)
    {
        var box = editor;
        if (box == null)
        {
            return;
        }
        editor = null;
        string caption = box.Text;
        Controls.Remove(box);
        box.Dispose();
        editorFont?.Dispose();
        editorFont = null;
        if (accept && !string.IsNullOrWhiteSpace(caption))
        {
            Commit(new Stroke(ScreenshotTool.Text, textAnchor, InkColor, StrokeWidth, TextSize) { Caption = caption });
        }
    }

    private void Commit(Mark mark)
    {
        ResetErasePointer();
        if (mark is ImageCut or StrokeChange || mark is RemoveRedaction && HasCuts)
        {
            ApplyDocumentChange(mark);
            return;
        }
        using (var g = Graphics.FromImage(rendered))
        {
            if (mark is RemoveRedaction removal)
            {
                // 不能直接用原图覆盖，否则会露出其他打码下的内容。仅在受影响的区域按原层次重放所有标注。
                removal.Apply();
                g.SetClip(removal.Target.Bounds);
                ResetSurface(g);
                Replay(g, VisibleWatermark());
            }
            else if (mark is ClearMark)
            {
                ResetSurface(g);
            }
            else
            {
                mark.Draw(g);
            }
        }
        history.Add(mark);
        redo.Clear();
        ContentVersion++;
        Invalidate();
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }
    private void ResetSurface(Graphics g)
    {
        g.CompositingMode = CompositingMode.SourceCopy;
        g.DrawImageUnscaled(original, Point.Empty);
        g.CompositingMode = CompositingMode.SourceOver;
    }
    private void Rebuild()
    {
        if (HasCuts || rendered.Size != original.Size)
        {
            var replacement = RenderLayers(VisibleWatermark());
            rendered.Dispose();
            rendered = replacement;
            Invalidate();
            return;
        }
        using var g = Graphics.FromImage(rendered);
        ResetSurface(g);
        Replay(g, VisibleWatermark());
        Invalidate();
    }
    private void Replay(Graphics g, Watermark? visible)
    {
        int from = history.FindLastIndex(m => m is ClearMark) + 1;
        for (int i = from; i < history.Count; i++)
        {
            var mark = history[i];
            if (mark is not Watermark || ReferenceEquals(mark, visible))
            {
                mark.Draw(g);
            }
        }
    }
    private Watermark? VisibleWatermark()
    {
        for (int i = history.Count - 1; i >= 0; i--)
        {
            if (history[i] is ClearMark)
            {
                break;
            }
            if (history[i] is Watermark mark)
            {
                return mark.Text.Length == 0 ? null : mark;
            }
        }
        return null;
    }
    private Bitmap PreviewBase()
    {
        if (withoutWatermark != null)
        {
            return withoutWatermark;
        }
        if (VisibleWatermark() == null)
        {
            return rendered;
        }
        var surface = RenderLayers(null);
        withoutWatermark = surface;
        return surface;
    }
    public void Clear()
    {
        EndText(true);
        CommitWatermark();
        DiscardGesture();
        if (history.Count > 0 && history[^1] is not ClearMark)
        {
            Commit(new ClearMark());
        }
    }
    public void Undo()
    {
        ResetErasePointer();
        EndText(true);
        DiscardGesture();
        if (IsDocument && draft != null) { CommitWatermark(); }
        if (draft != null)
        {
            ResetDraft();
            ContentVersion++;
            Invalidate();
            HistoryChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (!CanUndo)
        {
            return;
        }
        ClearDocumentSelection();
        var removed = history[^1];
        history.RemoveAt(history.Count - 1);
        if (IsDocument) { redo.Push(removed); }
        if (removed is StrokeChange change) { history[change.Index] = change.Before; }
        if (removed is RemoveRedaction removal) { removal.Restore(); }
        // 撤销改样式或清空时，属性条与下次成功输出的设置都要跟随恢复的水印。
        if (removed is Watermark or ClearMark && VisibleWatermark() is { } restored)
        {
            Settings = Settings with { Watermark = restored.Style };
        }
        ContentVersion++;
        if (removed is FrameChange) { RestoreFrame(); }
        else { Rebuild(); }
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }
    public void PreviewWatermark(string text, Color color, WatermarkStyle? style = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = string.IsNullOrWhiteSpace(text) ? "" : text.ReplaceLineEndings(" ");
        style ??= WatermarkOptions;
        if (text == WatermarkText && style == WatermarkOptions && (text.Length == 0 || color.ToArgb() == WatermarkColor.ToArgb()))
        {
            return;
        }
        // 可以先调样式再输入。空水印不改变图片，也不占用撤销记录。
        if (text.Length == 0 && draft == null && VisibleWatermark() == null)
        {
            Settings = Settings with { Watermark = style };
            return;
        }
        EndText(true);
        EndGesture();
        bool couldUndo = CanUndo;
        var previous = VisibleWatermark();
        if (text == (previous?.Text ?? "") && (text.Length == 0 ||
            (color.ToArgb() == previous!.Color.ToArgb() && style == previous.Style)))
        {
            ResetDraft();
        }
        else
        {
            draft = new Watermark(text, color, style, HasCuts ? rendered.Size : previous?.Frame ?? rendered.Size, watermarkStamp)
            {
                Offset = HasCuts ? Point.Empty : previous?.Offset ?? Point.Empty
            };
        }
        ContentVersion++;
        // 文本事件只更新草稿；连续键入由 WinForms 合并刷新，不在输入回调里遍历画布像素。
        Invalidate();
        if (couldUndo != CanUndo)
        {
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    private void ResetDraft()
    {
        draft = null;
        withoutWatermark?.Dispose();
        withoutWatermark = null;
    }
    public void CommitWatermark()
    {
        if (draft == null)
        {
            return;
        }
        var mark = draft;
        // 连续输入或拖动只提交最后一次预览，撤销时一起恢复文字、颜色和排版。
        var surface = PreviewBase();
        if (!ReferenceEquals(surface, rendered))
        {
            rendered.Dispose();
            rendered = surface;
            withoutWatermark = null;
        }
        ResetDraft();
        Settings = Settings with { Watermark = mark.Style };
        Commit(mark);
    }
    internal void Redact(IReadOnlyList<Rectangle> regions, long expectedVersion, bool mosaic = false)
    {
        EndText(true);
        EndGesture();
        CommitWatermark();
        // 识别期间若选区或标注发生变化，原坐标不再可靠，不能把遮盖误写到其他内容上。
        if (ContentVersion != expectedVersion)
        {
            throw new InvalidOperationException("截图内容已变化，请重新识别后遮盖。");
        }
        var bounds = new Rectangle(Point.Empty, rendered.Size);
        var clipped = regions.Select(r => Rectangle.Intersect(r, bounds)).Where(r => r.Width > 0 && r.Height > 0).ToList();
        if (clipped.Count > 0)
        {
            // 手动预览保留黑色整段遮盖；一键打码与手动马赛克共用不透明格纹，整批只入栈一次。
            Brush cover = mosaic ? (mosaicTexture ??= CreateMosaicTexture()) : Brushes.Black;
            Commit(new RedactionMark(clipped, cover, mosaic));
        }
    }
    public Bitmap RenderImage()
    {
        EndText(true);
        EndGesture();
        CommitWatermark();
        return (Bitmap)rendered.Clone();
    }
    public void Reframe(Bitmap source, Point annotationOffset, bool moving = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        ResetErasePointer();
        EndText(true);
        DiscardGesture();
        CommitWatermark();
        var updated = CopyPixels(source);
        Bitmap surface;
        try
        {
            surface = (Bitmap)updated.Clone();
        }
        catch { updated.Dispose(); throw; }
        original.Dispose();
        rendered.Dispose();
        original = updated;
        rendered = surface;
        ContentVersion++;
        // 整体移动选区时，普通标注仍随框移动；手动和自动隐私遮盖必须跟住原来的屏幕内容。
        foreach (var mark in history)
        {
            if (moving && mark is not (MosaicStroke or RedactionMark)) { continue; }
            mark.Offset = new Point(mark.Offset.X + annotationOffset.X, mark.Offset.Y + annotationOffset.Y);
        }
        // 新画布已经是原图副本，无需再用原图覆盖一次。空选区和清空后的历史都不必分配写入缓冲。
        if (history.Count > 0 && history[^1] is not ClearMark)
        {
            using var g = Graphics.FromImage(rendered);
            Replay(g, VisibleWatermark());
        }
        Invalidate();
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            EndText(false);
            ResetDraft();
            watermarkStamp.Dispose();
            mosaicTexture?.Dispose();
            eraseSample?.Dispose();
            original.Dispose();
            rendered.Dispose();
        }
        base.Dispose(disposing);
    }
}
