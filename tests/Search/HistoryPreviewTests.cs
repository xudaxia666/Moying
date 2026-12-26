using System.Diagnostics;
using System.Runtime.InteropServices;
using NTLauncher;
using NTLauncher.History;

internal static partial class Program
{
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetPreviewWindowStyle(nint window, int index);

    // 仅过滤当前测试线程中两个样本窗口排队的真实移动事件。捕获鼠标时 Windows 会合成它们，
    // 与同步发送到测试窗口的拖动和移入、移出事件位置不同，不能让它们串入模拟手势。
    private sealed class PreviewInputScope : IMessageFilter, IDisposable
    {
        private readonly HistoryForm popup;
        public PreviewInputScope(HistoryForm popup)
        {
            this.popup = popup;
            Application.AddMessageFilter(this);
        }
        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg is not (0x0200 or 0x02a3)) { return false; }
            return Control.FromHandle(m.HWnd) is Form form && (form == popup || form.Owner == popup);
        }
        public void Dispose() => Application.RemoveMessageFilter(this);
    }

    private static void HistoryPreviewTests(string work, string? images)
    {
        TestPreviewPosition();
        using var stream = typeof(Form1).Assembly.GetManifestResourceStream("NTLauncher.Resources.InkHome.png")!;
        using var wide = new Bitmap(stream);
        using var portrait = new Bitmap(480, 1050);
        using (var g = Graphics.FromImage(portrait)) { g.Clear(Color.DarkSlateBlue); }
        foreach (var layout in Enum.GetValues<HistoryLayout>())
        {
            bool horizontal = layout == HistoryLayout.Horizontal;
            var folder = Directory.CreateDirectory(Path.Combine(work, $"大图{layout}")).FullName;
            var store = new ScreenshotArchive(folder);
            DateTime time = DateTime.Today.AddHours(12);
            store.Save(wide, time);
            store.Save(portrait, time.AddMinutes(-1));
            store.Save(wide, time.AddMinutes(-2));
            store.Save(wide, time.AddDays(-1));
            int stepPercent = 8;
            using var popup = new HistoryForm(folder, UiFontSize.Standard, layout) { ReadZoomStep = () => stepPercent };
            using var input = new PreviewInputScope(popup);
            popup.Show();
            Until(() => !Field<bool>(popup, "pumping") && Field<List<HistoryDay>>(popup, "days").Count == 2, "等待预览样本");
            Form? Current() => Field<Form?>(popup, "preview");
            void Pump(int ms)
            {
                var watch = Stopwatch.StartNew();
                Until(() => watch.ElapsedMilliseconds >= ms, "等待预览");
                if (popup.IsDisposed) { throw new InvalidOperationException("历史窗口已关闭"); }
            }
            // 不移动用户的真实鼠标。长时间停留采用窗口事件，避免系统按真实光标位置合成提前离开的消息。
            void Move(int x, int y)
            {
                var args = new MouseEventArgs(MouseButtons.None, 0, popup.LogicalToDeviceUnits(x), popup.LogicalToDeviceUnits(y), 0);
                typeof(HistoryForm).GetMethod("OnMouseMove", Hidden)!.Invoke(popup, [args]);
                popup.Refresh();
            }
            void First() => Move(150, 132);
            void Second() => Move(horizontal ? 300 : 150, horizontal ? 132 : 245);
            void Leave() => typeof(HistoryForm).GetMethod("OnMouseLeave", Hidden)!.Invoke(popup, [EventArgs.Empty]);
            Form WaitPreview()
            {
                Until(() => Current() is { Visible: true } form && IsWindowVisible(form.Handle), $"{layout} 停留后未打开大图", 3000);
                return Current()!;
            }

            Leave();
            First();
            Pump(120);
            Check(Current() == null, $"{layout} 短暂经过不会立即读大图");
            Leave();
            Pump(430);
            Check(Current() == null, $"{layout} 提前移开不会迟到弹出");
            // 定时器已到期但后台位图还未交给窗口时移开，过期结果也不得重新显示。
            First();
            typeof(HistoryForm).GetMethod("PreviewReady", Hidden)!.Invoke(popup, [null, EventArgs.Empty]);
            Leave();
            Until(() => !Field<bool>(popup, "previewLoading"), "等待预览请求结束");
            Check(Current() == null, $"{layout} 已移开的图片不能重新弹出");
            var focused = GetForegroundWindow();
            var watch = Stopwatch.StartNew();
            First();
            var preview = WaitPreview();
            Check(Field<ImageZoom>(preview, "zoomHint").Text == "", $"{layout} 初始预览无倍率遮挡");
            Console.WriteLine($"{layout} DPI={popup.DeviceDpi}，停留至预览 {watch.ElapsedMilliseconds} ms");
            var workArea = Screen.FromControl(popup).WorkingArea;
            Check(watch.ElapsedMilliseconds >= 350 && preview.Width > popup.LogicalToDeviceUnits(220) &&
                workArea.Contains(preview.Bounds) && !popup.Bounds.IntersectsWith(preview.Bounds) &&
                preview.Width > preview.Height && preview.Owner == popup && !preview.ShowInTaskbar &&
                (GetPreviewWindowStyle(preview.Handle, -20) & 0x08000008) == 0x08000008,
                $"{layout} 大图在工作区内、无重叠且保持横图方向");
            Check(focused == GetForegroundWindow() && !preview.ContainsFocus && popup.Visible, $"{layout} 预览不取走历史窗口焦点");
            Check(Field<Bitmap>(preview, "image").Width > popup.LogicalToDeviceUnits(220), $"{layout} 从原文件解码大图");
            SavePreviewPair(popup, preview, images, $"large-{layout}");
            Move(136, 136);
            Check(Current() == preview && !preview.IsDisposed, $"{layout} 同一图片内移动不闪烁");
            stepPercent = 12;
            var testPoint = preview.PointToScreen(new Point(preview.Width / 2, preview.Height / 2));
            void TestStep(int direction)
            {
                SendMouse(preview.Handle, 0x20a, direction * 120 << 16, (testPoint.Y << 16) | (testPoint.X & 0xffff));
                Until(() => !Field<ImageZoom>(preview, "zoomHint").Moving, "等待自定义速度预览完成");
            }
            TestStep(1);
            var indicator = Field<ImageZoom>(preview, "zoomHint");
            Check(!popup.IsDisposed && Current() == preview && indicator.Text == "112%" && Math.Abs(indicator.Target - 1.12) < .00001,
                $"{layout} 已打开的大图预览实时读取 12% 新速度，目标 {indicator.Target}，显示 {indicator.Text}，窗口有效 {Current() == preview}");
            TestStep(-1);
            Check(Field<double>(preview, "zoom") == 1, $"{layout} 自定义速度正反一格恢复原倍率");
            stepPercent = 8;
            // 缩略图到大图需要经过列表边距和窗外空隙，横向还可能经过标题栏。
            Move(horizontal ? 150 : 294, horizontal ? 38 : 132);
            Pump(65);
            Leave();
            Pump(75);
            Check(Current() == preview && !preview.IsDisposed, $"{layout} 跨窗期间大图未提前消失");
            PreviewEvent(preview, "OnMouseEnter");
            Pump(330);
            Check(Current() == preview && !preview.IsDisposed, $"{layout} 停留在大图上保持显示");
            TestPanZoom(popup, preview, wide.Size, layout, images, Pump);
            double previousZoom = Field<double>(preview, "zoom");
            PointF previousOffset = Field<PointF>(preview, "offset");
            PreviewEvent(preview, "OnMouseLeave");
            Pump(80);
            First();
            Pump(430);
            Check(Current() == preview && Field<double>(preview, "zoom") == previousZoom &&
                Field<PointF>(preview, "offset") == previousOffset, $"{layout} 返回原缩略图保留倍率和位置");
            Second();
            Until(() => preview.IsDisposed, "切换缩略图后旧预览未释放");
            var next = WaitPreview();
            Check(Field<double>(next, "zoom") == 1 && Field<PointF>(next, "offset").IsEmpty, $"{layout} 新图恢复适屏");
            var decoded = Field<Bitmap>(next, "image");
            Check(next.Height > next.Width && decoded.Height > popup.LogicalToDeviceUnits(240) &&
                decoded.GetPixel(decoded.Width / 2, decoded.Height / 2).ToArgb() == Color.DarkSlateBlue.ToArgb(),
                $"{layout} 切换为竖图且像素来自新的文件");
            Leave();
            PreviewEvent(next, "OnMouseEnter");
            SendMouse(next.Handle, 0x201, 1, (next.Height / 2 << 16) | (next.Width / 2));
            PreviewEvent(next, "OnMouseLeave");
            SendMouse(next.Handle, 0x202, 0, -1);
            Until(() => Current() == null && next.IsDisposed, "鼠标离开两处后未释放预览", 1000);
            Check(!popup.IsDisposed && popup.Visible, $"{layout} 拖出两处并松手只收起大图");
            First();
            var returning = WaitPreview();
            Leave();
            PreviewEvent(returning, "OnMouseEnter");
            PreviewEvent(returning, "OnMouseLeave");
            Until(() => Current() == null && returning.IsDisposed, "离开大图后未释放预览", 1000);
            Check(popup.Visible, $"{layout} 不拖动时离开两处也自动收起大图");
            string file = Field<List<HistoryDay>>(popup, "days")[0].Items![1].Path;
            using (var original = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Check(original.Length > 0, $"{layout} 关闭预览后原图未被锁定");
            }
            First();
            Pump(150);
            Move(horizontal ? 183 : 276, horizontal ? 119 : 83);
            Pump(460);
            Check(Current() == null, $"{layout} 停留在操作按钮上不弹大图");
            First();
            preview = WaitPreview();
            var point = popup.PointToScreen(new Point(popup.LogicalToDeviceUnits(150), popup.LogicalToDeviceUnits(132)));
            SendMouse(popup.Handle, 0x20a, -120 << 16, (point.Y << 16) | (point.X & 0xffff));
            Check(preview.IsDisposed && Current() == null, $"{layout} 开始滚动即关闭预览");
            Leave();
            Until(() => !Field<bool>(popup, "scrolling"), "等待滚动结束");
            First();
            preview = WaitPreview();
            popup.Close();
            Check(preview.IsDisposed && popup.IsDisposed, $"{layout} 关闭历史窗口不残留预览");
        }
    }

    private static void PreviewEvent(Form form, string method) =>
        form.GetType().GetMethod(method, Hidden)!.Invoke(form, [EventArgs.Empty]);

    private static void TestPanZoom(HistoryForm popup, Form preview, Size original, HistoryLayout layout, string? images, Action<int> pump)
    {
        int initial = Field<int>(popup, "offset");
        int pad = Field<int>(preview, "padding");
        var view = Rectangle.Inflate(preview.ClientRectangle, -pad, -pad);
        var at = new Point(view.Left + view.Width * 2 / 3, view.Top + view.Height / 2);
        int Pack(Point pt) => (pt.Y << 16) | (pt.X & 0xffff);
        void Wheel(Form receiver, int steps)
        {
            SendMouse(receiver.Handle, 0x20a, steps * 120 << 16, Pack(preview.PointToScreen(at)));
            Until(() => !Field<ImageZoom>(preview, "zoomHint").Moving, "等待预览平滑缩放");
        }
        double Zoom() => Field<double>(preview, "zoom");
        PointF Offset() => Field<PointF>(preview, "offset");
        string Hint() => Field<ImageZoom>(preview, "zoomHint").Text;
        void DoubleClick()
        {
            SendMouse(preview.Handle, 0x201, 1, Pack(at));
            SendMouse(preview.Handle, 0x202, 0, Pack(at));
            SendMouse(preview.Handle, 0x203, 1, Pack(at));
            SendMouse(preview.Handle, 0x202, 0, Pack(at));
        }
        Wheel(preview, 3);
        Until(() => !Field<bool>(preview, "readingOriginal"), "等待原始像素");
        Check(Zoom() > 1 && Math.Abs((at.X - view.Left - Offset().X) / Zoom() - (at.X - view.Left)) < .01 &&
            Math.Abs((at.Y - view.Top - Offset().Y) / Zoom() - (at.Y - view.Top)) < .01 &&
            Field<Bitmap>(preview, "image").Size == original, $"{layout} 以指针为中心放大并加载原图");
        Check(Hint() == "126%", $"{layout} 按初始适屏大小显示倍率");
        pump(600);
        var oldZoom = Zoom();
        Wheel(popup, 1);
        Check(Zoom() > oldZoom && Field<int>(popup, "offset") == initial && !Field<bool>(popup, "scrolling"),
            $"{layout} 滚轮发给历史窗时仍只缩放大图");
        pump(520);
        Check(Hint() == "136%", $"{layout} 连续缩放更新百分比并重新计时");
        var focus = GetForegroundWindow();
        var origin = Offset();
        Check(SendMouse(preview.Handle, 0x21, popup.Handle, 0x02010001) == 3, $"{layout} 左键不激活预览");
        SendMouse(preview.Handle, 0x201, 1, Pack(at));
        SendMouse(preview.Handle, 0x200, 1, Pack(new Point(at.X + 55, at.Y - 32)));
        Check(preview.Capture && Math.Abs(Offset().X - origin.X - 55) < .1 &&
            Math.Abs(Offset().Y - origin.Y + 32) < .1, $"{layout} 左键拖动跟随指针");
        SendMouse(preview.Handle, 0x202, 0, Pack(new Point(at.X + 55, at.Y - 32)));
        Check(!preview.Capture && !popup.IsDisposed && focus == GetForegroundWindow(), $"{layout} 松开鼠标结束拖动，历史窗保留焦点");
        SavePreviewPair(popup, preview, images, $"zoom-{layout}");
        SendMouse(preview.Handle, 0x201, 1, Pack(at));
        SendMouse(preview.Handle, 0x200, 1, Pack(new Point(-5000, -5000)));
        PreviewEvent(preview, "OnMouseLeave");
        // 立即检查模拟拖动终点，之后系统可能通过鼠标捕获投递新的真实位置。
        double keep = preview.LogicalToDeviceUnits(28);
        Check(Math.Abs(Offset().X + view.Width * Zoom() - keep) < .1 &&
            Math.Abs(Offset().Y + view.Height * Zoom() - keep) < .1, $"{layout} 自由拖动到边缘保留可抓取区域");
        pump(320);
        Check(!preview.IsDisposed && preview.Capture && Offset().X <= view.Width - keep && Offset().Y <= view.Height - keep &&
            Offset().X >= keep - view.Width * Zoom() - .1 && Offset().Y >= keep - view.Height * Zoom() - .1,
            $"{layout} 按住拖出边界时保留预览且图片仍可见");
        PreviewEvent(preview, "OnMouseEnter");
        SendMouse(preview.Handle, 0x202, 0, Pack(at));
        Wheel(preview, -4);
        Check(Zoom() == 1 && Offset().IsEmpty, $"{layout} 缩回适屏后居中");
        Wheel(preview, -2);
        Check(Zoom() < 1 && Hint() == "86%", $"{layout} 缩小后显示正确百分比");
        origin = Offset();
        SendMouse(preview.Handle, 0x201, 1, Pack(at));
        SendMouse(preview.Handle, 0x200, 1, Pack(new Point(at.X - 33, at.Y + 18)));
        SendMouse(preview.Handle, 0x202, 0, Pack(new Point(at.X - 33, at.Y + 18)));
        Check(Math.Abs(Offset().X - origin.X + 33) < .1 && Math.Abs(Offset().Y - origin.Y - 18) < .1,
            $"{layout} 缩小后也可按住左键自由拖动");
        DoubleClick();
        Check(Zoom() == 1 && Offset().IsEmpty && !preview.Capture && Hint() == "100%",
            $"{layout} 缩小平移后双击左键复原并居中");
        Wheel(preview, 1);
        SendMouse(preview.Handle, 0x201, 1, Pack(at));
        var moved = new Point(at.X + view.Width / 3, at.Y + view.Height / 4);
        SendMouse(preview.Handle, 0x200, 1, Pack(moved));
        SendMouse(preview.Handle, 0x202, 0, Pack(moved));
        Check(Offset().X > 0 && Offset().Y > 0, $"{layout} 放大后能将图像边角拖入框内");
        SavePreviewPair(popup, preview, images, $"pan-{layout}");
        DoubleClick();
        Check(Zoom() == 1 && Offset().IsEmpty && Hint() == "100%" && !preview.Capture,
            $"{layout} 放大平移后双击左键复原并居中");
        SendMouse(preview.Handle, 0x20a, 360 << 16, Pack(preview.PointToScreen(at)));
        if (SystemInformation.IsMenuAnimationEnabled)
        {
            Check(Zoom() > 1 && Zoom() < 1.08 && Field<ImageZoom>(preview, "zoomHint").Moving,
                $"{layout} 预览第一帧立即变化但不跳到最终倍率");
        }
        DoubleClick();
        pump(250);
        Check(Zoom() == 1 && Offset().IsEmpty && !Field<ImageZoom>(preview, "zoomHint").Moving,
            $"{layout} 缩放途中双击立即复原，旧动画不会回弹");
        Wheel(preview, 3);
        pump(1170);
        Check(Hint() == "" && Zoom() > 1 && preview.Visible, $"{layout} 停止缩放后只隐藏倍率提示");
    }

    private static void TestPreviewPosition()
    {
        int count = 0;
        foreach (var work in new[] { new Rectangle(0, 0, 1366, 728), new Rectangle(-1920, -160, 1920, 1040),
            new Rectangle(0, 0, 3200, 1920) })
        foreach (int dpi in new[] { 96, 144, 192 })
        foreach (bool horizontal in new[] { true, false })
        foreach (var image in new[] { new Size(1920, 1080), new Size(360, 1440), new Size(90, 48) })
        {
            int w = Math.Min(work.Width - 16, (horizontal ? 610 : 308) * dpi / 96);
            int h = Math.Min(work.Height - 24, (horizontal ? 232 : 506) * dpi / 96);
            foreach (int x in new[] { work.Left, work.Right - w, work.Left + (work.Width - w) / 2 })
            foreach (int y in new[] { work.Top, work.Bottom - h, work.Top + (work.Height - h) / 2 })
            {
                var box = new Rectangle(x, y, w, h);
                var preview = HistoryForm.PreviewBounds(work, box, new Rectangle(x + 20, y + 10, 100, 80), image, horizontal, dpi);
                if (preview.IsEmpty || !work.Contains(preview) || preview.IntersectsWith(box))
                {
                    throw new Exception($"预览位置异常，工作区 {work}，历史窗 {box}，预览 {preview}");
                }
                count++;
            }
        }
        Check(count == 486, "486 种窗口、缩放和图片比例组合均在屏幕内且不遮挡历史窗");
    }

    private static void SavePreviewPair(Form owner, Form preview, string? dir, string name)
    {
        if (dir == null) { return; }
        // 从两个测试窗各自绘制，避免采集用户桌面和真实截图。
        var bounds = Rectangle.Inflate(Rectangle.Union(owner.Bounds, preview.Bounds), 12, 12);
        using var output = new Bitmap(bounds.Width, bounds.Height);
        using (var g = Graphics.FromImage(output)) { g.Clear(Color.FromArgb(228, 234, 240)); }
        foreach (var form in new[] { owner, preview })
        {
            form.DrawToBitmap(output, new Rectangle(form.Left - bounds.Left, form.Top - bounds.Top, form.Width, form.Height));
        }
        output.Save(Path.Combine(dir, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
    }
}
