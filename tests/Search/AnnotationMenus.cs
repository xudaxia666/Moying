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
            var popup = Open(arrows[1]);
            Check(popup.Items.OfType<ToolStripMenuItem>().Single(i => i.Checked).Text == "马赛克" && arrows[1].MenuOpen,
                "展开时仅勾选当前工具");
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
            Preview("watermark");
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
            var swatch = Field<AnnotationSwatch>(editor, "swatch");
            popup = Open(swatch);
            var tiles = popup.Items.OfType<AnnotationMenuItem>().Where(i => i.Kind == MenuRowKind.ColorTile).ToList();
            Check(tiles.Count == 8 && tiles.GroupBy(t => t.Bounds.Top).Count(g => g.Count() == 4) == 2 &&
                tiles.Single(t => t.Checked).Text == "红色", "八种颜色分两行排列并勾选当前颜色");
            Preview("colors");
            Choose(popup, "蓝色", ScreenshotTool.Number);
            Check(canvas.InkColor == Color.DodgerBlue && swatch.Ink == canvas.InkColor, "色板与绘图颜色同步");
            icons[CaptureIcon.Shapes].PerformClick();
            Field<FlowLayoutPanel>(editor, "shapeChoices").Controls.OfType<Button>().Last().PerformClick();
            Check(canvas.Tool == ScreenshotTool.Ellipse, "带文字的形状按钮切换椭圆");
            Preview("shapes");
            Choose(Open(arrows[1]), "马赛克", ScreenshotTool.Mosaic);
            Field<RadioButton>(editor, "mosaicRectangle").PerformClick();
            Check(canvas.MosaicMode == MosaicMode.Rectangle && !Field<CaptureValueSlider>(editor, "strokeSlider").Visible,
                "框选模式隐藏无关的笔刷直径");
            Preview("rectangle");
            Open(icons[CaptureIcon.Share]);
            Preview("share");
            Current()!.Close();
            Open(icons[CaptureIcon.Menu]);
            Current()!.Close();
        }
    }
}
