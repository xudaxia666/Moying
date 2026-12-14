using System.Drawing.Drawing2D;

namespace NTLauncher;

internal sealed class AnnotationTextBox : TextBox
{
    public bool Composing { get; private set; }

    public AnnotationTextBox()
    {
        // 保留系统输入法、光标、选区与剪贴板。透明背景由父画布重绘，包含已提交的打码和其他标注。
        SetStyle(ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Color.Transparent;
        BorderStyle = BorderStyle.None;
        Multiline = true;
        AcceptsReturn = true;
        WordWrap = false;
        MaxLength = 4096;
        AccessibleName = "标注文字";
    }

    internal static void DrawCaption(Graphics graphics, string text, Font font, Brush ink, Point origin)
    {
        // 预览和成图使用同一排版规则，避免输入时的字体留白和自动折行改变落点。
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var format = StringFormat.GenericTypographic;
        graphics.DrawString(text, font, ink, origin, format);
    }

    internal Size ContentSize()
    {
        var size = TextRenderer.MeasureText(Text + " ", Font, Size.Empty,
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);
        return new Size(Math.Max(Font.Height, size.Width) + Font.Height, Math.Max(Font.Height, size.Height) + 3);
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (SelectionLength > 0)
        {
            using var format = StringFormat.GenericTypographic;
            format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
            format.SetMeasurableCharacterRanges([new CharacterRange(SelectionStart, SelectionLength)]);
            using var selected = e.Graphics.MeasureCharacterRanges(Text, Font, ClientRectangle, format)[0];
            using var tint = new SolidBrush(Color.FromArgb(110, SystemColors.Highlight));
            e.Graphics.FillRegion(tint, selected);
        }
        using var ink = new SolidBrush(ForeColor);
        DrawCaption(e.Graphics, Text, Font, ink, Point.Empty);
    }

    protected override void WndProc(ref Message m)
    {
        const int setFont = 0x30, setMargins = 0xD3, setSelection = 0xB1;
        const int keyDown = 0x100, keyUp = 0x101, imeStart = 0x10D, imeEnd = 0x10E;
        const int mouseMove = 0x200, leftDown = 0x201, leftUp = 0x202;
        if (m.Msg == imeStart) { Composing = true; }
        if (m.Msg == imeEnd) { Composing = false; }
        base.WndProc(ref m);
        if (IsDisposed || Disposing) { return; }
        if (m.Msg == setFont)
        {
            // 原生 EDIT 会随字号增加左右边距，清除两侧边距，让光标和点击位置对齐画布文字。
            var margins = Message.Create(m.HWnd, setMargins, 3, 0);
            DefWndProc(ref margins);
        }
        // 原生 EDIT 的键盘和鼠标选择有时直接刷新局部字符，需要一并刷新透明底图。
        if (m.Msg is keyDown or keyUp or leftDown or leftUp or setSelection or imeEnd || (m.Msg == mouseMove && Capture))
        {
            Invalidate();
        }
    }
}
