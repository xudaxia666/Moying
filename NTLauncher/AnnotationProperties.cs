using System.Drawing.Drawing2D;

namespace NTLauncher;

internal sealed partial class RecordingAreaForm
{
    private readonly FlowLayoutPanel annotationBar = Strip(48);
    private readonly Label strokeCaption = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Label strokeValue = new() { TextAlign = ContentAlignment.MiddleCenter, Anchor = AnchorStyles.Left };
    private readonly CaptureValueSlider strokeSlider = new(1, 32) { AccessibleName = "标注粗细" };
    private readonly AnnotationSwatch swatch = new();
    private readonly Panel swatchDivider = new();
    private readonly FlowLayoutPanel shapeChoices = Strip(48);
    private readonly RadioButton mosaicBrush = new(), mosaicRectangle = new();
    private readonly RadioButton numberDecimal = new(), numberAlphabetic = new();
    private readonly WatermarkField watermarkField = new();
    private readonly Button watermarkReset = new();
    private readonly WatermarkAdjustment watermarkSize = new("字号", WatermarkStyle.MinFontSize, WatermarkStyle.MaxFontSize, "自动 52");
    private readonly WatermarkAdjustment watermarkDensity = new("密度", (int)WatermarkDensity.Sparse, (int)WatermarkDensity.Dense, "标准");
    private readonly WatermarkAdjustment watermarkAngle = new("方向", WatermarkStyle.MinAngle, WatermarkStyle.MaxAngle, "-90°");
    private readonly WatermarkAdjustment watermarkTransparency = new("透明度", 0, 100, "100%");
    private ScreenshotTool lastMark = ScreenshotTool.Number;
    private ScreenshotTool lastEffect = ScreenshotTool.Mosaic;
    private ScreenshotTool lastShape = ScreenshotTool.Rectangle;
    private bool updatingProperties;

    private void InitializeAnnotationBar()
    {
        annotationBar.Name = "annotationBar";
        annotationBar.Visible = false;
        annotationBar.Font = editBar.Font;
        annotationBar.Padding = new Padding(ScalePx(6), ScalePx(5), ScalePx(6), ScalePx(5));
        annotationBar.SizeChanged += (_, _) => RoundControl(annotationBar, ScalePx(8));
        Controls.Add(annotationBar);
        annotationBar.Controls.AddRange([shapeChoices, mosaicBrush, mosaicRectangle, numberDecimal, numberAlphabetic,
            strokeCaption, strokeSlider, strokeValue, watermarkField, swatchDivider, swatch, watermarkReset,
            watermarkSize, watermarkDensity, watermarkAngle, watermarkTransparency]);
        foreach (Control c in annotationBar.Controls)
        {
            c.Anchor = AnchorStyles.Left;
            c.Margin = new Padding(ScalePx(3), 0, ScalePx(3), 0);
        }
        AddShapeChoice("矩形", CaptureIcon.Rectangle, ScreenshotTool.Rectangle);
        AddShapeChoice("椭圆", CaptureIcon.Ellipse, ScreenshotTool.Ellipse);
        shapeChoices.BackColor = Color.FromArgb(37, 37, 37);
        shapeChoices.SizeChanged += (_, _) => RoundControl(shapeChoices, ScalePx(6));
        SetModeChoice(mosaicBrush, ScreenshotTool.Mosaic, "笔刷", "单击或按住左键涂抹，滑杆调整笔刷直径", c => c.MosaicMode = MosaicMode.Brush);
        SetModeChoice(mosaicRectangle, ScreenshotTool.Mosaic, "框选", "按住左键拖出矩形，松开后遮盖整个区域", c => c.MosaicMode = MosaicMode.Rectangle);
        SetModeChoice(numberDecimal, ScreenshotTool.Number, "123", "数字序号（1、2、3…）", c => c.NumberStyle = NumberStyle.Decimal);
        SetModeChoice(numberAlphabetic, ScreenshotTool.Number, "ABC", "字母序号（A、B、C…）", c => c.NumberStyle = NumberStyle.Alphabetic);
        strokeSlider.BackColor = annotationBar.BackColor;
        strokeSlider.Size = new Size(ScalePx(90), ScalePx(30));
        strokeValue.Size = new Size(ScalePx(25), ScalePx(24));
        strokeValue.AccessibleName = "当前标注数值";
        strokeValue.ForeColor = Color.FromArgb(177, 211, 249);
        strokeSlider.ValueChanged += (_, _) =>
        {
            RefreshStrokeValue();
            if (editing == null || updatingProperties)
            {
                return;
            }
            if (editing.Tool is ScreenshotTool.Text or ScreenshotTool.Number)
            {
                editing.TextSize = strokeSlider.Value;
            }
            else if (editing.Tool == ScreenshotTool.Mosaic)
            {
                editing.MosaicBrushSize = strokeSlider.Value;
            }
            else
            {
                editing.StrokeWidth = strokeSlider.Value;
            }
        };
        swatchDivider.Size = new Size(ScalePx(1), ScalePx(18));
        swatchDivider.BackColor = Color.FromArgb(82, 82, 82);
        swatch.Size = new Size(ScalePx(40), ScalePx(30));
        swatch.Click += (_, _) => ShowColors();
        hoverTips.SetToolTip(swatch, "标注颜色");
        InitializeWatermarkControls();
    }

    private void InitializeWatermarkControls()
    {
        watermarkField.Size = new Size(ScalePx(255), ScalePx(28));
        watermarkField.ValueChanged += (_, _) =>
        {
            if (!updatingProperties && editing is { Tool: ScreenshotTool.Watermark, IsDisposed: false } canvas)
            {
                canvas.PreviewWatermark(watermarkField.Value, swatch.Ink);
            }
        };
        watermarkField.Leave += (_, _) => CommitInlineWatermark();
        watermarkField.EditingFinished += (_, _) =>
        {
            CommitInlineWatermark();
            editing?.Focus();
        };
        watermarkReset.Text = "重置";
        watermarkReset.AccessibleName = "重置水印样式";
        watermarkReset.Cursor = Cursors.Hand;
        watermarkReset.FlatStyle = FlatStyle.Flat;
        watermarkReset.FlatAppearance.BorderSize = 0;
        watermarkReset.BackColor = Color.FromArgb(65, 65, 65);
        watermarkReset.Size = new Size(ScalePx(48), ScalePx(26));
        RoundControl(watermarkReset, ScalePx(5));
        hoverTips.SetToolTip(watermarkReset, "恢复默认字号、密度、方向和透明度，保留文字与颜色");
        watermarkReset.Click += (_, _) =>
        {
            PreviewWatermarkStyle(_ => new WatermarkStyle());
            CommitInlineWatermark();
        };
        annotationBar.SetFlowBreak(watermarkReset, true);
        Bind(watermarkSize, "字号按原图像素计算，重置可恢复自动字号", (s, v) => s with { FontSize = v });
        Bind(watermarkDensity, "向左更稀疏，向右更密集", (s, v) => s with { Density = (WatermarkDensity)v });
        Bind(watermarkAngle, "0° 为水平，负数向右上，正数向右下，左右键可微调 1°", (s, v) => s with { Angle = v });
        Bind(watermarkTransparency, "0% 不透明，100% 完全透明，左右键可微调 1%", (s, v) => s with { Transparency = v });

        void Bind(WatermarkAdjustment control, string tip, Func<WatermarkStyle, int, WatermarkStyle> change)
        {
            var slider = control.Slider;
            hoverTips.SetToolTip(slider, tip);
            slider.ValueChanged += (_, _) => PreviewWatermarkStyle(s => change(s, slider.Value));
            // 拖动和长按方向键时只预览，释放或移走焦点后再写入一条撤销记录。
            slider.MouseCaptureChanged += (_, _) =>
            {
                if (!slider.Capture) { CommitInlineWatermark(); }
            };
            slider.KeyUp += (_, _) => CommitInlineWatermark();
            slider.Leave += (_, _) => CommitInlineWatermark();
        }
    }

    private void PreviewWatermarkStyle(Func<WatermarkStyle, WatermarkStyle> change)
    {
        if (!updatingProperties && editing is { Tool: ScreenshotTool.Watermark, IsDisposed: false } canvas)
        {
            canvas.PreviewWatermark(watermarkField.Value, swatch.Ink, change(canvas.WatermarkOptions));
            RefreshWatermarkField();
        }
    }

    private void CommitInlineWatermark()
    {
        if (!updatingProperties && editing is { Tool: ScreenshotTool.Watermark, IsDisposed: false } canvas)
        {
            canvas.CommitWatermark();
        }
    }

    private void RefreshWatermarkField()
    {
        if (editing is not { Tool: ScreenshotTool.Watermark } canvas)
        {
            return;
        }
        bool wasUpdating = updatingProperties;
        updatingProperties = true;
        try
        {
            watermarkField.Value = canvas.WatermarkText;
            swatch.Ink = canvas.WatermarkColor;
            var style = canvas.WatermarkOptions;
            int size = (int)Math.Round(canvas.WatermarkFontSize);
            watermarkSize.SetValue(size, style.FontSize == 0 ? $"自动 {size}" : $"{size} px");
            watermarkDensity.SetValue((int)style.Density, style.Density switch
            {
                WatermarkDensity.Sparse => "稀疏",
                WatermarkDensity.Loose => "较疏",
                WatermarkDensity.Compact => "较密",
                WatermarkDensity.Dense => "密集",
                _ => "标准"
            });
            watermarkAngle.SetValue(style.Angle, $"{style.Angle}°");
            watermarkTransparency.SetValue(style.Transparency, $"{style.Transparency}%");
        }
        finally { updatingProperties = wasUpdating; }
    }

    private void AddShapeChoice(string name, CaptureIcon icon, ScreenshotTool tool)
    {
        var b = new CaptureIconButton(icon, name, ScalePx(30)) { Text = name, Width = ScalePx(66) };
        b.Click += (_, _) => Use(lastShape = tool, false);
        shapeChoices.Controls.Add(b);
        hoverTips.SetToolTip(b, name);
    }

    private void SetModeChoice(RadioButton choice, ScreenshotTool tool, string name, string tip, Action<ScreenshotCanvas> apply)
    {
        choice.Text = name;
        choice.AccessibleName = tool == ScreenshotTool.Mosaic ? "马赛克" + name : tip;
        choice.Appearance = Appearance.Button;
        choice.AutoCheck = false;
        choice.TextAlign = ContentAlignment.MiddleCenter;
        choice.Cursor = Cursors.Hand;
        choice.Size = new Size(ScalePx(50), ScalePx(29));
        choice.FlatStyle = FlatStyle.Flat;
        choice.FlatAppearance.BorderSize = 0;
        choice.BackColor = Color.FromArgb(37, 37, 37);
        choice.FlatAppearance.MouseOverBackColor = Color.FromArgb(72, 72, 72);
        choice.FlatAppearance.CheckedBackColor = Color.FromArgb(29, 103, 181);
        RoundControl(choice, ScalePx(5));
        hoverTips.SetToolTip(choice, tip);
        choice.Click += (_, _) =>
        {
            if (editing is not { } canvas || canvas.Tool != tool)
            {
                return;
            }
            apply(canvas);
            Use(tool, false);
        };
    }

    private void RefreshStrokeValue()
    {
        strokeValue.Text = $"{strokeSlider.Value} px";
        strokeSlider.AccessibleDescription = $"{strokeSlider.AccessibleName} {strokeValue.Text}";
    }

    private void UpdateAnnotationBar()
    {
        if (editing == null || editing.Tool == ScreenshotTool.Select)
        {
            annotationBar.Hide();
            return;
        }
        var tool = editing.Tool;
        bool text = tool is ScreenshotTool.Number or ScreenshotTool.Text;
        bool watermark = tool == ScreenshotTool.Watermark;
        bool mosaic = tool == ScreenshotTool.Mosaic;
        bool rectangle = mosaic && editing.MosaicMode == MosaicMode.Rectangle;
        updatingProperties = true;
        annotationBar.SuspendLayout();
        try
        {
            shapeChoices.Visible = tool is ScreenshotTool.Rectangle or ScreenshotTool.Ellipse;
            foreach (CaptureIconButton b in shapeChoices.Controls)
            {
                b.Selected = (b.IconKind == CaptureIcon.Rectangle && tool == ScreenshotTool.Rectangle) ||
                    (b.IconKind == CaptureIcon.Ellipse && tool == ScreenshotTool.Ellipse);
                b.Invalidate();
            }
            // 首次显示时按从左到右的顺序创建子控件，避免已展开的属性栏切换工具后选项次序颠倒。
            mosaicBrush.Visible = mosaic;
            mosaicRectangle.Visible = mosaic;
            mosaicBrush.Checked = mosaic && !rectangle;
            mosaicRectangle.Checked = rectangle;
            numberDecimal.Visible = tool == ScreenshotTool.Number;
            numberAlphabetic.Visible = tool == ScreenshotTool.Number;
            numberDecimal.Checked = tool == ScreenshotTool.Number && editing.NumberStyle == NumberStyle.Decimal;
            numberAlphabetic.Checked = tool == ScreenshotTool.Number && editing.NumberStyle == NumberStyle.Alphabetic;
            strokeCaption.Text = rectangle ? "拖动框选要遮盖的区域" : mosaic ? "直径" : text ? "字号" : "粗细";
            strokeSlider.AccessibleName = mosaic ? "马赛克笔刷直径" : strokeCaption.Text;
            strokeSlider.Width = ScalePx(mosaic ? 142 : 90);
            // 按可能显示的最长值预留宽度，避免大字号下单位换行或拖动时工具条抖动。
            strokeValue.Width = Math.Max(ScalePx(mosaic ? 50 : 38),
                TextRenderer.MeasureText(mosaic ? $"{ScreenshotSettings.MaxMosaicBrushSize} px" : "96 px", strokeValue.Font).Width);
            hoverTips.SetToolTip(strokeSlider, $"拖动调整{strokeCaption.Text}，左右方向键可微调 1 像素");
            strokeSlider.SetRange(text ? 12 : 1, mosaic ? ScreenshotSettings.MaxMosaicBrushSize : text ? 96 : 32);
            strokeSlider.Value = mosaic ? editing.MosaicBrushSize : text ? editing.TextSize : editing.StrokeWidth;
            RefreshStrokeValue();
            annotationBar.WrapContents = watermark;
            watermarkField.Visible = watermark;
            watermarkReset.Visible = watermark;
            watermarkSize.Visible = watermark;
            watermarkDensity.Visible = watermark;
            watermarkAngle.Visible = watermark;
            watermarkTransparency.Visible = watermark;
            strokeCaption.Visible = !watermark;
            strokeSlider.Visible = strokeValue.Visible = !watermark && !rectangle;
            swatch.Visible = swatchDivider.Visible = !mosaic;
            if (watermark)
            {
                RefreshWatermarkField();
            }
            else
            {
                swatch.Ink = editing.InkColor;
            }
            annotationBar.Show();
        }
        finally { annotationBar.ResumeLayout(true); updatingProperties = false; }
    }

    private void PositionAnnotationBar(Rectangle monitor)
    {
        if (editing == null || editing.Tool == ScreenshotTool.Select || !annotationBar.Visible)
        {
            return;
        }
        CaptureIcon group = editing.Tool switch
        {
            ScreenshotTool.Rectangle or ScreenshotTool.Ellipse => CaptureIcon.Shapes,
            ScreenshotTool.Arrow => CaptureIcon.Arrow,
            ScreenshotTool.Pen => CaptureIcon.Pen,
            ScreenshotTool.Text or ScreenshotTool.Number => CaptureIcon.Number,
            _ => CaptureIcon.Mosaic
        };
        var owner = iconButtons[group];
        // 编辑器收窄时允许较宽的水印参数另起一行，保证最后一项也可拖动。
        annotationBar.MaximumSize = new Size(monitor.Width, 0);
        var size = annotationBar.GetPreferredSize(Size.Empty);
        int gap = ScalePx(8);
        int center = editBar.Left + owner.Left + owner.Width / 2;
        int below = editBar.Bottom + gap, above = editBar.Top - gap - size.Height;
        int y = below + size.Height <= monitor.Bottom ? below : above;
        annotationBar.Location = new Point(Math.Clamp(center - size.Width / 2, monitor.Left, Math.Max(monitor.Left, monitor.Right - size.Width)),
            Math.Clamp(y, monitor.Top, Math.Max(monitor.Top, monitor.Bottom - size.Height)));
        annotationBar.BringToFront();
    }

    private void ShowToolChoices(Button owner, CaptureIcon group)
    {
        if (editing == null)
        {
            return;
        }
        bool effects = group == CaptureIcon.Mosaic;
        (ScreenshotTool Tool, CaptureIcon Icon, string Name, string Hint)[] choices = effects
            ? [(ScreenshotTool.Mosaic, CaptureIcon.Mosaic, "马赛克", "涂抹或框选遮盖"),
               (ScreenshotTool.Highlight, CaptureIcon.Highlight, "高亮", "划出重点"),
               (ScreenshotTool.Watermark, CaptureIcon.Watermark, "水印", "添加平铺文字")]
            : [(ScreenshotTool.Text, CaptureIcon.Text, "文本", "点击输入文字"),
               (ScreenshotTool.Number, CaptureIcon.Number, "序号", "点击连续编号")];
        var menu = new ToolbarPopup(owner, 184, annotation: true);
        foreach (var (tool, icon, name, hint) in choices)
        {
            menu.AddChoice(name, () =>
            {
                if (effects)
                {
                    lastEffect = tool;
                }
                else
                {
                    lastMark = tool;
                }
                var primary = iconButtons[group];
                primary.IconKind = icon;
                primary.AccessibleName = name;
                hoverTips.SetToolTip(primary, name);
                Use(tool, false);
            }, editing.Tool == tool, icon, hint: hint);
        }
        ShowAnnotationMenu(menu);
    }

    private void ShowColors()
    {
        if (editing == null)
        {
            return;
        }
        var menu = new ToolbarPopup(swatch, 160, annotation: true) { ShowItemToolTips = true };
        var colors = new (string Name, Color Ink)[] {
            ("红色", Color.FromArgb(249,59,58)), ("橙色", Color.Orange), ("黄色", Color.Gold),
            ("绿色", Color.LimeGreen), ("蓝色", Color.DodgerBlue), ("紫色", Color.MediumOrchid), ("白色", Color.White), ("黑色", Color.Black)
        };
        void Choose(Color color)
        {
            if (editing == null)
            {
                return;
            }
            editing.InkColor = color;
            swatch.Ink = color;
            if (editing.Tool == ScreenshotTool.Watermark)
            {
                editing.PreviewWatermark(watermarkField.Value, color);
                editing.CommitWatermark();
            }
        }
        foreach (var (name, ink) in colors)
        {
            menu.AddColor(name, ink, swatch.Ink.ToArgb() == ink.ToArgb(), () => Choose(ink));
        }
        menu.AddDivider();
        menu.AddChoice("自定义…", () =>
        {
            using var d = new ColorDialog { Color = swatch.Ink, FullOpen = true };
            if (d.ShowDialog(this) == DialogResult.OK)
            {
                Choose(d.Color);
            }
        }, !colors.Any(c => c.Ink.ToArgb() == swatch.Ink.ToArgb()), ink: swatch.Ink);
        ShowAnnotationMenu(menu);
    }

    private void ShowAnnotationMenu(ToolbarPopup menu)
    {
        var owner = menu.Trigger;
        if (annotationMenu is { } previous)
        {
            previous.Close();
            if (previous.Trigger == owner) { menu.Dispose(); return; }
        }
        annotationMenu = menu;
        hoverTips.Hide(owner);
        pixelLoupe?.Hide();
        if (owner is CaptureIconButton button) { button.MenuOpen = true; button.Invalidate(); }
        menu.Closed += (_, e) =>
        {
            annotationMenu = null;
            if (owner.IsDisposed) { return; }
            // WinForms 的菜单过滤器可能在工作区收到本次按下消息前就关闭菜单。
            // 只保留这一轮点击的入口，避免把下一次正常操作当作收起菜单。
            if (e.CloseReason == ToolStripDropDownCloseReason.AppClicked && !Disposing && IsHandleCreated)
            {
                dismissedTrigger = owner;
                BeginInvoke(new Action(() => dismissedTrigger = null));
            }
            if (owner is CaptureIconButton trigger) { trigger.MenuOpen = false; trigger.Invalidate(); }
            if (e.CloseReason == ToolStripDropDownCloseReason.Keyboard) { owner.Focus(); }
        };
        // 未展开属性时优先向选区外侧展开。色板继续向属性条外侧打开，主栏菜单则避开当前属性条。
        bool onProperties = annotationBar.Contains(owner);
        bool below = !annotationBar.Visible || (onProperties
            ? annotationBar.Top >= editBar.Bottom : annotationBar.Bottom <= editBar.Top);
        var avoid = onProperties ? Rectangle.Union(annotationBar.Bounds, editBar.Bounds) : editBar.Bounds;
        menu.Open(below, RectangleToScreen(avoid));
    }
}

internal sealed class AnnotationSwatch : Button
{
    private Color ink;
    public Color Ink
    {
        get => ink;
        set
        {
            ink = value;
            AccessibleDescription = $"#{ink.R:X2}{ink.G:X2}{ink.B:X2}";
            Invalidate();
        }
    }
    public AnnotationSwatch()
    {
        AccessibleName = "标注颜色";
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        TabStop = true;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent!.BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float d = DeviceDpi / 96f, side = 18 * d, x = 4 * d, y = (Height - side) / 2;
        using var path = CaptureStyle.Rounded(new RectangleF(x, y, side, side), 4 * d);
        using var fill = new SolidBrush(ink);
        using var border = new Pen(Color.FromArgb(116, 116, 116), d / 2);
        g.FillPath(fill, path);
        g.DrawPath(border, path);
        using var p = new Pen(Color.Silver, d) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLines(p, new PointF[] { new(x + side + 5 * d, Height / 2f - d), new(x + side + 8 * d, Height / 2f + 2 * d), new(x + side + 11 * d, Height / 2f - d) });
        if (Focused && ShowFocusCues)
        {
            ControlPaint.DrawFocusRectangle(g, ClientRectangle, Color.White, Parent.BackColor);
        }
    }
}
