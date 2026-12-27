using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace NTLauncher;

internal sealed class PixelLoupe : Control
{
    private const int Cells = 11;
    private const TextFormatFlags TextFlags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
        TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
    private readonly Bitmap desktop;
    private readonly Point origin;
    private readonly string copyHint;
    private Point pixel;
    private Rectangle monitor;
    private Size selection;
    private Color color;
    private string? feedback;
    private int layoutDpi, padding, cell, row;
    private Size panelSize;

    public PixelLoupe(Bitmap snapshot, Point desktopOrigin, Shortcut copyKey)
    {
        desktop = snapshot;
        origin = desktopOrigin;
        copyHint = copyKey.Empty ? "" : $"{copyKey} 复制色值";
        AccessibleName = "选区像素放大镜";
        TabStop = false;
        Visible = false;
        BackColor = CaptureStyle.Hud;
        SetStyle(ControlStyles.Selectable, false);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque |
            ControlStyles.OptimizedDoubleBuffer, true);
    }

    private string Hex => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    private string Rgb => $"rgb({color.R}, {color.G}, {color.B})";

    public void ShowSample(Point screenPoint, Rectangle screenBounds, Size selectedSize, Rectangle avoid)
    {
        Point next = new(screenPoint.X - origin.X, screenPoint.Y - origin.Y);
        // 显示、放大和复制都以这次框选的原图为准，避免采到遮罩或选区边框。
        var sampled = desktop.GetPixel(next.X, next.Y);
        if (next != pixel || sampled != color)
        {
            feedback = null;
        }
        pixel = next;
        selection = selectedSize;
        monitor = screenBounds;
        monitor.Offset(-origin.X, -origin.Y);
        color = sampled;
        if (layoutDpi != DeviceDpi)
        {
            layoutDpi = DeviceDpi;
            padding = LogicalToDeviceUnits(8);
            cell = LogicalToDeviceUnits(7);
            using var graphics = CreateGraphics();
            Size Measure(string value) => TextRenderer.MeasureText(graphics, value, Font, Size.Empty, TextFlags);
            var text = Measure("rgb(255, 255, 255)");
            row = Math.Max(LogicalToDeviceUnits(18), text.Height + LogicalToDeviceUnits(1));
            int width = Math.Max(text.Width, Measure("X -99999   Y -99999").Width);
            width = Math.Max(width, Measure(copyHint).Width);
            panelSize = new Size(Cells * cell + width + 3 * padding,
                Math.Max(Cells * cell, row * (copyHint.Length == 0 ? 4 : 5)) + 2 * padding);
        }
        Bounds = Place(pixel, monitor, panelSize, LogicalToDeviceUnits(16), avoid);
        if (!Visible)
        {
            Show();
        }
        BringToFront();
        Invalidate();
    }

    private static Rectangle Place(Point pointer, Rectangle display, Size size, int gap, Rectangle avoid)
    {
        size = new Size(Math.Min(size.Width, display.Width), Math.Min(size.Height, display.Height));
        int x = pointer.X + gap, y = pointer.Y - size.Height / 2;
        if (x + size.Width > display.Right)
        {
            x = pointer.X - gap - size.Width;
            if (x < display.Left)
            {
                x = pointer.X - size.Width / 2;
                y = pointer.Y + gap + size.Height <= display.Bottom ? pointer.Y + gap : pointer.Y - gap - size.Height;
            }
        }
        var result = new Rectangle(Math.Clamp(x, display.Left, display.Right - size.Width),
            Math.Clamp(y, display.Top, display.Bottom - size.Height), size.Width, size.Height);
        // 调整标注时保留实时取色，优先移到属性条两侧，窄屏再尝试上下方。
        if (result.IntersectsWith(avoid))
        {
            int right = Math.Max(avoid.Right, pointer.X) + gap, left = Math.Min(avoid.Left, pointer.X) - gap - size.Width;
            int below = Math.Max(avoid.Bottom, pointer.Y) + gap, above = Math.Min(avoid.Top, pointer.Y) - gap - size.Height;
            if (right + size.Width <= display.Right)
            {
                result.X = right;
            }
            else if (left >= display.Left)
            {
                result.X = left;
            }
            else if (below + size.Height <= display.Bottom)
            {
                result.Y = below;
            }
            else if (above >= display.Top)
            {
                result.Y = above;
            }
        }
        return result;
    }

    public void CopyColor()
    {
        try
        {
            Clipboard.SetDataObject(Hex + Environment.NewLine + Rgb, true, 6, 80);
            feedback = "色值已复制";
        }
        catch (ExternalException)
        {
            // 保留选区和当前采样点，剪贴板恢复后可以原位重试。
            feedback = "复制失败，请重试";
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        int side = Cells * cell, top = (Height - side) / 2;
        var source = new Rectangle(pixel.X - Cells / 2, pixel.Y - Cells / 2, Cells, Cells);
        var available = Rectangle.Intersect(source, monitor);
        var dest = new Rectangle(padding + (available.X - source.X) * cell, top + (available.Y - source.Y) * cell,
            available.Width * cell, available.Height * cell);
        // 屏幕边缘只画实际存在的格子，鼠标采样点始终位于中央，邻近像素不参与插值。
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(desktop, dest, available, GraphicsUnit.Pixel);
        using var grid = new Pen(Color.FromArgb(58, Color.White));
        for (int i = 0; i <= Cells; i++)
        {
            g.DrawLine(grid, padding + i * cell, top, padding + i * cell, top + side);
            g.DrawLine(grid, padding, top + i * cell, padding + side, top + i * cell);
        }
        int x = padding + Cells / 2 * cell, y = top + Cells / 2 * cell;
        g.DrawRectangle(Pens.Black, x - 1, y - 1, cell + 1, cell + 1);
        g.DrawRectangle(Pens.White, x, y, cell - 1, cell - 1);
        int left = padding * 2 + side;
        int first = (Height - row * (copyHint.Length == 0 ? 4 : 5)) / 2;
        var muted = Color.Silver;
        void Line(int index, string text, Color ink, int indent = 0) =>
            TextRenderer.DrawText(g, text, Font, new Rectangle(left + indent, first + index * row,
                Math.Max(1, Width - left - padding - indent), row), ink, TextFlags);
        Line(0, $"{selection.Width} × {selection.Height} px", Color.White);
        Line(1, $"X {pixel.X + origin.X}   Y {pixel.Y + origin.Y}", muted);
        int chip = LogicalToDeviceUnits(10);
        var swatch = new Rectangle(left, first + 2 * row + (row - chip) / 2, chip, chip);
        using var brush = new SolidBrush(color);
        g.FillRectangle(brush, swatch);
        g.DrawRectangle(Pens.Silver, swatch);
        Line(2, Hex, Color.White, chip + padding / 2);
        Line(3, Rgb, Color.White);
        Line(4, feedback ?? copyHint, muted);
        g.DrawRectangle(Pens.DimGray, 0, 0, Width - 1, Height - 1);
    }

    protected override void WndProc(ref Message m)
    {
        const int wmNcHitTest = 0x84, htTransparent = -1;
        if (m.Msg == wmNcHitTest)
        {
            // 浮层只显示信息，鼠标操作继续交给下方的选区和工具条。
            m.Result = (IntPtr)htTransparent;
            return;
        }
        base.WndProc(ref m);
    }
}
