using NTLauncher;

internal static partial class Program
{
    private static void WindowDetailTests(string work)
    {
        using var source = new Form
        {
            StartPosition = FormStartPosition.CenterScreen, Text = "墨影窗口测试", ShowInTaskbar = false,
            ClientSize = new Size(640, 360), BackColor = Color.AliceBlue
        };
        var panel = new Panel { Bounds = new Rectangle(55, 60, 360, 195), BackColor = Color.Wheat };
        var inner = new Panel { Bounds = new Rectangle(54, 32, 157, 93), BackColor = Color.SteelBlue };
        panel.Controls.Add(inner);
        var clipped = new Panel { Bounds = new Rectangle(280, 125, 155, 110), BackColor = Color.PaleGreen };
        panel.Controls.Add(clipped);
        panel.Controls.Add(new Panel { Bounds = new Rectangle(22, 16, 191, 106) });
        inner.BringToFront();
        // 容器套一层同尺寸的布局面板，滚轮应一次跳到下一个不同的可见边界。
        var wrapper = new Panel { Bounds = panel.Bounds };
        panel.Location = Point.Empty;
        wrapper.Controls.Add(panel);
        source.Controls.Add(wrapper);
        source.Show();
        WindowVisibility.EnsureShown(source);
        source.TopMost = true;
        var center = inner.PointToScreen(new Point(75, 46));
        var folder = Directory.CreateDirectory(Path.Combine(work, "直接双击")).FullName;
        var copies = new List<byte[]>();
        RecordingAreaForm Open(bool enabled = true, bool archive = false)
        {
            Until(() => WindowFromPoint(center) == inner.Handle, "打开截图前测试窗体被遮挡", 2000);
            DwmFlush();
            // 成图只交给测试回调和临时归档，禁止改动真实剪贴板。
            var picker = new RecordingAreaForm(CaptureMode.Screenshot,
                settings: new ScreenshotSettings { DoubleClickToFinish = enabled })
            {
                Opacity = 0, Archive = archive ? new ScreenshotArchive(folder, ArchiveGrouping.Direct) : null,
                WriteClipboard = data =>
                {
                    if (data.TryGetData("PNG", false, out MemoryStream? png)) { copies.Add(png.ToArray()); }
                }
            };
            picker.Show();
            Application.DoEvents();
            return picker;
        }
        static void Mouse(Control receiver, int message, Point screen, int buttons = 0)
        {
            var p = receiver.PointToClient(screen);
            SendMouse(receiver.Handle, message, buttons, p.Y << 16 | (p.X & 0xffff));
        }
        static void Click(Control receiver, Point point)
        {
            Mouse(receiver, 0x201, point, 1);
            Mouse(receiver, 0x202, point);
        }
        static void Shift(RecordingAreaForm picker, bool held)
        {
            var target = picker.ActiveControl ?? picker;
            PostTestMessage(target.Handle, held ? 0x100 : 0x101, (int)Keys.ShiftKey, 1);
            Application.DoEvents();
        }
        static Rectangle Preview(RecordingAreaForm picker) => Field<CaptureTarget>(picker, "hover").Bounds;
        static void Wheel(RecordingAreaForm picker, Point point, int delta, bool shift = true)
        {
            // 滚轮可能发给仍有焦点的模式按钮，坐标为屏幕坐标。
            var receiver = picker.ActiveControl ?? picker;
            PostTestMessage(receiver.Handle, 0x020a, (delta << 16) | (shift ? 4 : 0), (point.Y << 16) | (point.X & 0xffff));
            Application.DoEvents();
        }

        using (var picker = Open())
        {
            Mouse(picker, 0x200, center);
            var whole = Preview(picker);
            var parent = panel.RectangleToScreen(panel.ClientRectangle);
            var child = inner.RectangleToScreen(inner.ClientRectangle);
            Wheel(picker, center, 120, shift: false);
            Check(Preview(picker) == whole, "未按 Shift 时滚轮不改变整窗选区");
            Shift(picker, true);
            Wheel(picker, center, 120);
            Check(Preview(picker) == parent, $"Shift 上滚一格选父窗体 {parent}，实际 {Preview(picker)}");
            var help = Field<(string Text, Rectangle Bounds)>(picker, "selectionHint");
            Check(help.Text.Contains("滚轮") && help.Text.Contains("2/3") && help.Bounds.Width <= Screen.FromPoint(center).WorkingArea.Width,
                "提示显示当前层级，重合的布局面板只算一层");
            Check(Field<Size>(Field<PixelLoupe>(picker, "pixelLoupe"), "selection") == parent.Size,
                "滚动选层同步更新放大镜尺寸");
            Mouse(picker, 0x200, center + new Size(2, 1));
            Check(Preview(picker) == parent, "同一子窗体内轻微移动保留已选层级");
            Wheel(picker, center, 120);
            Check(Preview(picker) == whole, "上滚跳过同尺寸容器到整窗");
            Wheel(picker, center, 360);
            Check(Preview(picker) == whole, "最外层继续上滚不穿到其他窗口");
            Wheel(picker, center, -120);
            Check(Preview(picker) == parent, "下滚一格返回父容器");
            Wheel(picker, center, -360);
            Check(Preview(picker) == child, "最内层继续下滚不循环");
            Wheel(picker, center, 60);
            Check(Preview(picker) == child, "高精度滚轮半格不跳层");
            Wheel(picker, center, 60);
            Check(Preview(picker) == parent, "高精度滚轮累计一格选父级");
            Wheel(picker, center, 60);
            Wheel(picker, center, -120);
            Check(Preview(picker) == child, "反向滚动不受上一方向余量影响");
            Wheel(picker, center, 240);
            Check(Preview(picker) == whole, "一次收到两格上滚可以跨两层");
            Wheel(picker, center, -120);
            Shift(picker, false);
            Check(Preview(picker) == whole, "滚动后松开 Shift 恢复整窗");
            Shift(picker, true);
            Check(Preview(picker) == child, "重新按住 Shift 从最内层开始");
            Wheel(picker, center, 180);
            var other = clipped.PointToScreen(new Point(15, 12));
            var visible = Rectangle.Intersect(parent, clipped.RectangleToScreen(clipped.ClientRectangle));
            Mouse(picker, 0x200, other);
            Wheel(picker, other, 60);
            Check(Preview(picker) == visible, "移动到另一子窗体不沿用原层级和滚轮余量");
            Mouse(picker, 0x201, other, 1);
            Wheel(picker, other, 120);
            Mouse(picker, 0x202, other);
            Check(picker.Choice?.Bounds == visible, "按下左键后滚轮不再切换已锁定的目标");
        }

        using (var picker = Open(archive: true))
        {
            Mouse(picker, 0x200, center);
            var whole = Field<CaptureTarget>(picker, "hover");
            Check(whole.Window == source.Handle && whole.Bounds.Contains(source.RectangleToScreen(source.ClientRectangle)),
                "普通悬停仍然选中整窗");
            var help = Field<(string Text, Rectangle Bounds)>(picker, "selectionHint");
            Check(help.Text.Contains("按住 Shift") && help.Text.Contains("双击完成") &&
                Screen.FromPoint(center).WorkingArea.Width >= help.Bounds.Width, "截图提示展示两种快捷操作，宽度适合当前屏幕");
            Click(picker, center);
            var canvas = Field<ScreenshotCanvas>(picker, "editing");
            Check(canvas.Visible && copies.Count == 0, "第一击立即进入编辑");
            // 第一击在工作区，第二击在新画布，Windows 会给不同句柄各发一次普通按下。
            Click(canvas, center);
            Until(() => picker.IsDisposed, "直接双击没有完成截图", 1600);
            var saved = File.ReadAllBytes(Directory.GetFiles(folder, "*.png").Single());
            using var png = new Bitmap(new MemoryStream(saved));
            Check(copies.Count == 1 && copies[0].SequenceEqual(saved) && png.Size == whole.Bounds.Size,
                "自动贴合后双击直接完成，复制和归档仅一次且都与蓝框一致");
        }
        using (var picker = Open())
        {
            Mouse(picker, 0x200, center);
            var whole = Preview(picker);
            var expected = inner.RectangleToScreen(inner.ClientRectangle);
            Shift(picker, true);
            Check(Preview(picker) == expected, $"指针不动按 Shift 贴合嵌套子窗体 {expected}，实际 {Preview(picker)}");
            Shift(picker, false);
            Check(Preview(picker) == whole, "松开 Shift 立即恢复整窗");
            Shift(picker, true);
            Mouse(picker, 0x200, clipped.PointToScreen(new Point(12, 12)));
            var visible = Rectangle.Intersect(panel.RectangleToScreen(panel.ClientRectangle), clipped.RectangleToScreen(clipped.ClientRectangle));
            Check(Preview(picker) == visible, "子窗体按父级可见区域裁剪");
            Mouse(picker, 0x200, panel.PointToScreen(new Point(16, 20)));
            Check(Preview(picker) == panel.RectangleToScreen(panel.ClientRectangle), "移到父容器露出部分选择父容器");
            Mouse(picker, 0x200, center);
            Click(picker, center);
            Shift(picker, false);
            var canvas = Field<ScreenshotCanvas>(picker, "editing");
            Check(canvas.PixelSize == expected.Size, "选中后松开 Shift 不改变选区");
            Click(canvas, center);
            Until(() => picker.IsDisposed, "子窗体直接双击没有完成", 1600);
            using var image = new Bitmap(new MemoryStream(copies.Last()));
            Check(copies.Count == 2 && image.Size == expected.Size && image.GetPixel(60, 40).ToArgb() == Color.SteelBlue.ToArgb(),
                "子窗体双击完成的像素、尺寸正确");
        }
        using (var picker = Open())
        {
            Mouse(picker, 0x200, center);
            var whole = Preview(picker);
            var clientTop = source.PointToScreen(Point.Empty).Y;
            var title = new Point(whole.Left + whole.Width / 3, (whole.Top + clientTop) / 2);
            Mouse(picker, 0x200, title);
            Check(Preview(picker) == whole, "不按 Shift 在标题栏也选整窗");
            Shift(picker, true);
            var header = Preview(picker);
            Check(header.Left == whole.Left && header.Right == whole.Right && header.Top == whole.Top &&
                header.Contains(title) && Math.Abs(header.Bottom - clientTop) <= 2,
                $"Shift 贴合整条标题栏 {header}，客户区起点 {clientTop}");
            Wheel(picker, title, 120);
            Check(Preview(picker) == whole, "从标题栏上滚选整窗");
            Wheel(picker, title, -120);
            Check(Preview(picker) == header, "下滚恢复标题栏");
            Click(picker, title);
            Click(Field<ScreenshotCanvas>(picker, "editing"), title);
            Until(() => picker.IsDisposed, "标题栏直接双击没有完成", 1600);
            using var image = new Bitmap(new MemoryStream(copies.Last()));
            Check(copies.Count == 3 && image.Size == header.Size && Directory.GetFiles(folder, "*.png").Length == 1,
                "标题栏双击只复制选中范围，普通截图无自动归档");
        }
        using (var picker = Open())
        {
            Mouse(picker, 0x200, center);
            var whole = Preview(picker);
            var edge = new Point(whole.Left + 1, whole.Top + whole.Height / 2);
            Click(picker, edge);
            var canvas = Field<ScreenshotCanvas>(picker, "editing");
            var handle = Field<List<(Panel Handle, int X, int Y)>>(picker, "handles").Single(h => h.X == -1 && h.Y == 0).Handle;
            var p = handle.PointToClient(edge);
            Check(handle.ClientRectangle.Contains(p), "第一击后调整点覆盖了原点击位置");
            // 连续投递按下、松开，在按下事件里检查捕获。中途泵消息会把测试点以外的真实鼠标移动当成拖动。
            bool captured = false;
            canvas.MouseDown += (_, _) => captured = canvas.Capture && !Field<bool>(picker, "adjusting");
            var up = canvas.PointToClient(edge);
            PostTestMessage(handle.Handle, 0x201, 1, p.Y << 16 | (p.X & 0xffff));
            PostTestMessage(canvas.Handle, 0x202, 0, up.Y << 16 | (up.X & 0xffff));
            Application.DoEvents();
            Check(captured, "第二击被调整点挡住时由画布接收");
            Until(() => picker.IsDisposed, "边缘双击没有完成", 1600);
            Check(copies.Count == 4, "在窗口边缘双击也只完成一次");
        }
        using (var picker = Open(enabled: false))
        {
            Mouse(picker, 0x200, center);
            var hint = Field<(string Text, Rectangle Bounds)>(picker, "selectionHint");
            Check(hint.Text.Contains("Shift") && !hint.Text.Contains("双击完成"), "关闭双击时隐藏对应提示");
            Click(picker, center);
            Click(Field<ScreenshotCanvas>(picker, "editing"), center);
            Check(picker.Enabled && !picker.IsDisposed && copies.Count == 4, "关闭双击开关时自动选区仍留在编辑状态");
        }
        using (var picker = Open())
        {
            Click(picker, center);
            var canvas = Field<ScreenshotCanvas>(picker, "editing");
            Click(canvas, center + new Size(42, 0));
            Check(picker.Enabled && !picker.IsDisposed && copies.Count == 4, "不同位置的两次单击不会直接完成");
        }
        using (var picker = Open())
        {
            Click(picker, center);
            var canvas = Field<ScreenshotCanvas>(picker, "editing");
            Thread.Sleep(SystemInformation.DoubleClickTime + 30);
            Click(canvas, center);
            Check(picker.Enabled && !picker.IsDisposed && copies.Count == 4, "超出系统双击间隔后单击不会完成");
        }
        using (var picker = Open())
        {
            Click(picker, center);
            var canvas = Field<ScreenshotCanvas>(picker, "editing");
            var original = canvas.Location;
            var offset = new Size(22, 17);
            Mouse(canvas, 0x201, center, 1);
            Mouse(canvas, 0x200, center + offset, 1);
            Mouse(picker, 0x202, center + offset);
            Check(!picker.IsDisposed && canvas.Location == original + offset && copies.Count == 4,
                $"第二击拖动仍然移动选区，预期 {original + offset}，实际 {canvas.Location}，输出次数 {copies.Count}");
        }
        using (var picker = Open())
        {
            var parent = panel.RectangleToScreen(panel.ClientRectangle);
            Mouse(picker, 0x200, center);
            Shift(picker, true);
            Wheel(picker, center, 120);
            Click(picker, center);
            var canvas = Field<ScreenshotCanvas>(picker, "editing");
            Wheel(picker, center, -120);
            Check(picker.Choice?.Bounds == parent && canvas.PixelSize == parent.Size, "单击后保持所选父级，编辑期间不切换层级");
            Click(canvas, center);
            Until(() => picker.IsDisposed, "选中父级后双击未完成", 1600);
            using var png = new Bitmap(new MemoryStream(copies.Last()));
            Check(copies.Count == 5 && png.Size == parent.Size && png.GetPixel(9, 9).ToArgb() == Color.Wheat.ToArgb() &&
                png.GetPixel(center.X - parent.X, center.Y - parent.Y).ToArgb() == Color.SteelBlue.ToArgb(),
                "滚轮选父级后双击只完成一次，成图包含父容器及内部控件");
        }
        using (var picker = Open())
        {
            var map = Field<CaptureWindows>(picker, "windows");
            var frozen = inner.RectangleToScreen(inner.ClientRectangle);
            inner.Hide();
            Check(map.At(center, CaptureMode.Screenshot, true)?.Bounds == frozen, "细选使用截图时的子窗体层级和位置");
            Check(map.At(center, CaptureMode.Recording, true) == map.At(center, CaptureMode.Recording) &&
                map.At(center, CaptureMode.Long, true) == map.At(center, CaptureMode.Long), "Shift 细选不影响录屏和长截图");
            Mouse(picker, 0x200, center);
            Shift(picker, true);
            Mouse(picker, 0x201, center, 1);
            Shift(picker, false);
            Mouse(picker, 0x202, center);
            Check(picker.Choice?.Bounds == frozen, "先松开 Shift 再松鼠标也保留按下时的蓝框");
        }
    }
}
