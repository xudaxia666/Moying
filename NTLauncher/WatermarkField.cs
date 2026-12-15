using System.Drawing.Drawing2D;

namespace NTLauncher;

internal sealed class WatermarkAdjustment : Panel
{
    private readonly Label value = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, ForeColor = Color.FromArgb(177, 211, 249) };
    private readonly Label caption = new() { Dock = DockStyle.Left, TextAlign = ContentAlignment.MiddleLeft };
    private readonly string widestValue;
    public CaptureValueSlider Slider { get; }

    public WatermarkAdjustment(string title, int min, int max, string widestValue)
    {
        this.widestValue = widestValue;
        caption.Text = title;
        Padding = new Padding(0, LogicalToDeviceUnits(5), 0, 0);
        Slider = new CaptureValueSlider(min, max)
        {
            AccessibleName = "水印" + title, Dock = DockStyle.Bottom, Height = LogicalToDeviceUnits(22)
        };
        Controls.AddRange([value, caption, Slider]);
        FitLabels();
        FontChanged += (_, _) => FitLabels();
    }

    private void FitLabels()
    {
        // 只调整工具条的文字留白，滑杆的数值仍是原图参数。
        caption.Width = caption.PreferredWidth;
        int width = caption.Width + TextRenderer.MeasureText(widestValue, Font).Width;
        Size = new Size(Math.Max(LogicalToDeviceUnits(84), width),
            Padding.Top + Math.Max(LogicalToDeviceUnits(19), caption.PreferredHeight) + Slider.Height);
    }

    public void SetValue(int number, string text)
    {
        Slider.Value = number;
        value.Text = text;
        Slider.AccessibleDescription = $"{Slider.AccessibleName} {text}";
    }
}

internal sealed class WatermarkField : UserControl
{
    private readonly Entry input = new();
    private readonly ClearButton clear = new();
    private static readonly Color Fill = Color.FromArgb(61, 61, 61);
    public event EventHandler? ValueChanged;
    public event EventHandler? EditingFinished;
    public string Value
    {
        get => input.Text;
        set
        {
            if (input.Text != value)
            {
                input.Text = value;
            }
        }
    }
    public bool TextFocused => input.Focused;
    public void FocusText() => input.Focus();

    public WatermarkField()
    {
        AccessibleName = "水印编辑";
        DoubleBuffered = true;
        BackColor = AnnotationMenuRenderer.Surface;
        input.AccessibleName = "水印文字";
        input.PlaceholderText = "输入水印文字";
        input.MaxLength = 100;
        input.BackColor = Fill;
        input.ForeColor = Color.White;
        input.BorderStyle = BorderStyle.None;
        input.TextChanged += (_, _) =>
        {
            clear.Enabled = input.TextLength > 0;
            ValueChanged?.Invoke(this, EventArgs.Empty);
        };
        input.Done += (_, _) => EditingFinished?.Invoke(this, EventArgs.Empty);
        clear.AccessibleName = "清除水印";
        clear.Enabled = false;
        clear.Click += (_, _) => { input.Clear(); FocusText(); };
        Controls.AddRange([input, clear]);
    }
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (input == null || clear == null)
        {
            return;
        }
        int side = LogicalToDeviceUnits(17), pad = LogicalToDeviceUnits(9);
        clear.Bounds = new Rectangle(Width - side - pad, (Height - side) / 2, side, side);
        input.SetBounds(pad, Math.Max(0, (Height - input.PreferredHeight) / 2),
            Math.Max(1, clear.Left - pad * 2), input.PreferredHeight);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float d = DeviceDpi / 96f;
        using var path = CaptureStyle.Rounded(new RectangleF(d / 2, d / 2, Width - d, Height - d), 6 * d);
        using var fill = new SolidBrush(Fill);
        using var edge = new Pen(Color.FromArgb(76, 76, 76), d);
        e.Graphics.FillPath(fill, path);
        e.Graphics.DrawPath(edge, path);
    }
    private sealed class Entry : TextBox
    {
        public bool Composing
        {
            get; private set;
        }
        public event EventHandler? Done;
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x10D)
            {
                Composing = true;
            } // WM_IME_STARTCOMPOSITION
            else if (m.Msg == 0x10E)
            {
                Composing = false;
            }
            base.WndProc(ref m);
        }
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (!Composing && (keyData is Keys.Enter or Keys.Escape))
            {
                Done?.Invoke(this, EventArgs.Empty);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }
    private sealed class ClearButton : Button
    {
        public ClearButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            BackColor = Fill;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Fill);
            if (!Enabled)
            {
                return;
            }
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float d = DeviceDpi / 96f, side = Math.Min(Width, Height);
            using var bg = new SolidBrush(Focused || ClientRectangle.Contains(PointToClient(MousePosition)) ? Color.DimGray : Color.FromArgb(82, 82, 82));
            g.FillEllipse(bg, 1, 1, side - 2, side - 2);
            using var pen = new Pen(Color.White, 1.6f * d) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(pen, side * .33f, side * .33f, side * .67f, side * .67f);
            g.DrawLine(pen, side * .67f, side * .33f, side * .33f, side * .67f);
        }
    }
}
