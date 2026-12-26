using System.Drawing.Drawing2D;

namespace NTLauncher;

// 启动器和文件搜索共用暖白与朱红。截图、录屏工具条继续使用 CaptureStyle 的原有配色。
internal static class LauncherStyle
{
    public static readonly Color Paper = Color.FromArgb(252, 251, 249), Ink = Color.FromArgb(28, 27, 27),
        Muted = Color.FromArgb(99, 95, 93), Divider = Color.FromArgb(222, 218, 214),
        Edge = Color.FromArgb(193, 186, 178), Red = Color.FromArgb(199, 48, 39),
        Hover = Color.FromArgb(244, 241, 237), Dark = Color.FromArgb(36, 35, 35);

    // 使用 Windows 自带的 Fluent 图标库；较早版本的 Windows 使用同编码的 MDL2。
    private static readonly FontFamily Symbols = new(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
        ? "Segoe Fluent Icons" : "Segoe MDL2 Assets");

    internal enum Glyph
    {
        Down = 0xE70D, Up = 0xE70E, Close = 0xE711, Settings = 0xE713, Video = 0xE714,
        Forward = 0xE72A, Back = 0xE72B, Minimize = 0xE738, Keyboard = 0xE765, Next = 0xE76C,
        Power = 0xE7E8, Folder = 0xE8B7, Info = 0xE946, Picture = 0xE91B,
        Search = 0xE721, Pin = 0xE718, Delete = 0xE74D, Storage = 0xEDA2, Refresh = 0xE72C,
        Audio = 0xE8D6, Archive = 0xE7B8
    }

    public static void Icon(Graphics g, Glyph icon, float cx, float cy, float size, Color color)
    {
        using var path = new GraphicsPath();
        path.AddString(((char)icon).ToString(), Symbols, 0, 64, Point.Empty, StringFormat.GenericTypographic);
        var bounds = path.GetBounds();
        float scale = size / Math.Max(bounds.Width, bounds.Height);
        using var matrix = new Matrix();
        matrix.Translate(cx, cy);
        if (icon == Glyph.Forward)
        {
            matrix.Rotate(-45);
        }
        matrix.Scale(scale, scale);
        matrix.Translate(-bounds.X - bounds.Width / 2, -bounds.Y - bounds.Height / 2);
        path.Transform(matrix);
        using var fill = new SolidBrush(color);
        g.FillPath(fill, path);
    }

    public const TextFormatFlags Line = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding |
        TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
    // 自绘标题和键帽跟随窗口继承的正文字号，图标和控件尺寸仍按原有 DPI 计算。
    public static Font Typeface(this Control owner, int offset, bool bold = false, string family = "Microsoft YaHei UI") =>
        new(family, owner.Font.SizeInPoints + offset * UiFonts.PointsPerPixel, bold ? FontStyle.Bold : FontStyle.Regular);

    public static void Box(Graphics g, RectangleF rect, float radius, Color fill, Color edge, float stroke)
    {
        if (rect.Width <= 1 || rect.Height <= 1)
        {
            return;
        }
        using var path = CaptureStyle.Rounded(rect, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2));
        using var brush = new SolidBrush(fill);
        g.FillPath(brush, path);
        if (edge != Color.Empty)
        {
            using var pen = new Pen(edge, stroke);
            g.DrawPath(pen, path);
        }
    }

    // 键帽只改变显示，不把省略号、未注册提示或占位文字带回配置。
    public static void DrawKeys(this Control owner, Graphics g, string value, Rectangle area, float d, bool right, bool focused, bool enabled)
    {
        if (area.Width <= 0)
        {
            return;
        }
        string[] parts = value.Split('+');
        using var font = owner.Typeface(0, family: "Segoe UI");
        int gap = (int)(9 * d), height = Math.Min(area.Height, Math.Max((int)(24 * d), font.Height + (int)(3 * d)));
        int[] widths = parts.Select((p, i) => Math.Max((int)((i == 0 ? 48 : i == 1 ? 44 : 32) * d),
            TextRenderer.MeasureText(g, p, font, Size.Empty, Line).Width + (int)(18 * d))).ToArray();
        int total = widths.Sum() + gap * (parts.Length - 1);
        var ink = enabled ? Ink : Muted;
        // 带多个修饰键或长键名时优先显示完整组合，超出可用宽度时可悬停查看原值。
        if (value.Length == 0 || total > area.Width || !Shortcut.TryParse(value, out _, forSelection: true) && !Shortcut.TryParse(value, out _))
        {
            using var plain = owner.Typeface(-1);
            TextRenderer.DrawText(g, value.Length == 0 ? "按下快捷键" : value, plain, area, focused ? Red : Muted,
                Line | TextFormatFlags.EndEllipsis | (right ? TextFormatFlags.Right : 0));
            return;
        }
        int x = right ? area.Right - total : area.X;
        foreach (var (key, width) in parts.Zip(widths))
        {
            var rect = new Rectangle(x, area.Top + (area.Height - height) / 2, width - 1, height);
            Box(g, rect, 4 * d, Color.FromArgb(254, 253, 251), focused ? Red : Edge, Math.Max(1, d * .85f));
            TextRenderer.DrawText(g, key, font, rect, ink, Line | TextFormatFlags.HorizontalCenter);
            x += width + gap;
        }
    }
}

internal class LauncherButton : Button
{
    public bool Primary { get; init; }
    public bool DropDown { get; init; }

    public LauncherButton(string title)
    {
        Text = AccessibleName = title;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        DoubleBuffered = true;
        ResizeRedraw = true;
        Margin = Padding.Empty;
    }

    protected int Px(int logical) => LogicalToDeviceUnits(logical);
    protected bool Hot => Enabled && ClientRectangle.Contains(PointToClient(MousePosition));
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float d = DeviceDpi / 96f;
        PaintButton(g, d);
        if (Focused && ShowFocusCues)
        {
            using var focus = new Pen(LauncherStyle.Red, d);
            using var path = CaptureStyle.Rounded(new RectangleF(d, d, Width - 2 * d, Height - 2 * d), 4 * d);
            g.DrawPath(focus, path);
        }
    }

    protected virtual void PaintButton(Graphics g, float d)
    {
        g.Clear(LauncherStyle.Paper);
        var ink = Primary ? Color.White : LauncherStyle.Ink;
        var fill = Primary ? Hot ? Color.FromArgb(56, 54, 54) : LauncherStyle.Dark :
            Hot ? LauncherStyle.Hover : LauncherStyle.Paper;
        LauncherStyle.Box(g, new RectangleF(d, d, Width - 2 * d, Height - 2 * d), 5 * d,
            fill, Primary ? Color.Empty : LauncherStyle.Edge, d * .85f);
        var area = ClientRectangle;
        if (DropDown)
        {
            LauncherStyle.Icon(g, LauncherStyle.Glyph.Down, Width - Px(16), Height / 2f, Px(11), ink);
            area = new Rectangle(Px(11), 0, Width - Px(39), Height);
        }
        TextRenderer.DrawText(g, Text, Font, area, ink, LauncherStyle.Line | TextFormatFlags.EndEllipsis |
            (DropDown ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter));
    }
}

internal sealed class LauncherSwitch : CheckBox
{
    public LauncherSwitch(string title)
    {
        Text = AccessibleName = title;
        AutoSize = false;
        FlatStyle = FlatStyle.Flat;
        Cursor = Cursors.Hand;
        DoubleBuffered = true;
        ResizeRedraw = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(LauncherStyle.Paper);
        float d = DeviceDpi / 96f;
        bool hot = Enabled && ClientRectangle.Contains(PointToClient(MousePosition));
        var track = new RectangleF(Width - 46 * d, Height / 2f - 11 * d, 44 * d, 22 * d);
        var tone = !Enabled ? LauncherStyle.Divider : Checked ? hot ? Color.Firebrick : LauncherStyle.Red :
            hot ? LauncherStyle.Muted : Color.FromArgb(158, 155, 151);
        LauncherStyle.Box(g, track, 11 * d, tone, Color.Empty, 0);
        float knob = CheckState == CheckState.Indeterminate ? 13 : Checked ? 24 : 2;
        g.FillEllipse(Brushes.White, track.Left + knob * d, track.Top + 2 * d, 18 * d, 18 * d);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(0, 0, (int)(track.Left - 5 * d), Height),
            Enabled ? LauncherStyle.Ink : LauncherStyle.Muted, LauncherStyle.Line | TextFormatFlags.EndEllipsis);
        if (Focused && ShowFocusCues)
        {
            ControlPaint.DrawFocusRectangle(g, ClientRectangle);
        }
    }
}
