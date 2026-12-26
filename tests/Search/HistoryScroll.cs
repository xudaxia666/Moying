using System.Diagnostics;
using NTLauncher;
using NTLauncher.History;

internal static partial class Program
{
    private sealed class FrameProbe(HistoryForm popup) : NativeWindow
    {
        internal readonly List<(double Time, int Offset, int Day, double Paint)> Frames = [];
        private readonly Stopwatch clock = Stopwatch.StartNew();
        protected override void WndProc(ref Message m)
        {
            if (m.Msg != 0x000F || popup.IsDisposed) { base.WndProc(ref m); return; }
            double start = clock.Elapsed.TotalMilliseconds;
            base.WndProc(ref m);
            double took = clock.Elapsed.TotalMilliseconds - start;
            int offset = Field<int>(popup, "offset");
            int day = (int)typeof(HistoryForm).GetProperty("ActiveDay", Hidden)!.GetValue(popup)!;
            if (Frames.Count == 0 || Frames[^1].Offset != offset) { Frames.Add((start, offset, day, took)); }
        }
    }

    // 只用程序自带的图片在隔离目录构造跨天长列表，分别观察连续滚轮下的移动帧和绘制开销。
    private static void HistoryScroll(string work, string? images = null)
    {
        var folder = Directory.CreateDirectory(Path.Combine(work, "多天滚动")).FullName;
        using var content = typeof(Form1).Assembly.GetManifestResourceStream("NTLauncher.Resources.InkHome.png")!;
        using var data = new MemoryStream();
        content.CopyTo(data);
        byte[] bytes = data.ToArray();
        for (int d = 0; d < 48; d++)
        {
            string date = DateTime.Today.AddDays(-d).AddYears(d >= 24 ? -1 : 0).ToString("yyyy-MM-dd");
            string dir = Directory.CreateDirectory(Path.Combine(folder, date)).FullName;
            for (int i = 0; i <= d % 3; i++) { File.WriteAllBytes(Path.Combine(dir, $"墨影-{date} 14-00-{i:D2}.png"), bytes); }
        }
        foreach (var layout in Enum.GetValues<HistoryLayout>())
        {
            using var popup = new HistoryForm(folder, UiFontSize.Standard, layout);
            popup.Show();
            Until(() => Field<List<HistoryDay>>(popup, "days").Count == 48 && !Field<bool>(popup, "pumping"), "首屏超时");
            var probe = new FrameProbe(popup);
            probe.AssignHandle(popup.Handle);
            try
            {
                var wheel = typeof(HistoryForm).GetMethod("OnMouseWheel", Hidden)!;
                var scroll = Stopwatch.StartNew();
                int ticks = 0;
                while (ticks < 100)
                {
                    if (popup.IsDisposed) { throw new InvalidOperationException("测试浮窗已失焦关闭，未能完成滚动采样。"); }
                    if (scroll.ElapsedMilliseconds >= ticks * 26)
                    {
                        wheel.Invoke(popup, [new MouseEventArgs(MouseButtons.None, 0, P(110), P(130), -120)]);
                        ticks++;
                    }
                    Application.DoEvents();
                    // 与真实消息循环一样在合成帧消息到达时立即唤醒，避免系统时钟粒度引入 15ms 的固定阻塞。
                    MsgWaitForMultipleObjectsEx(0, 0, 2, 0x04ff, 4);
                }
                Until(() => !Field<bool>(popup, "scrolling") && !Field<bool>(popup, "pumping"), "滚动未停止");
                var frames = probe.Frames;
                var gaps = frames.Zip(frames.Skip(1), (a,b) => b.Time - a.Time).Order().ToArray();
                var cost = frames.Select(f => f.Paint).Order().ToArray();
                Check(frames.Count > 1 && frames[^1].Day > 15, "滚动跨越多个日期");
                Console.WriteLine($"{layout} 移动帧={frames.Count} 跨天={frames[^1].Day} 帧间隔中位={gaps[gaps.Length / 2]:F1}ms P95={gaps[(int)(gaps.Length * .95)]:F1}ms 最大={gaps[^1]:F1}ms >25ms={gaps.Count(n => n > 25)} 绘制P95={cost[(int)(cost.Length * .95)]:F1}ms");
                Check(frames.Zip(frames.Skip(1), (a,b) => b.Day >= a.Day && b.Offset >= a.Offset).All(ok => ok), "连续向前滚动时日期和列表不倒跳");
                var days = Field<List<HistoryDay>>(popup, "days");
                int Active() => (int)typeof(HistoryForm).GetProperty("ActiveDay", Hidden)!.GetValue(popup)!;
                int P(int n) => popup.LogicalToDeviceUnits(n);
                bool horizontal = layout == HistoryLayout.Horizontal;
                int step = P(horizontal ? 66 : 39);
                int length = (horizontal ? popup.Width - P(12) : popup.Height - P(63)) / step;
                void ClickDate(int slot, int expected)
                {
                    popup.Refresh();
                    int pos = P(6) + step / 2 + step * slot;
                    int point = horizontal ? (P(74) << 16) | pos : ((P(56) + pos) << 16) | P(36);
                    SendMouse(popup.Handle, 0x201, 1, point);
                    // 鼠标按住期间允许下一帧返回，检查已停止的滚动不会吞掉点击。
                    Thread.Sleep(26);
                    Application.DoEvents();
                    SendMouse(popup.Handle, 0x202, 0, point);
                    Until(() => !Field<bool>(popup, "pumping") && !Field<bool>(popup, "scrolling"), "等待日期跳转");
                    Check(Active() == expected && Field<int>(popup, "offset") == days[expected].Top &&
                        days[expected].Items?.Count > 0, $"{layout} 日期点击后首图对齐第 {expected + 1} 天");
                }
                typeof(HistoryForm).GetMethod("Jump", Hidden)!.Invoke(popup, [days.Count - 3]);
                Until(() => !Field<bool>(popup, "pumping"), "等待靠近列表末尾");
                ClickDate(length - 1, days.Count - 1);
                ClickDate(length - 2, days.Count - 2);
                ClickDate(0, 0);
                wheel.Invoke(popup, [new MouseEventArgs(MouseButtons.None, 0, P(90), P(130), -360)]);
                ClickDate(2, 2);
            }
            finally { probe.ReleaseHandle(); }
        }
        TestDateRail(work, images);
    }

    private static void TestDateRail(string work, string? images)
    {
        var folder = Directory.CreateDirectory(Path.Combine(work, "独立日期轴")).FullName;
        using var sample = typeof(Form1).Assembly.GetManifestResourceStream("NTLauncher.Resources.InkHome.png")!;
        using var image = new Bitmap(sample);
        var store = new ScreenshotArchive(folder);
        for (int i = 0; i < 50; i++) { store.Save(image, DateTime.Today.AddDays(-i * 14).AddHours(12)); }
        foreach (var layout in Enum.GetValues<HistoryLayout>())
        {
            using var popup = new HistoryForm(folder, UiFontSize.Standard, layout);
            popup.Show();
            bool horizontal = layout == HistoryLayout.Horizontal;
            int P(int n) => popup.LogicalToDeviceUnits(n);
            int Offset() => Field<int>(popup, "offset");
            int Active() => (int)typeof(HistoryForm).GetProperty("ActiveDay", Hidden)!.GetValue(popup)!;
            double Start() => (double)typeof(HistoryForm).GetProperty("DateStart", Hidden)!.GetValue(popup)!;
            void Settle()
            {
                Until(() => !Field<bool>(popup, "scrolling") && !Field<bool>(popup, "pumping"), "等待日期滚动完成");
                popup.Refresh();
            }
            void Wheel(int delta, bool rail = true)
            {
                int x = rail && !horizontal ? 34 : 140, y = rail && horizontal ? 75 : 150;
                // WM_MOUSEWHEEL 使用屏幕坐标，覆盖缩放后的真实区域判断，不移动系统鼠标。
                var point = popup.PointToScreen(new Point(P(x), P(y)));
                SendMouse(popup.Handle, 0x20A, delta << 16, (point.Y << 16) | (point.X & 0xffff));
            }
            void Click(int slot)
            {
                int step = P(horizontal ? 66 : 39);
                int pos = P(6) + step / 2 + step * slot;
                int point = horizontal ? (P(74) << 16) | pos : ((P(56) + pos) << 16) | P(36);
                SendMouse(popup.Handle, 0x201, 1, point);
                SendMouse(popup.Handle, 0x202, 0, point);
                Settle();
            }
            Until(() => Field<List<HistoryDay>>(popup, "days").Count == 50, "等待打开跨年时间轴");
            Settle();
            var days = Field<List<HistoryDay>>(popup, "days");
            int loaded = days.Count(d => d.Items != null);
            Wheel(-120);
            Settle();
            Check(Start() == 3 && Offset() == 0 && Active() == 0, $"{layout} 日期区滚动只移动日期");
            Wheel(-2400);
            Settle();
            int slots = (int)typeof(HistoryForm).GetProperty("DateSlots", Hidden)!.GetValue(popup)!;
            Check(Start() == days.Count - slots && days.Count(d => d.Items != null) == loaded &&
                days[^1].Items == null && Active() == 0 && Offset() == 0, $"{layout} 滚至最早日期不加载远期图片");
            SaveImage(popup, images, $"rail-{layout}");
            Wheel(-120);
            Settle();
            Check(Offset() == 0, $"{layout} 日期边界的滚轮不穿透到图片");
            Click(slots - 1);
            Check(Active() == 49 && Offset() == days[^1].Top && days[^1].Items?.Count == 1, $"{layout} 点击日期才加载并定位首图");
            SaveImage(popup, images, $"rail-picked-{layout}");
            Click(slots - 2);
            Check(Active() == 48 && Offset() == days[^2].Top, $"{layout} 可直接点相邻日期");
            Wheel(480);
            Settle();
            Check(Active() == 48 && Offset() == days[^2].Top && Start() < 36, $"{layout} 反向浏览日期不改变图片");
            Click(0);
            Check(Active() == 0 && Offset() == 0 && Start() == 0, $"{layout} 固定今天入口同步归位");
            Wheel(-960);
            Settle();
            Wheel(-480, false);
            Settle();
            Check(Active() == 2 && Start() == 0, $"{layout} 图片区滚动自动恢复跟随和高亮");
            Wheel(-720, false);
            int anchor = Offset();
            Wheel(-240);
            Settle();
            Check(Offset() == anchor, $"{layout} 进入日期浏览时停止图片惯性");
        }
    }
}
