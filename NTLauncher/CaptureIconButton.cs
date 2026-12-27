using System.Drawing.Drawing2D;

namespace NTLauncher;

internal enum CaptureIcon
{
    Menu, Shapes, Arrow, Pen, Number, Chevron, Mosaic, Pin, Long, Translate, TextScan, Undo, Share, Save, Cancel, Done,
    Text, Highlight, Watermark, Rectangle, Ellipse, Fill, AutoMosaic, Rules, Eraser
}

internal sealed class CaptureSwitch : CheckBox
{
    private readonly bool after;
    public CaptureSwitch(bool indicatorAfter)
    {
        after = indicatorAfter;
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Cursor = Cursors.Hand;
    }
    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        return new Size(text.Width + LogicalToDeviceUnits(25), Math.Max(text.Height + 4, LogicalToDeviceUnits(22)));
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Color.Black);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int d = LogicalToDeviceUnits(13), x = after ? Width - d - 2 : 2, y = (Height - d) / 2;
        using var pen = new Pen(Checked ? Color.DodgerBlue : Color.DimGray, Math.Max(1, DeviceDpi / 96f));
        g.DrawEllipse(pen, x, y, d, d);
        if (Checked)
        {
            g.FillEllipse(Brushes.DodgerBlue, x + 3, y + 3, d - 6, d - 6);
        }
        var area = after ? new Rectangle(0, 0, Width - d - 4, Height) : new Rectangle(d + LogicalToDeviceUnits(6), 0, Width - d - 6, Height);
        TextRenderer.DrawText(g, Text, Font, area, Enabled ? Color.White : Color.Gray, TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        if (Focused && ShowFocusCues)
        {
            ControlPaint.DrawFocusRectangle(g, ClientRectangle, Color.Gray, Color.Black);
        }
    }
    protected override void OnCheckedChanged(EventArgs e)
    {
        base.OnCheckedChanged(e);
        Invalidate();
    }
}

internal sealed class CaptureValueSlider : Control
{
    internal bool SettingsStyle { get; init; }
    private int value;
    private int minimum, maximum;
    public event EventHandler? ValueChanged;
    public int Value
    {
        get => value; set
        {
            int next = Math.Clamp(value, minimum, maximum);
            if (this.value == next)
            {
                return;
            }
            this.value = next;
            Invalidate();
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    public CaptureValueSlider(int minimum, int maximum)
    {
        SetRange(minimum, maximum);
        DoubleBuffered = true;
        TabStop = true;
        AccessibleRole = AccessibleRole.Slider;
        Cursor = Cursors.Hand;
    }
    public void SetRange(int min, int max)
    {
        if (min >= max) { throw new ArgumentOutOfRangeException(nameof(max)); }
        minimum = min;
        maximum = max;
        Value = value;
        Invalidate();
    }
    private int Pad => LogicalToDeviceUnits(7);
    private void SetAt(int x) => Value = minimum + (int)Math.Round((maximum - minimum) * (x - Pad) / (double)Math.Max(1, Width - 2 * Pad));
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            Focus();
            Capture = true;
            SetAt(e.X);
        }
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Capture)
        {
            SetAt(e.X);
        }
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
        {
            Capture = false;
        }
    }
    protected override bool IsInputKey(Keys k) => k is Keys.Left or Keys.Right or Keys.Home or Keys.End || base.IsInputKey(k);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            case Keys.Left:
                Value--;
                break;
            case Keys.Right:
                Value++;
                break;
            case Keys.Home:
                Value = minimum;
                break;
            case Keys.End:
                Value = maximum;
                break;
            default:
                base.OnKeyDown(e);
                return;
        }
        e.Handled = true;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int mid = Height / 2;
        int x = Pad + (int)Math.Round((Width - 2 * Pad) * (value - minimum) / (double)(maximum - minimum)), r = Math.Max(3, Pad - 2);
        if (SettingsStyle)
        {
            // 设置页沿用滑杆的鼠标和键盘操作，仅在浅色纸面上采用朱红进度与焦点样式。
            float d = DeviceDpi / 96f;
            using var rail = new Pen(LauncherStyle.Divider, 4 * d) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(rail, Pad, mid, Width - Pad, mid);
            rail.Color = LauncherStyle.Red;
            g.DrawLine(rail, Pad, mid, x, mid);
            using var ring = new Pen(LauncherStyle.Red, 2 * d);
            g.FillEllipse(Brushes.White, x - r, mid - r, 2 * r, 2 * r);
            g.DrawEllipse(ring, x - r, mid - r, 2 * r, 2 * r);
            if (Focused && ShowFocusCues) { ControlPaint.DrawFocusRectangle(g, ClientRectangle); }
            return;
        }
        using var track = new Pen(Color.Gray, LogicalToDeviceUnits(2)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(track, Pad, mid, Width - Pad, mid);
        using var accent = new Pen(Enabled ? Color.DodgerBlue : Color.DimGray, Math.Max(1, DeviceDpi / 96f));
        g.FillEllipse(Enabled ? Brushes.White : Brushes.Gray, x - r, mid - r, 2 * r, 2 * r);
        g.DrawEllipse(accent, x - r, mid - r, 2 * r, 2 * r);
    }
}

internal sealed class CaptureIconButton : Button
{
    internal CaptureIcon IconKind
    {
        get; set;
    }
    internal bool Selected
    {
        get; set;
    }
    internal bool MenuOpen { get; set; }
    public CaptureIconButton(CaptureIcon icon, string name, int size)
    {
        IconKind = icon;
        AccessibleName = name;
        AccessibleRole = AccessibleRole.PushButton;
        Size = new Size(icon == CaptureIcon.Chevron ? size * 5 / 8 : size, size);
        Margin = Padding.Empty;
        TabStop = true;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Color.FromArgb(48, 48, 48));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool active = Selected || MenuOpen;
        bool hot = Enabled && ClientRectangle.Contains(PointToClient(MousePosition));
        var fill = active ? Color.FromArgb(45, 75, 105) : hot || (Focused && ShowFocusCues) ?
            Color.FromArgb(73, 73, 73) : Parent?.BackColor ?? AnnotationMenuRenderer.Surface;
        if (active || hot || (Focused && ShowFocusCues))
        {
            float d = DeviceDpi / 96f;
            using var shape = CaptureStyle.Rounded(new RectangleF(d, d, Width - 2 * d, Height - 2 * d), Math.Min(5 * d, Width / 4f));
            using var bg = new SolidBrush(fill);
            g.FillPath(bg, shape);
        }
        var color = !Enabled ? Color.FromArgb(102, 102, 102) : IconKind == CaptureIcon.Done ? Color.FromArgb(102, 208, 45) :
            IconKind == CaptureIcon.Cancel ? Color.FromArgb(247, 81, 83) :
            active ? Color.FromArgb(155, 211, 255) : Color.FromArgb(220, 220, 220);
        int iconWidth = Text.Length == 0 ? Width : Height;
        if (Text.Length > 0)
        {
            TextRenderer.DrawText(g, Text, Font, new Rectangle(iconWidth, 0, Width - iconWidth, Height), color,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }
        float s = Math.Min(iconWidth * (IconKind == CaptureIcon.Chevron ? .66f : .56f), Height * .56f) / 20f;
        g.TranslateTransform((iconWidth - 20 * s) / 2, (Height - 20 * s) / 2);
        g.ScaleTransform(s, s);
        if (IconKind == CaptureIcon.Chevron && MenuOpen)
        {
            g.TranslateTransform(0, 20);
            g.ScaleTransform(1, -1);
        }
        DrawGlyph(g, IconKind, color, fill);
    }
    internal static void DrawGlyph(Graphics g, CaptureIcon icon, Color color, Color background)
    {
        using var p = new Pen(color, 1.45f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var brush = new SolidBrush(color);
        void Lines(params Point[] pts) => g.DrawLines(p, pts);
        switch (icon)
        {
            case CaptureIcon.Menu:
                for (int y = 5; y <= 15; y += 5)
                {
                    g.FillEllipse(brush, 6, y, 2, 2);
                    g.FillEllipse(brush, 11, y, 2, 2);
                }
                break;
            case CaptureIcon.Shapes:
                using (var r = CaptureStyle.Rounded(new RectangleF(1, 2, 13, 12), 3))
                {
                    g.DrawPath(p, r);
                }
                using (var bg = new SolidBrush(background))
                {
                    g.FillEllipse(bg, 8, 8, 11, 10);
                }
                g.DrawEllipse(p, 8, 8, 11, 10);
                break;
            case CaptureIcon.Arrow:
                Lines(new(3, 17), new(17, 3), new(17, 13));
                g.DrawLine(p, 17, 3, 7, 3);
                break;
            case CaptureIcon.Pen:
                Lines(new(2, 17), new(4, 11), new(14, 1), new(18, 5), new(8, 15), new(2, 17));
                g.DrawLine(p, 4, 19, 19, 19);
                break;
            case CaptureIcon.Number:
                g.DrawEllipse(p, 1, 1, 17, 17);
                Lines(new(8, 8), new(10, 6), new(10, 13));
                break;
            case CaptureIcon.Text:
                Lines(new(2, 17), new(10, 2), new(18, 17));
                g.DrawLine(p, 5, 12, 15, 12);
                break;
            case CaptureIcon.Highlight:
                using (var tile = CaptureStyle.Rounded(new RectangleF(1, 1, 18, 18), 4)) { g.FillPath(brush, tile); }
                using (var hole = new SolidBrush(background)) { g.FillEllipse(hole, 5, 5, 10, 10); }
                break;
            case CaptureIcon.Watermark:
                Lines(new(2, 9), new(9, 2));
                Lines(new(2, 15), new(15, 2));
                Lines(new(5, 18), new(18, 5));
                Lines(new(11, 18), new(18, 11));
                break;
            case CaptureIcon.Rectangle:
                g.DrawRectangle(p, 2, 3, 16, 14);
                break;
            case CaptureIcon.Ellipse:
                g.DrawEllipse(p, 2, 3, 16, 14);
                break;
            case CaptureIcon.Fill:
                using (var tile = CaptureStyle.Rounded(new RectangleF(2, 3, 16, 14), 2)) { g.FillPath(brush, tile); }
                break;
            case CaptureIcon.AutoMosaic:
                Lines(new(6, 2), new(2, 2), new(2, 6));
                Lines(new(14, 2), new(18, 2), new(18, 6));
                Lines(new(6, 18), new(2, 18), new(2, 14));
                Lines(new(14, 18), new(18, 18), new(18, 14));
                g.FillRectangle(brush, 6, 6, 4, 4);
                g.FillRectangle(brush, 10, 10, 4, 4);
                g.DrawRectangle(p, 6, 6, 8, 8);
                break;
            case CaptureIcon.Eraser:
                Lines(new(2, 12), new(12, 2), new(18, 8), new(9, 17), new(7, 17), new(2, 12));
                g.DrawLine(p, 6, 8, 12, 14);
                g.DrawLine(p, 8, 17, 18, 17);
                break;
            case CaptureIcon.Rules:
                foreach (int y in new[] { 5, 10, 15 })
                {
                    int x = y == 10 ? 13 : 7;
                    g.DrawLine(p, 2, y, x - 2, y);
                    g.DrawLine(p, x + 2, y, 18, y);
                    g.DrawEllipse(p, x - 2, y - 2, 4, 4);
                }
                break;
            case CaptureIcon.Chevron:
                Lines(new(4, 8), new(10, 14), new(16, 8));
                break;
            case CaptureIcon.Mosaic:
                using (var r = CaptureStyle.Rounded(new RectangleF(1, 1, 17, 17), 4))
                {
                    g.DrawPath(p, r);
                    g.SetClip(r);
                    g.FillRectangle(brush, 1, 1, 8.5f, 8.5f);
                    g.FillRectangle(brush, 9.5f, 9.5f, 8.5f, 8.5f);
                }
                break;
            case CaptureIcon.Pin:
                Lines(new(5, 1), new(15, 1), new(13, 5), new(17, 11), new(3, 11), new(7, 5), new(5, 1));
                g.DrawLine(p, 10, 11, 10, 19);
                break;
            case CaptureIcon.Long:
                g.DrawArc(p, 1, 1, 17, 11, 180, 180);
                g.DrawLine(p, 1, 6, 1, 10);
                g.DrawLine(p, 18, 6, 18, 10);
                g.DrawEllipse(p, 1, 13, 5, 5);
                g.DrawEllipse(p, 13, 13, 5, 5);
                g.DrawLine(p, 5, 14, 14, 6);
                g.DrawLine(p, 14, 14, 6, 6);
                break;
            case CaptureIcon.Translate:
                g.DrawRectangle(p, 1.5f, 4, 9, 6);
                g.DrawLine(p, 6, 1, 6, 14);
                Lines(new(10, 18), new(14, 8), new(18, 18));
                g.DrawLine(p, 12, 15, 16, 15);
                break;
            case CaptureIcon.TextScan:
                foreach (var (x, y, dx, dy) in new[] { (1, 2, 1, 1), (18, 2, -1, 1), (1, 18, 1, -1), (18, 18, -1, -1) })
                {
                    Lines(new(x + 3 * dx, y), new(x, y), new(x, y + 3 * dy));
                }
                Lines(new(6, 14), new(10, 6), new(14, 14));
                g.DrawLine(p, 8, 12, 12, 12);
                break;
            case CaptureIcon.Undo:
                Lines(new(6, 2), new(2, 6), new(6, 10));
                g.DrawLine(p, 3, 6, 12, 6);
                g.DrawArc(p, 7, 6, 11, 11, 270, 180);
                g.DrawLine(p, 12, 17, 4, 17);
                break;
            case CaptureIcon.Share:
                using (var path = new GraphicsPath())
                {
                    path.AddBezier(1, 17, 4, 8, 6, 7, 11, 7);
                    path.AddLine(11, 7, 11, 2);
                    path.AddLine(11, 2, 19, 10);
                    path.AddLine(19, 10, 11, 17);
                    path.AddLine(11, 17, 11, 12);
                    path.AddBezier(11, 12, 6, 12, 5, 13, 1, 17);
                    g.DrawPath(p, path);
                }
                break;
            case CaptureIcon.Save:
                g.DrawLine(p, 10, 1, 10, 14);
                Lines(new(4, 9), new(10, 15), new(16, 9));
                Lines(new(1, 15), new(1, 18), new(19, 18), new(19, 15));
                break;
            case CaptureIcon.Cancel:
                g.DrawLine(p, 4, 4, 16, 16);
                g.DrawLine(p, 16, 4, 4, 16);
                break;
            case CaptureIcon.Done:
                Lines(new(1, 11), new(7, 17), new(19, 4));
                break;
        }
    }
}
