using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace NTLauncher;

internal sealed partial class CaptureTextForm
{
    private static readonly Color Accent = Color.FromArgb(29, 102, 225);
    private static readonly Color Tint = Color.FromArgb(232, 241, 255);
    private static readonly Color Divider = Color.FromArgb(222, 228, 236);

    // 使用系统 RichEdit 的按需滚动条与段落行距，仍只接受纯文本粘贴，避免图片和富文本混入 OCR 结果。
    private sealed class TextEditor : RichTextBox
    {
        private const int EmSetTextMode = 0x0459, EmSetParaFormat = 0x0447;
        private const int PlainText = 1, LineSpacing = 0x100;

        [StructLayout(LayoutKind.Explicit, Size = 188)]
        private struct ParaFormat2
        {
            [FieldOffset(0)] public int Size;
            [FieldOffset(4)] public int Mask;
            [FieldOffset(164)] public int Spacing;
            [FieldOffset(170)] public byte Rule;
        }

        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern IntPtr SetParagraph(IntPtr hwnd, int message, IntPtr param, ref ParaFormat2 format);

        internal TextEditor(string name, bool readOnly)
        {
            AccessibleName = name;
            ReadOnly = readOnly;
            DetectUrls = false;
            BorderStyle = BorderStyle.None;
            BackColor = Color.White;
            ForeColor = CaptureStyle.Ink;
            ScrollBars = RichTextBoxScrollBars.Vertical;
            MaxLength = int.MaxValue;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            var plain = Message.Create(Handle, EmSetTextMode, PlainText, 0);
            DefWndProc(ref plain);
            base.OnHandleCreated(e);
            // RichEdit 的倍数行距以 1/20 行计量，留出 25% 行距便于逐行核对。
            var format = new ParaFormat2 { Size = Marshal.SizeOf<ParaFormat2>(), Mask = LineSpacing, Spacing = 25, Rule = 5 };
            SetParagraph(Handle, EmSetParaFormat, 0, ref format);
        }
    }

    private sealed class TextAction : Button
    {
        internal string Symbol { get; set; }
        internal CaptureIcon? TabIcon { get; init; }
        internal bool Selected { get; set; }
        internal bool Primary { get; init; }

        internal TextAction(string label, string symbol = "")
        {
            Text = label;
            Symbol = symbol;
            Cursor = Cursors.Hand;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            DoubleBuffered = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent?.BackColor ?? Color.White);
            bool hot = Enabled && ClientRectangle.Contains(PointToClient(MousePosition));
            var fill = Primary ? !Enabled ? Divider : hot ? Color.FromArgb(18, 84, 200) : Accent :
                Selected ? Tint : hot ? CaptureStyle.Paper : Color.White;
            var ink = !Enabled ? Color.FromArgb(137, 149, 166) : Primary ? Color.White :
                Selected || hot ? Accent : CaptureStyle.Muted;
            float d = DeviceDpi / 96f;
            using var path = CaptureStyle.Rounded(new RectangleF(d, d, Width - 2 * d, Height - 2 * d), 8 * d);
            using var brush = new SolidBrush(fill);
            g.FillPath(brush, path);
            if (Focused && ShowFocusCues)
            {
                using var focus = new Pen(Primary ? CaptureStyle.Ink : Accent, d);
                g.DrawPath(focus, path);
            }

            const TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
            int icon = LogicalToDeviceUnits(TabIcon != null ? 21 : Symbol.Length == 0 ? 0 : 16);
            int gap = icon == 0 ? 0 : LogicalToDeviceUnits(6);
            int textWidth = TextRenderer.MeasureText(g, Text, Font, Size.Empty, flags).Width;
            int x = Math.Max(0, (Width - textWidth - icon - gap) / 2);
            if (TabIcon is { } glyph)
            {
                var state = g.Save();
                g.TranslateTransform(x, (Height - icon) / 2f);
                g.ScaleTransform(icon / 20f, icon / 20f);
                CaptureIconButton.DrawGlyph(g, glyph, ink, fill);
                g.Restore(state);
            }
            else if (Symbol.Length != 0)
            {
                using var symbols = new Font("Segoe MDL2 Assets", 10.5f);
                TextRenderer.DrawText(g, Symbol, symbols, new Rectangle(x, 0, icon, Height), ink, flags | TextFormatFlags.HorizontalCenter);
            }
            x += icon + gap;
            TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, Width - x, Height), ink, flags);
        }
    }

    private sealed class TextPane : Panel
    {
        private readonly Control content;
        private readonly Label title = new() { TextAlign = ContentAlignment.MiddleLeft, ForeColor = CaptureStyle.Ink };
        internal Label Detail { get; } = new() { TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true,
            ForeColor = CaptureStyle.Muted };

        internal TextPane(UiFonts fonts, string heading, Control body, params Control[] actions)
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = Color.White;
            content = body;
            title.Text = heading;
            title.Font = fonts.Heading;
            Detail.Font = fonts.Compact;
            Controls.AddRange([title, Detail, body]);
            Controls.AddRange(actions);
        }

        internal void Arrange(string heading, TextAction? language, TextAction trailing, TextAction? copy = null)
        {
            int Px(int value) => LogicalToDeviceUnits(value);
            int header = Px(56), pad = Px(18), y = Px(10), h = Px(36);
            title.Text = heading;
            title.SetBounds(pad, y, title.PreferredWidth + Px(4), h);
            // 缩放和语言选择都显示四字选项，预览栏还要为长图的五位数尺寸留出空间。
            int menuWidth = Px(106);
            int width = content is CapturePreview ? menuWidth : Px(83);
            trailing.SetBounds(Width - Px(10) - width, y, width, h);
            int right = trailing.Left;
            if (copy != null)
            {
                copy.SetBounds(right - Px(68), y, Px(68), h);
                right = copy.Left;
            }
            Detail.Visible = language == null;
            if (language != null)
            {
                language.SetBounds(title.Right, y, Math.Min(menuWidth, right - title.Right), h);
            }
            else
            {
                Detail.SetBounds(title.Right + Px(4), y, Math.Max(0, right - title.Right - Px(4)), h);
            }
            int margin = content is CapturePreview ? Px(9) : pad;
            content.SetBounds(margin, header + margin, Math.Max(1, Width - 2 * margin),
                Math.Max(1, Height - header - 2 * margin));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent?.BackColor ?? CaptureStyle.Paper);
            float d = DeviceDpi / 96f;
            using var frame = CaptureStyle.Rounded(new RectangleF(d, d, Width - 2 * d, Height - 2 * d), 12 * d);
            using var border = new Pen(Divider, d);
            g.FillPath(Brushes.White, frame);
            g.DrawPath(border, frame);
            g.DrawLine(border, d, 56 * d, Width - d, 56 * d);
        }
    }
}
