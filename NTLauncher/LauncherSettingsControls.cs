using System.Drawing.Drawing2D;
using static NTLauncher.LauncherStyle;

namespace NTLauncher;

internal sealed class SettingsSection(string title, LauncherStyle.Glyph glyph) : LauncherButton(title)
{
    public string Detail { get; set; } = "";
    public bool Expanded { get; set; }

    protected override void PaintButton(Graphics g, float d)
    {
        g.Clear(Hot ? Hover : Paper);
        if (glyph != Glyph.Keyboard)
        {
            using var pen = new Pen(Divider);
            g.DrawLine(pen, 0, 0, Width, 0);
        }
        float cy = Height / 2f;
        LauncherStyle.Icon(g, glyph, Px(25), cy, Px(24), Ink);
        LauncherStyle.Icon(g, Expanded ? Glyph.Up : Glyph.Down, Width - Px(22), cy, Px(14), Ink);
        using var font = Typeface(18 * d, true);
        TextRenderer.DrawText(g, Text, font, new Rectangle(Px(55), 0, Width - Px(90), Height), Ink, Line);
        if (Detail.Length > 0 && !Expanded)
        {
            using var secondary = Typeface(15 * d);
            TextRenderer.DrawText(g, Detail, secondary, new Rectangle(Px(161), 0, Width - Px(215), Height),
                Muted, Line | TextFormatFlags.Right | TextFormatFlags.EndEllipsis);
        }
    }
}

internal sealed class SettingsChoice<T> : LauncherButton where T : struct
{
    private readonly T[] options;
    private readonly Func<T, string> display;
    private T selected;

    public T Value
    {
        get => selected;
        set
        {
            selected = value;
            Text = AccessibleDescription = display(value);
        }
    }

    public SettingsChoice(string title, T[] items, Func<T, string> caption) : base(title)
    {
        DropDown = true;
        options = items;
        display = caption;
        AccessibleRole = AccessibleRole.ButtonDropDown;
        Value = items[0];
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        var menu = new ToolbarPopup(this, (int)(Width * 96f / DeviceDpi));
        foreach (var option in options)
        {
            menu.AddChoice(display(option), () => Value = option, option.Equals(Value));
        }
        menu.Open(preferBelow: true);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData is (Keys.Alt | Keys.Down) or Keys.F4)
        {
            PerformClick();
            return true;
        }
        if (keyData is Keys.Up or Keys.Down)
        {
            int step = keyData == Keys.Up ? -1 : 1;
            Value = options[Math.Clamp(Array.IndexOf(options, Value) + step, 0, options.Length - 1)];
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}

internal sealed class FolderField : Panel
{
    public TextBox Editor { get; } = new()
    {
        BorderStyle = BorderStyle.None, BackColor = Color.White, ForeColor = LauncherStyle.Ink,
        AccessibleName = "默认保存目录", Font = new Font("Microsoft YaHei UI", 10.5f)
    };

    public FolderField()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        Controls.Add(Editor);
        Editor.GotFocus += (_, _) => Invalidate();
        Editor.LostFocus += (_, _) => Invalidate();
        MouseDown += (_, _) => Editor.Focus();
        Cursor = Cursors.IBeam;
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        int pad = LogicalToDeviceUnits(9);
        Editor.SetBounds(pad, (Height - Editor.PreferredHeight) / 2, Math.Max(1, Width - 2 * pad), Editor.PreferredHeight);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float d = DeviceDpi / 96f;
        LauncherStyle.Box(g, new RectangleF(d, d, Width - 2 * d, Height - 2 * d), 5 * d, Color.White,
            Editor.Focused ? LauncherStyle.Red : Edge, d);
    }
}
