using System.Diagnostics;
using NTLauncher;
using NTLauncher.Search;

internal static partial class Program
{
    private static void PinZoomTests(string work, string? images)
    {
        string config = Path.Combine(work, "config.ini");
        File.WriteAllText(config, "[General]\r\nEnableHotKey=false\r\n[Recording]\r\nFolder=" + work + "\r\n");
        var file = new SettingsFile(config);
        Check(!file.Read().PinnedZoomEnabled, "旧配置默认关闭桌面贴图缩放");
        Check(file.Read().ZoomStepPercent == 8, "旧配置默认每格缩放 8%");
        var invalid = Path.Combine(work, "invalid.ini");
        foreach (string value in new[] { "0", "-1", "31", "8.5", "abc", "123456789123" })
        {
            File.WriteAllText(invalid, $"[Screenshot]\r\nZoomStepPercent={value}\r\n");
            Check(new SettingsFile(invalid).Read().ZoomStepPercent == 8, $"无效缩放值 {value} 回退到 8%");
        }
        using var home = new Form1(true, new SearchSession(new SearchStorage(Path.Combine(work, "pin-index")), () => []));
        _ = home.Handle;
        home.Show();
        Application.DoEvents();
        var settings = Field<GeneralSettingsPage>(home, "settings");
        var toggle = Field<LauncherSwitch>(settings, "pinnedZoom");
        var step = Field<CaptureValueSlider>(settings, "zoomStep");
        var reset = Field<LauncherButton>(settings, "resetZoomStep");
        var commit = Field<Button>(settings, "commit");
        var pins = Field<HashSet<PinnedCaptureForm>>(home, "pinned");
        using var stream = typeof(Form1).Assembly.GetManifestResourceStream("NTLauncher.Resources.InkHome.png")!;
        using var sample = new Bitmap(stream);
        var workArea = Screen.FromPoint(Control.MousePosition).WorkingArea;
        int P(int n) => home.LogicalToDeviceUnits(n);
        var initial = new Rectangle(workArea.Left + P(80), workArea.Top + P(70), P(420), P(160));
        PinnedCaptureForm Create(Rectangle bounds)
        {
            var previous = pins.ToArray();
            typeof(Form1).GetMethod("CompleteScreenshotAction", Hidden)!.Invoke(home, [ImageAction.Pin, bounds, sample, null, (Action)(() => { }), null]);
            var pin = pins.Except(previous).Single();
            pin.Opacity = 0;
            return pin;
        }
        void Settings()
        {
            home.ShowPage(true);
            settings.ShowArchiveSettings();
            Application.DoEvents();
        }
        int Pack(Point p) => (p.Y << 16) | (p.X & 0xffff);
        string Badge(PinnedCaptureForm pin) => Field<ImageZoom>(pin, "zoomHint").Text;
        Point Anchor(PinnedCaptureForm pin) => new(pin.Width / 3, pin.Height / 2);
        void Wheel(PinnedCaptureForm pin, int count)
        {
            SendMouse(pin.Handle, 0x20a, (120 * count) << 16, Pack(pin.PointToScreen(Anchor(pin))));
            Until(() => !Field<ImageZoom>(pin, "zoomHint").Moving, "等待整窗缩放结束");
        }
        void DoubleClick(PinnedCaptureForm pin)
        {
            int p = Pack(Anchor(pin));
            SendMouse(pin.Handle, 0x201, 1, p);
            SendMouse(pin.Handle, 0x202, 0, p);
            SendMouse(pin.Handle, 0x203, 1, p);
            SendMouse(pin.Handle, 0x202, 0, p);
        }
        using var first = Create(initial);
        Wheel(first, 1);
        Check(first.Bounds == initial && Badge(first).Length == 0, "关闭时滚轮不改变尺寸或显示倍率");
        Settings();
        Check(toggle.Visible && !toggle.Checked && toggle.Bottom <= toggle.Parent!.ClientSize.Height, "贴图设置独立于截图存储目录");
        Check(step.Visible && step.Enabled && step.Value == 8, "关闭贴图缩放也可以调大图预览速度");
        void Arrow(Keys key) => typeof(CaptureValueSlider).GetMethod("OnKeyDown", Hidden)!.Invoke(step, [new KeyEventArgs(key)]);
        Arrow(Keys.Right);
        Check(step.Value == 9 && Field<Label>(settings, "zoomValue").Text == "9%", "键盘按一个百分点调节，显示值同步");
        Arrow(Keys.End);
        Check(step.Value == 30, "缩放速度上限 30%");
        Arrow(Keys.Home);
        Check(step.Value == 1, "缩放速度下限 1%");
        reset.PerformClick();
        Check(step.Value == 8, "一键恢复 8%");
        step.Value = 15;
        toggle.Checked = true;
        Wheel(first, 1);
        Check(first.Size == initial.Size && !file.Read().PinnedZoomEnabled && first.ReadZoomStep() == 8, "草稿不影响已钉住的贴图");
        Field<Button>(settings, "cancelButton").PerformClick();
        Settings();
        Check(!toggle.Checked && step.Value == 8, "取消后开关和速度恢复");
        toggle.Checked = true;
        step.Value = 12;
        using (File.Open(config, FileMode.Open, FileAccess.Read, FileShare.None)) { commit.PerformClick(); }
        Check(!Field<bool>(first, "zoomEnabled") && first.ReadZoomStep() == 8, "保存失败不提前更新贴图");
        reset.PerformClick();
        commit.PerformClick();
        Check(file.Read().PinnedZoomEnabled && Field<bool>(first, "zoomEnabled"), "保存开关后当前贴图即时生效");
        SaveImage(home, images, "pin-settings");
        var before = first.PointToScreen(Anchor(first));
        Wheel(first, 1);
        var after = first.PointToScreen(Anchor(first));
        Check(first.Width == (int)Math.Round(initial.Width * 1.08) && first.Height == (int)Math.Round(initial.Height * 1.08) &&
            Math.Abs(before.X - after.X) <= 1 && Math.Abs(before.Y - after.Y) <= 1,
            "滚轮以指针为中心等比缩放整个贴图窗口");
        using var second = Create(new Rectangle(initial.Left, initial.Bottom + P(100), initial.Width, initial.Height));
        Wheel(second, -1);
        Check(second.Width < initial.Width && first.Width > initial.Width && Badge(first) == "108%" && Badge(second) == "93%",
            "新建贴图继承开关，两张独立缩放");
        var clock = Stopwatch.StartNew();
        Until(() => clock.ElapsedMilliseconds > 1200, "等待倍率提示");
        Check(Badge(first) == "108%" && Badge(second) == "", "放大比例常驻，缩小提示自动隐藏");
        SaveImage(first, images, "pin-enlarged");
        Check(Field<Bitmap>(first, "image").Size == sample.Size, "缩放后复制和保存仍持有完整原图");
        // 用很宽的测试贴图跨越工作区边缘，检查系统窗口限制不会把高度、宽度分别截断。
        using (var wide = Create(new Rectangle(initial.Location, new Size(workArea.Width * 2 / 3, P(160)))))
        {
            var basis = wide.Size;
            Wheel(wide, 9);
            Console.WriteLine($"宽贴图 {basis} → {wide.Size}，倍率 {Badge(wide)}");
            Check(Math.Abs((double)wide.Width / basis.Width - (double)wide.Height / basis.Height) < .01 &&
                Badge(wide) == $"{Math.Round(100d * wide.Width / basis.Width)}%", "大贴图按比例缩放，提示与实际窗口一致");
            var enlarged = wide.Size;
            SendMouse(wide.Handle, 0x201, 1, Pack(Anchor(wide)));
            SendMouse(wide.Handle, 0x200, 1, Pack(new Point(80, 64)));
            SendMouse(wide.Handle, 0x202, 0, Pack(new Point(80, 64)));
            Check(wide.Size == enlarged, "拖动超过屏幕宽度的贴图不改变比例");
        }
        var bounds = first.Bounds;
        SendMouse(first.Handle, 0x201, 1, Pack(new Point(12, 14)));
        SendMouse(first.Handle, 0x200, 1, Pack(new Point(52, 50)));
        Check(first.Capture && first.Size == bounds.Size && first.Location != bounds.Location && Badge(first) == "108%",
            "放大后左键仍拖动整个贴图");
        SendMouse(first.Handle, 0x202, 0, Pack(new Point(52, 50)));
        first.Location = bounds.Location;
        DoubleClick(first);
        DoubleClick(second);
        Check(first.Size == initial.Size && second.Size == initial.Size && !first.Capture && !second.Capture,
            "左键双击恢复钉住时的窗口尺寸");
        step.Value = 12;
        commit.PerformClick();
        Check(file.Read().ZoomStepPercent == 12 && first.Size == initial.Size && second.Size == initial.Size,
            "保存新速度不立即改变现有贴图的尺寸");
        Wheel(first, 1);
        Wheel(second, 1);
        Check(Badge(first) == "112%" && Badge(second) == "112%", "已钉住的两张贴图使用同一个 12% 速度");
        reset.PerformClick();
        Check(first.ReadZoomStep() == 12, "恢复默认值也在保存后才生效");
        commit.PerformClick();
        Check(first.ReadZoomStep() == 8 && file.Read().ZoomStepPercent == 8 && Badge(first) == "112%",
            "恢复默认速度不会重置现有贴图倍率");
        DoubleClick(first);
        DoubleClick(second);
        SendMouse(first.Handle, 0x20a, (120 * 5) << 16, Pack(first.PointToScreen(Anchor(first))));
        toggle.Checked = false;
        commit.PerformClick();
        clock.Restart();
        Until(() => clock.ElapsedMilliseconds >= 260, "等待旧帧回调");
        Check(first.Size == initial.Size && !Field<ImageZoom>(first, "zoomHint").Moving && Badge(first) == "",
            "动画中途停用后旧帧不会再放大窗口");
        toggle.Checked = true;
        commit.PerformClick();
        Wheel(first, 2);
        Wheel(second, -2);
        toggle.Checked = false;
        commit.PerformClick();
        Check(!file.Read().PinnedZoomEnabled && first.Size == initial.Size && second.Size == initial.Size &&
            Badge(first) == "" && Badge(second) == "", "关闭缩放后所有贴图恢复且无残留提示");
        Wheel(second, 3);
        Check(second.Size == initial.Size, "关闭后再滚轮不会误触");
        first.Close();
        second.Close();
        Check(pins.Count == 0, "关闭贴图释放窗口引用");
    }
}
