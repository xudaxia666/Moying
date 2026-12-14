using System.Drawing.Drawing2D;

namespace NTLauncher;

internal static class CaptureStyle
{
    public static readonly Color Ink = Color.FromArgb(25, 34, 45), Muted = Color.FromArgb(85, 97, 112),
        Edge = Color.FromArgb(211, 217, 224), Paper = Color.FromArgb(247, 249, 251),
        Blue = Color.FromArgb(16, 96, 164), Red = Color.FromArgb(191, 50, 60), Hud = Color.FromArgb(33, 37, 43),
        HudButton = Color.FromArgb(54, 60, 69), Teal = Color.FromArgb(22, 102, 96);
    public static Button Button(string caption, Action click, bool primary = false)
    {
        var b = new Button
        {
            Text = caption,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(8, 3, 8, 3),
            FlatStyle = FlatStyle.Flat,
            ForeColor = primary ? Color.White : Ink,
            BackColor = primary ? Blue : Color.White,
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false
        };
        b.FlatAppearance.BorderColor = primary ? Blue : Edge;
        b.Click += (_, _) => click();
        return b;
    }
    public static Label Label(string caption, bool heading = false) => new()
    {
        Text = caption,
        AutoSize = true,
        ForeColor = heading ? Ink : Muted,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(0, 5, 8, 5),
        Font = new Font("Microsoft YaHei UI", heading ? 10f : 9f, heading ? FontStyle.Bold : FontStyle.Regular)
    };
    public static FlowLayoutPanel Row(params Control[] controls)
    {
        var p = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, Padding = Padding.Empty };
        p.Controls.AddRange(controls);
        return p;
    }
    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
