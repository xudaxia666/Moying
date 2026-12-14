using System.Drawing.Drawing2D;

namespace NTLauncher;

internal sealed class ToolbarPopup : ContextMenuStrip
{
    private readonly Control anchor;
    private readonly int rowHeight;
    private int rowWidth;

    public ToolbarPopup(Control anchor, int minimumWidth = 90)
    {
        this.anchor = anchor;
        Font = anchor.Font;
        ShowCheckMargin = false;
        ShowImageMargin = false;
        Padding = new Padding(anchor.LogicalToDeviceUnits(3));
        Renderer = new AnnotationMenuRenderer();
        rowHeight = anchor.LogicalToDeviceUnits(31);
        rowWidth = anchor.LogicalToDeviceUnits(minimumWidth);
    }

    public void AddChoice(string text, Action action, bool selected = false, CaptureIcon? icon = null, Color? ink = null)
    {
        using var graphics = anchor.CreateGraphics();
        int textWidth = TextRenderer.MeasureText(graphics, text, Font, Size.Empty,
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width;
        rowWidth = Math.Max(rowWidth, anchor.LogicalToDeviceUnits(47 + 10) + textWidth);
        var item = new AnnotationMenuItem(text, icon, ink, rowWidth, rowHeight, anchor.DeviceDpi) { Checked = selected };
        item.Click += (_, _) => action();
        Items.Add(item);
    }

    public void AddDivider()
    {
        Items.Add(new ToolStripSeparator { AutoSize = false, Height = anchor.LogicalToDeviceUnits(7), Margin = Padding.Empty });
    }

    public void Open(bool preferBelow = false)
    {
        var button = anchor.RectangleToScreen(anchor.ClientRectangle);
        var bounds = Screen.FromRectangle(button).WorkingArea;
        rowWidth = Math.Min(rowWidth, Math.Max(1, bounds.Width - Padding.Horizontal));
        int contentHeight = 0;
        foreach (ToolStripItem item in Items)
        {
            if (item is AnnotationMenuItem row)
            {
                row.FitWidth(rowWidth);
            }
            else
            {
                item.Width = rowWidth;
            }
            contentHeight += item.Height;
        }
        AutoSize = false;
        Size = new Size(rowWidth + Padding.Horizontal, Math.Min(bounds.Height, contentHeight + Padding.Vertical));
        using var shape = CaptureStyle.Rounded(new RectangleF(0, 0, Width, Height), anchor.LogicalToDeviceUnits(7));
        Region = new Region(shape);
        int gap = anchor.LogicalToDeviceUnits(5);
        int aboveSpace = button.Top - gap - bounds.Top, belowSpace = bounds.Bottom - button.Bottom - gap;
        bool below = aboveSpace < Height && belowSpace < Height ? belowSpace > aboveSpace :
            preferBelow ? belowSpace >= Height || aboveSpace < Height : aboveSpace < Height;
        // 统一以触发按钮右沿为锚，首选方向放不下时翻转，最后夹到当前显示器内。
        int x = Math.Clamp(button.Right - Width, bounds.Left, Math.Max(bounds.Left, bounds.Right - Width));
        int y = Math.Clamp(below ? button.Bottom + gap : button.Top - gap - Height,
            bounds.Top, Math.Max(bounds.Top, bounds.Bottom - Height));
        Show(new Point(x, y));
    }

    protected override void OnClosed(ToolStripDropDownClosedEventArgs e)
    {
        base.OnClosed(e);
        if (!anchor.IsDisposed && anchor.IsHandleCreated)
        {
            try
            {
                anchor.BeginInvoke(new Action(Dispose));
                return;
            }
            catch (InvalidOperationException) { }
        }
        Dispose();
    }
}

internal sealed class AnnotationMenuRenderer : ToolStripRenderer
{
    internal static readonly Color Surface = Color.FromArgb(48, 48, 48);
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) => e.Graphics.Clear(Surface);
    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int pad = e.ToolStrip?.LogicalToDeviceUnits(6) ?? 6;
        using var line = new Pen(Color.FromArgb(72, 72, 72));
        e.Graphics.DrawLine(line, pad, e.Item.Height / 2, e.Item.Width - pad, e.Item.Height / 2);
    }
    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var edge = new Pen(Color.FromArgb(70, 70, 70));
        float r = Math.Min(e.ToolStrip.Height / 2f, e.ToolStrip.LogicalToDeviceUnits(7));
        if (r <= 0)
        {
            return;
        }
        using var path = CaptureStyle.Rounded(new RectangleF(.5f, .5f, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1), r);
        g.DrawPath(edge, path);
    }
}

internal sealed class AnnotationMenuItem : ToolStripMenuItem
{
    private readonly CaptureIcon? icon;
    private readonly Color? ink;
    private readonly int layoutDpi;
    public Size RowSize
    {
        get; private set;
    }
    public AnnotationMenuItem(string name, CaptureIcon? icon, Color? ink, int width, int height, int dpi) : base(name)
    {
        this.icon = icon;
        this.ink = ink;
        layoutDpi = dpi;
        AccessibleName = name;
        AutoSize = false;
        RowSize = new Size(width, height);
        Size = RowSize;
        Margin = Padding.Empty;
        Padding = Padding.Empty;
    }
    public void FitWidth(int width)
    {
        RowSize = new Size(width, RowSize.Height);
        Size = RowSize;
    }
    public override Size GetPreferredSize(Size constrainingSize) => RowSize;
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var bg = Selected ? Color.FromArgb(69, 69, 69) : AnnotationMenuRenderer.Surface;
        using (var surface = new SolidBrush(bg))
        {
            g.FillRectangle(surface, 0, 0, Width, Height);
        }
        float d = layoutDpi / 96f;
        float cy = Height / 2f;
        using var p = new Pen(Color.Gainsboro, 1.15f * d) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        if (Checked)
        {
            g.DrawLines(p, new PointF[] { new(8 * d, cy), new(12 * d, cy + 4 * d), new(19 * d, cy - 4 * d) });
        }
        if (icon is { } glyph)
        {
            var gs = g.Save();
            g.TranslateTransform(27 * d, cy - 7 * d);
            g.ScaleTransform(.70f * d, .70f * d);
            CaptureIconButton.DrawGlyph(g, glyph, Color.Gainsboro, bg);
            g.Restore(gs);
        }
        else if (ink is { } c)
        {
            using var fill = new SolidBrush(c);
            using var path = CaptureStyle.Rounded(new RectangleF(27 * d, cy - 6 * d, 12 * d, 12 * d), 2 * d);
            g.FillPath(fill, path);
            g.DrawPath(p, path);
        }
        var rect = new Rectangle((int)(47 * d), 0, Width - (int)(47 * d), Height);
        TextRenderer.DrawText(g, Text, Font, rect, Color.White, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }
}
