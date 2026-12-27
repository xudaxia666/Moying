using System.Drawing.Drawing2D;
using System.Windows.Forms.Layout;

namespace NTLauncher;

internal sealed class ToolbarPopup : ContextMenuStrip
{
    private readonly Control anchor;
    internal Control Trigger => anchor;
    private readonly bool annotation;
    private readonly int rowHeight;
    private int rowWidth, titleWidth, hintWidth;
    // 截图弹层自绘图标和勾选列，按控件实际大小排版，避免系统菜单再预留一列图标或挤成单列。
    protected override Padding DefaultPadding => annotation ? new Padding(0, anchor.LogicalToDeviceUnits(4), 0,
        anchor.LogicalToDeviceUnits(4)) : base.DefaultPadding;
    public override LayoutEngine LayoutEngine => annotation && LayoutSettings is FlowLayoutSettings flow
        ? flow.LayoutEngine : base.LayoutEngine;

    public ToolbarPopup(Control anchor, int minimumWidth = 90, bool annotation = false)
    {
        this.anchor = anchor;
        this.annotation = annotation;
        Font = anchor.Font;
        ShowCheckMargin = false;
        ShowImageMargin = false;
        Padding = annotation ? DefaultPadding : new Padding(anchor.LogicalToDeviceUnits(3));
        if (annotation && LayoutSettings is FlowLayoutSettings flow)
        {
            flow.FlowDirection = FlowDirection.LeftToRight;
            flow.WrapContents = true;
        }
        Renderer = new AnnotationMenuRenderer();
        rowHeight = anchor.LogicalToDeviceUnits(annotation ? 35 : 31);
        rowWidth = anchor.LogicalToDeviceUnits(minimumWidth);
    }

    public void AddChoice(string text, Action action, bool selected = false, CaptureIcon? icon = null,
        string? hint = null)
    {
        using var graphics = anchor.CreateGraphics();
        int Measure(string label) => TextRenderer.MeasureText(graphics, label, Font, Size.Empty,
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width;
        titleWidth = Math.Max(titleWidth, Measure(text));
        if (hint != null) { hintWidth = Math.Max(hintWidth, Measure(hint)); }
        // 截图菜单左侧图标占 38，右侧预留 36 给选中标记，工具名和操作提示之间相隔 13。
        int padding = annotation ? 38 + 36 + (hintWidth > 0 ? 13 : 0) : 57;
        rowWidth = Math.Max(rowWidth, anchor.LogicalToDeviceUnits(padding) + titleWidth + hintWidth);
        var item = new AnnotationMenuItem(text, icon, rowWidth, rowHeight, anchor.DeviceDpi)
        {
            Checked = selected, AccessibleDescription = hint, Kind = annotation ? MenuRowKind.Annotation : MenuRowKind.Standard
        };
        item.Click += (_, _) =>
        {
            // 先收起截图菜单再切换焦点，避免菜单退出时抢走水印输入框或打码规则窗口的焦点。
            if (annotation) { Close(ToolStripDropDownCloseReason.ItemClicked); }
            action();
        };
        Items.Add(item);
    }

    public void AddDivider()
    {
        Items.Add(new ToolStripSeparator { AutoSize = false, Height = anchor.LogicalToDeviceUnits(7), Margin = Padding.Empty });
    }

    public void Open(bool preferBelow = false, Rectangle? avoid = null)
    {
        var button = anchor.RectangleToScreen(anchor.ClientRectangle);
        var strip = avoid ?? button;
        var bounds = Screen.FromRectangle(button).WorkingArea;
        rowWidth = Math.Min(rowWidth, Math.Max(1, bounds.Width - Padding.Horizontal));
        int contentHeight = 0;
        foreach (ToolStripItem item in Items)
        {
            if (item is AnnotationMenuItem row)
            {
                row.FitWidth(rowWidth);
                row.TitleWidth = titleWidth;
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
        int gap = anchor.LogicalToDeviceUnits(annotation ? 6 : 5);
        int aboveSpace = strip.Top - gap - bounds.Top, belowSpace = bounds.Bottom - strip.Bottom - gap;
        bool below = aboveSpace < Height && belowSpace < Height ? belowSpace > aboveSpace :
            preferBelow ? belowSpace >= Height || aboveSpace < Height : aboveSpace < Height;
        // 截图菜单对准触发图标，并避开整条工具栏（长图编辑器可能有两行）。其它下拉仍与按钮右沿对齐。
        int left = annotation ? button.Left + (button.Width - Width) / 2 : button.Right - Width;
        int x = Math.Clamp(left, bounds.Left, Math.Max(bounds.Left, bounds.Right - Width));
        int y = Math.Clamp(below ? strip.Bottom + gap : strip.Top - gap - Height,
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

internal enum MenuRowKind { Standard = 0, Annotation = 1 }

internal sealed class AnnotationMenuItem : ToolStripMenuItem
{
    private readonly CaptureIcon? icon;
    private readonly int layoutDpi;
    internal MenuRowKind Kind { get; init; }
    internal int TitleWidth { get; set; }
    public Size RowSize
    {
        get; private set;
    }
    public AnnotationMenuItem(string name, CaptureIcon? icon, int width, int height, int dpi) : base(name)
    {
        this.icon = icon;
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
        if (Kind == MenuRowKind.Annotation)
        {
            DrawCaptureRow(g);
            return;
        }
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
        var rect = new Rectangle((int)(47 * d), 0, Width - (int)(47 * d), Height);
        TextRenderer.DrawText(g, Text, Font, rect, Color.White, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    private void DrawCaptureRow(Graphics g)
    {
        float d = layoutDpi / 96f, cy = Height / 2f;
        int P(int value) => (int)Math.Round(value * d);
        var surface = AnnotationMenuRenderer.Surface;
        var bg = Checked ? (Selected ? Color.FromArgb(53, 94, 135) : Color.FromArgb(45, 75, 105)) :
            Selected ? Color.FromArgb(69, 69, 69) : surface;
        var accent = Checked ? Color.FromArgb(155, 211, 255) : Color.Gainsboro;
        using var background = new SolidBrush(surface);
        g.FillRectangle(background, 0, 0, Width, Height);
        if (Selected || Checked)
        {
            using var shape = CaptureStyle.Rounded(new RectangleF(4 * d, d, Width - 8 * d, Height - 2 * d), 5 * d);
            using var brush = new SolidBrush(bg);
            g.FillPath(brush, shape);
        }
        if (Image is { } logo)
        {
            g.DrawImage(logo, P(12), (Height - P(18)) / 2, P(18), P(18));
        }
        else if (icon is { } glyph)
        {
            var state = g.Save();
            g.TranslateTransform(13 * d, cy - 8 * d);
            g.ScaleTransform(.8f * d, .8f * d);
            CaptureIconButton.DrawGlyph(g, glyph, accent, bg);
            g.Restore(state);
        }
        const TextFormatFlags line = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        int x = P(38);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, Width - x - P(26), Height), Color.White, line);
        if (!string.IsNullOrEmpty(AccessibleDescription))
        {
            x += TitleWidth + P(13);
            TextRenderer.DrawText(g, AccessibleDescription, Font, new Rectangle(x, 0, Width - x - P(26), Height),
                Checked ? Color.FromArgb(205, 230, 255) : Color.FromArgb(184, 188, 194), line);
        }
        if (Checked)
        {
            using var pen = new Pen(accent, 1.7f * d) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(pen, new PointF[] { new(Width - P(25), cy), new(Width - P(21), cy + P(4)), new(Width - P(14), cy - P(4)) });
        }
    }
}
