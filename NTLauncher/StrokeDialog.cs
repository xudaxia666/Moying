namespace NTLauncher;

internal sealed class StrokeDialog : Form
{
    private readonly TextBox caption = new();
    private readonly NumericUpDown weight = new();
    private readonly CheckBox filled = new() { Text = "实心填充", AutoSize = true };
    private readonly Button swatch = new() { AccessibleName = "标注颜色", FlatStyle = FlatStyle.Flat };
    internal string Caption => caption.Text;
    internal Color Ink => swatch.BackColor;
    internal int Weight => (int)weight.Value;
    internal bool Filled => filled.Checked;

    internal StrokeDialog(Form parent, ScreenshotTool kind, string text, Color color, int width, bool fill)
    {
        Font = parent.Font;
        Text = "修改标注";
        BackColor = Color.White;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ShowInTaskbar = MinimizeBox = MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.None;
        int U(int n) => parent.LogicalToDeviceUnits(n);
        bool label = kind is ScreenshotTool.Text or ScreenshotTool.Number;
        int y = U(18);
        if (label)
        {
            caption.Multiline = kind == ScreenshotTool.Text;
            caption.AccessibleName = "标注内容";
            caption.Text = text;
            caption.SetBounds(U(18), y, U(324), U(caption.Multiline ? 84 : 30));
            Controls.Add(caption);
            y = caption.Bottom + U(14);
        }
        var title = CaptureStyle.Label(label ? "字号" : "粗细");
        title.Location = new Point(U(18), y + U(4));
        weight.Minimum = label ? 12 : 1;
        weight.Maximum = label ? 96 : 32;
        weight.Value = Math.Clamp(width, (int)weight.Minimum, (int)weight.Maximum);
        weight.SetBounds(U(65), y, U(70), U(28));
        weight.AccessibleName = title.Text;
        swatch.SetBounds(U(150), y, U(46), U(26));
        swatch.BackColor = color;
        swatch.Click += (_, _) =>
        {
            using var picker = new ColorDialog { Color = Ink, FullOpen = true };
            if (picker.ShowDialog(this) == DialogResult.OK) { swatch.BackColor = picker.Color; }
        };
        filled.Location = new Point(U(214), y + U(3));
        filled.Checked = fill;
        filled.Visible = kind is ScreenshotTool.Rectangle or ScreenshotTool.Ellipse;
        var ok = CaptureStyle.Button("确定", () =>
        {
            if (label && string.IsNullOrWhiteSpace(Caption)) { caption.Focus(); return; }
            DialogResult = DialogResult.OK;
        }, true);
        var cancel = CaptureStyle.Button("取消", () => DialogResult = DialogResult.Cancel);
        ok.Location = new Point(U(260), y + U(48));
        cancel.Location = new Point(U(170), y + U(48));
        Controls.AddRange([title, weight, swatch, filled, cancel, ok]);
        CancelButton = cancel;
        if (!caption.Multiline) { AcceptButton = ok; }
        ClientSize = new Size(U(360), ok.Bottom + U(18));
    }
}
