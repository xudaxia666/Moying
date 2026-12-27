using System.Drawing.Imaging;
using NTLauncher;

internal static partial class Program
{
    private static void AnnotationMenus(string? images)
    {
        // 只向测试窗口投递消息，验证 WinForms 菜单消息过滤顺序，不操作真实光标或剪贴板。
        static void Click(Control target, Rectangle where)
        {
            int pos = ((where.Top + where.Height / 2) << 16) | (where.Left + where.Width / 2);
            PostTestMessage(target.Handle, 0x201, 1, pos);
            PostTestMessage(target.Handle, 0x202, 0, pos);
            Application.DoEvents();
        }
        using var image = new Bitmap(800, 500);
        using (var g = Graphics.FromImage(image)) { g.Clear(Color.White); }
        foreach (var (size, document) in new[] { (UiFontSize.Standard, false), (UiFontSize.ExtraLarge, true) })
        {
            using var editor = document ? new RecordingAreaForm(image, uiFontSize: size) { ShowInTaskbar = false }
                : new RecordingAreaForm(CaptureMode.Screenshot, uiFontSize: size) { Opacity = 0 };
            editor.Show();
            if (document) { editor.Size = editor.MinimumSize; }
            else
            {
                // 使用实际选区入口。预览只取工具条自身的绘制结果，不导出桌面像素。
                var area = Screen.FromControl(editor).WorkingArea;
                int PointAt(int x, int y)
                {
                    var pt = editor.PointToClient(new Point(area.Left + area.Width * x / 10, area.Top + area.Height * y / 10));
                    return pt.Y << 16 | (pt.X & 0xffff);
                }
                SendMouse(editor.Handle, 0x201, 1, PointAt(2, 2));
                SendMouse(editor.Handle, 0x202, 0, PointAt(7, 5));
            }
            Application.DoEvents();
            var bar = Field<FlowLayoutPanel>(editor, "editBar");
            var properties = Field<FlowLayoutPanel>(editor, "annotationBar");
            var canvas = Field<ScreenshotCanvas>(editor, "editing");
            var palette = Field<FlowLayoutPanel>(editor, "inkPalette");
            var colors = palette.Controls.OfType<AnnotationSwatch>().ToArray();
            var icons = Field<Dictionary<CaptureIcon, CaptureIconButton>>(editor, "iconButtons");
            var arrows = bar.Controls.OfType<CaptureIconButton>().Where(b => b.IconKind == CaptureIcon.Chevron).ToArray();
            ToolbarPopup? Current() => Field<ToolbarPopup?>(editor, "annotationMenu");
            ToolbarPopup Open(Button button)
            {
                button.PerformClick();
                Application.DoEvents();
                var menu = Current()!;
                Check(menu.Visible && menu.Trigger == button && Screen.FromControl(button).WorkingArea.Contains(menu.Bounds)
                    && !menu.Bounds.IntersectsWith(bar.RectangleToScreen(bar.ClientRectangle))
                    && menu.Items.OfType<ToolStripMenuItem>().All(i => menu.ClientRectangle.Contains(i.Bounds)),
                    $"{size} {button.AccessibleName} 菜单和全部选项可见，未盖住主工具条");
                return menu;
            }
            void Choose(ToolbarPopup menu, string title, ScreenshotTool tool)
            {
                var row = menu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == title);
                Click(menu, row.Bounds);
                Check(Current() == null && canvas.Tool == tool && properties.Visible && editor.ClientRectangle.Contains(properties.Bounds)
                    && properties.Controls.Cast<Control>().Where(c => c.Visible).All(c => properties.ClientRectangle.Contains(c.Bounds)),
                    $"单击{title}后收起菜单并完整显示对应参数");
            }
            void Preview(string name)
            {
                if (images == null) { return; }
                Control[] parts = [bar, .. properties.Visible ? new Control[] { properties } : [],
                    .. Current() is ToolbarPopup menu ? new Control[] { menu } : []];
                var rects = parts.Select(c => c.RectangleToScreen(c.ClientRectangle)).ToArray();
                var union = rects.Aggregate(Rectangle.Union);
                union.Inflate(8, 8);
                using var frame = new Bitmap(union.Width, union.Height);
                using (var g = Graphics.FromImage(frame)) { g.Clear(Color.FromArgb(235, 242, 247)); }
                for (int i = 0; i < parts.Length; i++)
                {
                    var rect = rects[i];
                    rect.Offset(-union.X, -union.Y);
                    using var part = new Bitmap(rect.Width, rect.Height);
                    parts[i].DrawToBitmap(part, parts[i].ClientRectangle);
                    using var g = Graphics.FromImage(frame);
                    g.TranslateTransform(rect.X, rect.Y);
                    if (parts[i].Region is { } region) { g.Clip = region; }
                    g.DrawImageUnscaled(part, Point.Empty);
                }
                frame.Save(Path.Combine(images, $"{name}-{size}.png"), ImageFormat.Png);
            }
            var effects = icons[CaptureIcon.Mosaic];
            effects.PerformClick();
            Check(!palette.Visible && Field<CaptureIconButton>(editor, "autoMosaic").Visible &&
                Field<CaptureIconButton>(editor, "ruleSettings").Visible, "马赛克显示一键打码和规则，不显示色板");
            Preview("brush");
            var popup = Open(arrows[1]);
            Check(popup.Items.OfType<ToolStripMenuItem>().Single(i => i.Checked).Text == "马赛克" && arrows[1].MenuOpen,
                "展开时仅勾选当前工具");
            Check(popup.Items.OfType<ToolStripMenuItem>().Count(i => i.Text is "一键打码" or "消除打码" or "打码规则…") == 3,
                "特效菜单可直接打码、消除打码或导入规则");
            Preview("effects");
            PressTestKey(arrows[1], Keys.Escape);
            Check(Current() == null && !editor.IsDisposed && canvas.Tool == ScreenshotTool.Mosaic && !arrows[1].MenuOpen,
                "Esc 只收起菜单，保留截图和已选工具");
            Open(arrows[1]);
            Click(arrows[1], arrows[1].ClientRectangle);
            Check(Current() == null, "再次点击同一箭头只收起菜单");
            Open(arrows[1]);
            Click(canvas, canvas.ClientRectangle);
            Check(Current() == null && !canvas.CanUndo, "点回画布只收起菜单，不意外落笔");
            Choose(Open(arrows[1]), "水印", ScreenshotTool.Watermark);
            Check(Field<WatermarkField>(editor, "watermarkField").TextFocused, "选中水印即可输入");
            Check(Field<WatermarkAdjustment>(editor, "watermarkSize").Left < Field<WatermarkAdjustment>(editor, "watermarkDensity").Left &&
                Field<WatermarkAdjustment>(editor, "watermarkDensity").Left < Field<WatermarkAdjustment>(editor, "watermarkAngle").Left,
                "切换后水印字号、密度和方向保持原顺序");
            Field<WatermarkField>(editor, "watermarkField").Value = "示例";
            colors[4].Focus();
            colors[4].PerformClick();
            Check(canvas.WatermarkColor == Color.DodgerBlue, "水印直接选择常用色");
            Preview("watermark");
            canvas.Undo();
            Check(colors[0].Selected && canvas.WatermarkColor.ToArgb() == Color.FromArgb(249, 59, 58).ToArgb(),
                "撤销水印改色时常用色勾选同步恢复");
            colors[0].PerformClick();
            Choose(Open(arrows[1]), "高亮", ScreenshotTool.Highlight);
            effects.PerformClick();
            Check(canvas.Tool == ScreenshotTool.Select && !properties.Visible, "重复点击主图标停止绘制");
            effects.PerformClick();
            Check(canvas.Tool == ScreenshotTool.Highlight && effects.IconKind == CaptureIcon.Highlight, "主图标继续使用上次选择");
            var mark = icons[CaptureIcon.Number];
            mark.Focus();
            PressTestKey(mark, Keys.Down);
            Check(Current()?.Visible == true, "下方向键从主图标打开菜单");
            PressTestKey(mark, Keys.Down);
            PressTestKey(mark, Keys.Enter);
            Check(canvas.Tool == ScreenshotTool.Text && Current() == null && !editor.IsDisposed, "方向键和回车选中工具，不触发复制");
            popup = Open(arrows[0]);
            Preview("marks");
            Choose(popup, "序号", ScreenshotTool.Number);
            Field<RadioButton>(editor, "numberAlphabetic").PerformClick();
            Check(canvas.NumberStyle == NumberStyle.Alphabetic && Field<RadioButton>(editor, "numberDecimal").Left <
                Field<RadioButton>(editor, "numberAlphabetic").Left, "序号切换为字母，保持数字在左、字母在右");
            Preview("numbers");
            Check(colors.Length == 9 && colors.All(c => c.Visible && c.Top == colors[0].Top && palette.ClientRectangle.Contains(c.Bounds))
                && colors[^1].AccessibleName == "调色盘" && colors.Single(c => c.Selected).AccessibleName == "红色",
                "八种颜色平铺并勾选当前颜色，调色盘在末尾");
            colors[4].PerformClick();
            Check(canvas.InkColor == Color.DodgerBlue && colors.Single(c => c.Selected) == colors[4] && Current() == null,
                "单击蓝色更新画布，不再弹出颜色菜单");
            foreach (var icon in new[] { CaptureIcon.Arrow, CaptureIcon.Pen })
            {
                icons[icon].PerformClick();
                Check(palette.Visible && colors[4].Selected && !Field<CaptureIconButton>(editor, "fillShape").Visible,
                    $"{icon} 共享色板，不显示实心开关");
                if (icon == CaptureIcon.Arrow) { Preview("arrow"); }
            }
            canvas.InkColor = Color.Brown;
            icons[CaptureIcon.Shapes].PerformClick();
            Check(colors[^1].Selected && colors.Count(c => c.Selected) == 1, "自定义色高亮调色盘");
            colors[0].PerformClick();
            var fill = Field<CaptureIconButton>(editor, "fillShape");
            var slider = Field<CaptureValueSlider>(editor, "strokeSlider");
            Check(!fill.Selected && slider.Enabled && fill.Visible && Field<FlowLayoutPanel>(editor, "shapeChoices").Right <= fill.Left &&
                (fill.Right <= slider.Parent!.Left || fill.Bottom <= slider.Parent.Top) &&
                editor.ClientRectangle.Contains(properties.Bounds) && properties.ClientRectangle.Contains(palette.Bounds),
                "形状默认空心，实心开关位于粗细之前，整组常用色在窗口内");
            Preview("outline");
            fill.PerformClick();
            Check(canvas.FillShape && fill.Selected && !slider.Enabled && canvas.StrokeWidth == 5, "实心填充不改原有线宽");
            Field<FlowLayoutPanel>(editor, "shapeChoices").Controls.OfType<Button>().Last().PerformClick();
            Check(canvas.Tool == ScreenshotTool.Ellipse && fill.Selected, "矩形和椭圆共享实心开关");
            Preview("shapes");
            fill.PerformClick();
            Check(!canvas.FillShape && slider.Enabled && slider.Value == 5, "再次点击恢复原有描边");
            Choose(Open(arrows[1]), "马赛克", ScreenshotTool.Mosaic);
            Field<RadioButton>(editor, "mosaicRectangle").PerformClick();
            Check(canvas.MosaicMode == MosaicMode.Rectangle && !Field<CaptureValueSlider>(editor, "strokeSlider").Visible,
                "框选模式隐藏无关的笔刷直径");
            Preview("rectangle");
            var erase = Field<CaptureIconButton>(editor, "eraseMosaic");
            var caption = Field<Label>(editor, "strokeCaption");
            var previous = canvas.Settings;
            Choose(Open(arrows[1]), "消除打码", ScreenshotTool.EraseRedaction);
            Check(erase.Selected && caption.Text == "暂无可消除的打码" && !slider.Visible && !palette.Visible &&
                !Field<RadioButton>(editor, "mosaicRectangle").Checked && !Field<RadioButton>(editor, "mosaicBrush").Checked,
                "没有可消除的打码时提示空状态，不激活笔刷或框选");
            Click(canvas, canvas.ClientRectangle);
            long initialVersion = canvas.ContentVersion;
            using var snapshot = canvas.RenderImage();
            canvas.Redact([new Rectangle(snapshot.Width / 2 - 30, snapshot.Height / 2 - 12, 60, 24)], initialVersion, true);
            Check(caption.Text == "单击高亮区域消除" && erase.Visible && erase.Parent!.ClientRectangle.Contains(erase.Bounds),
                "新增自动打码后提示可点击消除");
            Preview("erase");
            popup = Open(arrows[1]);
            Check(popup.Items.OfType<ToolStripMenuItem>().Single(i => i.Checked).Text == "消除打码", "菜单只勾选消除工具");
            Click(canvas, canvas.ClientRectangle);
            Check(canvas.HasErasableRedaction && Current() == null, "收起菜单时不穿透消除");
            Click(canvas, canvas.ClientRectangle);
            Check(!canvas.HasErasableRedaction && caption.Text == "暂无可消除的打码" && canvas.Settings == previous,
                "点击消除最后一处，模式及原笔刷配置不变");
            icons[CaptureIcon.Undo].PerformClick();
            Check(canvas.HasErasableRedaction && caption.Text == "单击高亮区域消除", "工具栏撤销恢复自动打码和消除提示");
            erase.PerformClick();
            Check(canvas.Tool == ScreenshotTool.Mosaic && canvas.MosaicMode == MosaicMode.Rectangle && !erase.Selected,
                "再次点击消除打码回到框选");
            erase.PerformClick();
            Field<RadioButton>(editor, "mosaicBrush").PerformClick();
            Check(canvas.Tool == ScreenshotTool.Mosaic && canvas.MosaicMode == MosaicMode.Brush && slider.Visible,
                "消除工具可直接切回手动笔刷");
            canvas.Undo();
            Click(canvas, canvas.ClientRectangle);
            erase.PerformClick();
            Check(erase.Selected && caption.Text == "单击高亮区域消除" && canvas.HasErasableRedaction, "只有手动笔刷时也能进入消除模式");
            Click(canvas, canvas.ClientRectangle);
            Check(!canvas.HasRedaction && caption.Text == "暂无可消除的打码", "消除最后一笔后恢复空状态");
            icons[CaptureIcon.Undo].PerformClick();
            Check(canvas.HasErasableRedaction && caption.Text == "单击高亮区域消除", "撤销后恢复手动笔迹和操作提示");
            erase.PerformClick();
            var share = Open(icons[CaptureIcon.Share]);
            Check(share.Items.Cast<ToolStripItem>().Select(item => item.Text).SequenceEqual(
                ["发送到微信", "发送到QQ", "发送到钉钉", "发送到飞书", "发送到企业微信"]),
                "分享菜单只保留五个客户端，没有多余操作或分隔线");
            Preview("share");
            Current()!.Close();
            Open(icons[CaptureIcon.Menu]);
            Current()!.Close();
        }
    }
}
