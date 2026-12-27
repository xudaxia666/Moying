using System.Drawing.Drawing2D;

namespace NTLauncher;

internal sealed class AnnotationSwatch : Button
{
    internal static readonly (string Name, Color? Ink)[] Colors =
    [
        ("红色", Color.FromArgb(249, 59, 58)), ("橙色", Color.Orange), ("黄色", Color.Gold),
        ("绿色", Color.LimeGreen), ("蓝色", Color.DodgerBlue), ("紫色", Color.MediumOrchid),
        ("白色", Color.White), ("黑色", Color.Black), ("调色盘", null)
    ];

    private readonly Color? preset;
    private Color current;
    internal bool Selected { get; private set; }

    public AnnotationSwatch(string title, Color? ink)
    {
        preset = ink;
        AccessibleName = title;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        Margin = Padding.Empty;
    }

    public void ShowInk(Color ink)
    {
        current = ink;
        Selected = preset.HasValue ? preset.Value.ToArgb() == ink.ToArgb()
            : !Colors.Any(c => c.Ink?.ToArgb() == ink.ToArgb());
        var color = preset ?? ink;
        AccessibleDescription = (Selected ? "当前颜色 " : "") + $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float d = DeviceDpi / 96f;
        g.TranslateTransform(Width / 2f, Height / 2f);
        g.ScaleTransform(d, d);
        bool hot = ClientRectangle.Contains(PointToClient(MousePosition)) || (Focused && ShowFocusCues);
        if (preset is Color ink)
        {
            using var dot = CaptureStyle.Rounded(new RectangleF(-9, -9, 18, 18), 4);
            using var fill = new SolidBrush(ink);
            g.FillPath(fill, dot);
            if (Selected)
            {
                var contrast = ink.R * 299 + ink.G * 587 + ink.B * 114 > 145000 ? Color.Black : Color.White;
                using var check = new Pen(contrast, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLines(check, new PointF[] { new(-4, 0), new(-1, 3), new(4, -3) });
            }
        }
        else
        {
            // 色轮中心显示当前颜色；自定义色没有对应的常用色时，选中环移到色轮。
            using var circle = new GraphicsPath();
            circle.AddEllipse(-10, -10, 20, 20);
            circle.Flatten(null, .08f);
            Color[] spectrum = [Color.Red, Color.Gold, Color.Lime, Color.Cyan, Color.DodgerBlue, Color.Magenta, Color.Red];
            Color Hue(int i)
            {
                float step = i * 6f / circle.PointCount;
                int n = (int)step;
                var a = spectrum[n];
                var b = spectrum[n + 1];
                int Blend(byte start, byte end) => (int)Math.Round(start + (end - start) * (step - n));
                return Color.FromArgb(Blend(a.R, b.R), Blend(a.G, b.G), Blend(a.B, b.B));
            }
            using var wheel = new PathGradientBrush(circle)
            {
                CenterColor = Color.White,
                SurroundColors = Enumerable.Range(0, circle.PointCount).Select(Hue).ToArray()
            };
            g.FillPath(wheel, circle);
            using var edge = new Pen(BackColor, .9f);
            g.DrawPath(edge, circle);
            using var center = new SolidBrush(current);
            g.FillEllipse(center, -5, -5, 10, 10);
            g.DrawEllipse(Pens.White, -5, -5, 10, 10);
        }
        if (hot || Selected)
        {
            using var ring = new Pen(hot ? Color.White : Color.FromArgb(155, 211, 255), 1.3f);
            using var outline = CaptureStyle.Rounded(new RectangleF(-11.5f, -11.5f, 23, 23), preset.HasValue ? 6 : 11.5f);
            g.DrawPath(ring, outline);
        }
    }
}
