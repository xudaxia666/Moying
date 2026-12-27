namespace NTLauncher;

internal sealed partial class RecordingAreaForm
{
    private readonly FlowLayoutPanel annotationBar = Strip(48);
    private readonly Label strokeCaption = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Label strokeValue = new() { TextAlign = ContentAlignment.MiddleCenter, Anchor = AnchorStyles.Left };
    private readonly CaptureValueSlider strokeSlider = new(1, 32) { AccessibleName = "标注粗细" };
    private readonly FlowLayoutPanel strokeGroup = Strip(48), inkPalette = Strip(48), mosaicActions = Strip(48);
    private Color activeInk;
    private readonly FlowLayoutPanel shapeChoices = Strip(48);
    private readonly CaptureIconButton fillShape = new(CaptureIcon.Fill, "实心", 30) { Text = "实心" };
    private readonly CaptureIconButton autoMosaic = new(CaptureIcon.AutoMosaic, "一键打码", 30) { Text = "一键打码" };
    private readonly CaptureIconButton eraseMosaic = new(CaptureIcon.Eraser, "消除打码", 30) { Text = "消除打码" };
    private readonly CaptureIconButton ruleSettings = new(CaptureIcon.Rules, "打码规则", 30);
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
        annotationBar.WrapContents = true;
        annotationBar.Controls.AddRange([shapeChoices, fillShape, mosaicBrush, mosaicRectangle, numberDecimal, numberAlphabetic,
            strokeGroup, mosaicActions, watermarkField, inkPalette, watermarkReset,
            watermarkSize, watermarkDensity, watermarkAngle, watermarkTransparency]);
        // 窄长图窗口以整组换行，避免滑杆和数值分离，或把调色盘挤到窗口外。
        strokeGroup.Controls.AddRange([strokeCaption, strokeSlider, strokeValue]);
        foreach (Control c in annotationBar.Controls.Cast<Control>().Concat(strokeGroup.Controls.Cast<Control>()))
        {
            c.Anchor = AnchorStyles.Left;
            c.Margin = new Padding(ScalePx(3), 0, ScalePx(3), 0);
        }
        AddShapeChoice("矩形", CaptureIcon.Rectangle, ScreenshotTool.Rectangle);
        AddShapeChoice("椭圆", CaptureIcon.Ellipse, ScreenshotTool.Ellipse);
        shapeChoices.BackColor = Color.FromArgb(37, 37, 37);
        shapeChoices.SizeChanged += (_, _) => RoundControl(shapeChoices, ScalePx(6));
        fillShape.Size = new Size(ScalePx(66), ScalePx(30));
        hoverTips.SetToolTip(fillShape, "实心填充，再点一次恢复框线");
        fillShape.Click += (_, _) =>
        {
            if (editing is { Tool: ScreenshotTool.Rectangle or ScreenshotTool.Ellipse } canvas)
            {
                canvas.FillShape = !canvas.FillShape;
                Use(canvas.Tool, false);
            }
        };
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
        eraseMosaic.Size = autoMosaic.Size = new Size(ScalePx(94), ScalePx(30));
        ruleSettings.Size = new Size(ScalePx(30), ScalePx(30));
        autoMosaic.Click += (_, _) => ApplyAutoMosaic();
        eraseMosaic.Click += (_, _) => ToggleEraseRedaction();
        ruleSettings.Click += (_, _) => ShowRedactionRules();
        hoverTips.SetToolTip(autoMosaic, "本机识别选区内的敏感文字并打码，Ctrl+Z 整批撤销");
        hoverTips.SetToolTip(eraseMosaic, "单击高亮区域消除一处自动打码，保留手动补码。Ctrl+Z 恢复");
        hoverTips.SetToolTip(ruleSettings, "查看、导入或导出打码规则");
        mosaicActions.Controls.AddRange([Divider(), autoMosaic, eraseMosaic, ruleSettings]);
        inkPalette.Controls.Add(Divider());
        foreach (var (name, ink) in AnnotationSwatch.Colors)
        {
            var button = new AnnotationSwatch(name, ink) { Size = new Size(ScalePx(26), ScalePx(30)) };
            button.Click += (_, _) => ChooseColor(ink);
            inkPalette.Controls.Add(button);
            hoverTips.SetToolTip(button, name);
        }
        InitializeWatermarkControls();
    }

    private void InitializeWatermarkControls()
    {
        watermarkField.Size = new Size(ScalePx(255), ScalePx(28));
        watermarkField.ValueChanged += (_, _) =>
        {
            if (!updatingProperties && editing is { Tool: ScreenshotTool.Watermark, IsDisposed: false } canvas)
            {
                canvas.PreviewWatermark(watermarkField.Value, activeInk);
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
            canvas.PreviewWatermark(watermarkField.Value, activeInk, change(canvas.WatermarkOptions));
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
            ShowInk(canvas.WatermarkColor);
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
            if (editing is not { } canvas || (canvas.Tool != tool &&
                !(tool == ScreenshotTool.Mosaic && canvas.Tool == ScreenshotTool.EraseRedaction)))
            {
                return;
            }
            apply(canvas);
            Use(tool, false);
        };
    }

    private void ToggleEraseRedaction()
    {
        if (editing == null) { return; }
        // 消除仅为本次编辑的临时工具。主按钮与下次截图仍使用上次选择的笔刷或框选。
        lastEffect = ScreenshotTool.Mosaic;
        var primary = iconButtons[CaptureIcon.Mosaic];
        primary.IconKind = CaptureIcon.Mosaic;
        primary.AccessibleName = "马赛克";
        hoverTips.SetToolTip(primary, "马赛克");
        Use(editing.Tool == ScreenshotTool.EraseRedaction ? ScreenshotTool.Mosaic : ScreenshotTool.EraseRedaction, false);
    }

    private static string EraseHint(ScreenshotCanvas canvas) => canvas.HasAutomaticRedaction ? "单击高亮区域消除" : "暂无自动打码";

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
        bool shape = tool is ScreenshotTool.Rectangle or ScreenshotTool.Ellipse;
        bool text = tool is ScreenshotTool.Number or ScreenshotTool.Text;
        bool watermark = tool == ScreenshotTool.Watermark;
        bool erasing = tool == ScreenshotTool.EraseRedaction;
        bool mosaic = tool == ScreenshotTool.Mosaic || erasing;
        bool rectangle = tool == ScreenshotTool.Mosaic && editing.MosaicMode == MosaicMode.Rectangle;
        updatingProperties = true;
        annotationBar.SuspendLayout();
        try
        {
            shapeChoices.Visible = shape;
            fillShape.Visible = shape;
            fillShape.Selected = shape && editing.FillShape;
            fillShape.AccessibleDescription = fillShape.Selected ? "已开启实心填充" : "当前使用框线";
            fillShape.Invalidate();
            strokeSlider.Enabled = !fillShape.Selected;
            strokeCaption.ForeColor = fillShape.Selected ? Color.DarkGray : Color.White;
            strokeValue.ForeColor = fillShape.Selected ? Color.DarkGray : Color.FromArgb(177, 211, 249);
            foreach (CaptureIconButton b in shapeChoices.Controls)
            {
                b.Selected = (b.IconKind == CaptureIcon.Rectangle && tool == ScreenshotTool.Rectangle) ||
                    (b.IconKind == CaptureIcon.Ellipse && tool == ScreenshotTool.Ellipse);
                b.Invalidate();
            }
            // 首次显示时按从左到右的顺序创建子控件，避免已展开的属性栏切换工具后选项次序颠倒。
            mosaicBrush.Visible = mosaic;
            mosaicRectangle.Visible = mosaic;
            mosaicBrush.Checked = tool == ScreenshotTool.Mosaic && !rectangle;
            mosaicRectangle.Checked = rectangle;
            eraseMosaic.Selected = erasing;
            eraseMosaic.Invalidate();
            numberDecimal.Visible = tool == ScreenshotTool.Number;
            numberAlphabetic.Visible = tool == ScreenshotTool.Number;
            numberDecimal.Checked = tool == ScreenshotTool.Number && editing.NumberStyle == NumberStyle.Decimal;
            numberAlphabetic.Checked = tool == ScreenshotTool.Number && editing.NumberStyle == NumberStyle.Alphabetic;
            strokeCaption.Text = erasing ? EraseHint(editing) : rectangle ? "拖动框选要遮盖的区域" : mosaic ? "直径" : text ? "字号" : "粗细";
            strokeSlider.AccessibleName = mosaic ? "马赛克笔刷直径" : strokeCaption.Text;
            strokeSlider.Width = ScalePx(mosaic ? 142 : 90);
            // 按可能显示的最长值预留宽度，避免大字号下单位换行或拖动时工具条抖动。
            strokeValue.Width = Math.Max(ScalePx(mosaic ? 50 : 38),
                TextRenderer.MeasureText(mosaic ? $"{ScreenshotSettings.MaxMosaicBrushSize} px" : "96 px", strokeValue.Font).Width);
            hoverTips.SetToolTip(strokeSlider, $"拖动调整{strokeCaption.Text}，左右方向键可微调 1 像素");
            strokeSlider.SetRange(text ? 12 : 1, mosaic ? ScreenshotSettings.MaxMosaicBrushSize : text ? 96 : 32);
            strokeSlider.Value = mosaic ? editing.MosaicBrushSize : text ? editing.TextSize : editing.StrokeWidth;
            RefreshStrokeValue();
            strokeGroup.Visible = !watermark;
            strokeSlider.Visible = !watermark && !rectangle && !erasing;
            strokeValue.Visible = !watermark && !rectangle && !erasing;
            mosaicActions.Visible = mosaic;
            watermarkField.Visible = watermark;
            inkPalette.Visible = !mosaic;
            watermarkReset.Visible = watermark;
            watermarkSize.Visible = watermark;
            watermarkDensity.Visible = watermark;
            watermarkAngle.Visible = watermark;
            watermarkTransparency.Visible = watermark;
            if (watermark)
            {
                RefreshWatermarkField();
            }
            else
            {
                ShowInk(editing.InkColor);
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
        // 按可见区域计算整组换行后的位置，保证最后一项也可操作。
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
        if (effects)
        {
            menu.AddDivider();
            menu.AddChoice("一键打码", ApplyAutoMosaic, icon: CaptureIcon.AutoMosaic, hint: "识别当前选区");
            menu.AddChoice("消除打码", ToggleEraseRedaction, editing.Tool == ScreenshotTool.EraseRedaction,
                CaptureIcon.Eraser, hint: "逐处取消自动打码");
            menu.AddChoice("打码规则…", ShowRedactionRules, icon: CaptureIcon.Rules, hint: "管理与导入");
        }
        ShowAnnotationMenu(menu);
    }

    private void ShowInk(Color ink)
    {
        activeInk = ink;
        foreach (var button in inkPalette.Controls.OfType<AnnotationSwatch>())
        {
            button.ShowInk(ink);
        }
    }

    private void ChooseColor(Color? preset)
    {
        if (editing == null)
        {
            return;
        }
        if (preset == null)
        {
            pixelLoupe?.Hide();
            using var dialog = new ColorDialog { Color = activeInk, FullOpen = true };
            if (dialog.ShowDialog(this) != DialogResult.OK) { return; }
            preset = dialog.Color;
        }
        editing.InkColor = preset.Value;
        ShowInk(preset.Value);
        if (editing.Tool == ScreenshotTool.Watermark)
        {
            editing.PreviewWatermark(watermarkField.Value, activeInk);
            editing.CommitWatermark();
        }
        editing.Focus();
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
        bool below = !annotationBar.Visible || annotationBar.Bottom <= editBar.Top;
        menu.Open(below, RectangleToScreen(editBar.Bounds));
    }
}
