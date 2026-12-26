using System.Drawing.Drawing2D;
using static NTLauncher.LauncherStyle;

namespace NTLauncher;

internal sealed class FontSizePicker : Panel
{
    public const int LogicalHeight = 58;
    public event Action? ValueChanged;
    public UiFontSize Value
    {
        get => Controls.OfType<Option>().First(option => option.Checked).SizeValue;
        set => Controls.OfType<Option>().First(option => option.SizeValue == value).Checked = true;
    }

    public FontSizePicker()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        AccessibleName = "界面字号";
        AccessibleRole = AccessibleRole.Grouping;
        foreach (var option in new[] { new Option("小号", UiFontSize.Small), new Option("标准", UiFontSize.Standard),
                     new Option("大号", UiFontSize.Large), new Option("特大", UiFontSize.ExtraLarge) })
        {
            Controls.Add(option);
            option.CheckedChanged += (_, _) =>
            {
                if (option.Checked)
                {
                    AccessibleDescription = $"{option.Text}，{(int)option.SizeValue} px";
                    Invalidate();
                    ValueChanged?.Invoke();
                }
            };
        }
        Value = UiFontSize.Standard;
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        int P(int value) => LogicalToDeviceUnits(value);
        int right = Width - P(5), width = Math.Clamp(right - P(146), 1, P(236));
        for (int i = 0; i < Controls.Count; i++)
        {
            int start = width * i / Controls.Count, end = width * (i + 1) / Controls.Count;
            Controls[i].SetBounds(right - width + start, (Height - P(32)) / 2, end - start, P(32));
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int P(int value) => LogicalToDeviceUnits(value);
        var fonts = UiFonts.For(Value);
        using var symbol = this.Typeface(4, family: "Segoe UI");
        TextRenderer.DrawText(g, "Aa", symbol, new Rectangle(0, 0, P(50), Height), Ink, Line | TextFormatFlags.HorizontalCenter);
        int titleWidth = TextRenderer.MeasureText(g, AccessibleName, fonts.Heading, Size.Empty, Line).Width;
        TextRenderer.DrawText(g, AccessibleName, fonts.Heading, new Rectangle(P(55), 0, titleWidth, Height), Ink, Line);
        int x = P(65) + titleWidth;
        var group = Rectangle.Union(Controls[0].Bounds, Controls[^1].Bounds);
        group.Inflate(P(3), P(3));
        if (group.Left - x >= P(48))
        {
            TextRenderer.DrawText(g, $"{(int)Value} px", fonts.Secondary, new Rectangle(x, 0, group.Left - x, Height), Muted, Line);
        }
        Box(g, group, P(7), Hover, Color.Empty, 0);
    }

    // 保留系统单选按钮的互斥、键盘导航和读屏状态，仅自绘选中与焦点样式。
    private sealed class Option : RadioButton
    {
        public UiFontSize SizeValue { get; }
        public Option(string caption, UiFontSize size)
        {
            Text = caption;
            AccessibleName = $"{caption} {(int)size} px";
            SizeValue = size;
            FlatStyle = FlatStyle.Flat;
            Cursor = Cursors.Hand;
            DoubleBuffered = true;
            ResizeRedraw = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Hover);
            float d = DeviceDpi / 96f;
            bool focus = Focused && ShowFocusCues;
            if (Checked || focus)
            {
                Box(g, new RectangleF(d, d, Width - 2 * d, Height - 2 * d), 5 * d,
                    Checked ? Color.White : Hover, focus ? Red : Color.Empty, d);
            }
            bool hot = ClientRectangle.Contains(PointToClient(MousePosition));
            using var font = this.Typeface(-1, Checked);
            TextRenderer.DrawText(g, Text, font, ClientRectangle, Checked || hot ? Red : Ink, Line | TextFormatFlags.HorizontalCenter);
        }
    }
}

internal sealed class SettingsSection(string title, LauncherStyle.Glyph glyph) : LauncherButton(title)
{
    public bool Expanded { get; set; }

    protected override void PaintButton(Graphics g, float d)
    {
        g.Clear(Paper);
        if (Expanded || Hot)
        {
            Box(g, ClientRectangle, Px(9), Expanded ? Color.FromArgb(250, 235, 230) : Hover, Color.Empty, 0);
        }
        Color ink = Expanded ? Red : Ink;
        LauncherStyle.Icon(g, glyph, Px(23), Height / 2f, Px(18), ink);
        using var font = this.Typeface(0, Expanded);
        TextRenderer.DrawText(g, Text, font, new Rectangle(Px(43), 0, Width - Px(45), Height), ink, Line);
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
    public bool ShowSearchIcon { get; init; }
    public TextBox Editor { get; } = new()
    {
        BorderStyle = BorderStyle.None, BackColor = Color.White, ForeColor = LauncherStyle.Ink,
        AccessibleName = "默认保存目录"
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
        int left = ShowSearchIcon ? LogicalToDeviceUnits(34) : pad;
        Editor.SetBounds(left, (Height - Editor.PreferredHeight) / 2, Math.Max(1, Width - left - pad), Editor.PreferredHeight);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float d = DeviceDpi / 96f;
        LauncherStyle.Box(g, new RectangleF(d, d, Width - 2 * d, Height - 2 * d), 5 * d, Color.White,
            Editor.Focused ? LauncherStyle.Red : Edge, d);
        if (ShowSearchIcon)
        {
            LauncherStyle.Icon(g, Glyph.Search, 17 * d, Height / 2f, 14 * d, Editor.Focused ? Red : Muted);
        }
    }
}
