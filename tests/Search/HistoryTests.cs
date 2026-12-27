using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using NTLauncher;
using NTLauncher.History;
using NTLauncher.Search;
using Shortcut = NTLauncher.Shortcut;

internal static partial class Program
{
    private static void HistoryTests(string work, string? images)
    {
        CheckArchiveGrouping(work);
        CheckArchiveWindow(work);
        var root = Directory.CreateDirectory(Path.Combine(work, "截图 保存")).FullName;
        var now = DateTime.Today.AddHours(18).AddMinutes(15).AddSeconds(7);
        var today = DateOnly.FromDateTime(now);
        var archive = new ScreenshotArchive(root);
        using var sample = new Bitmap(144, 190);
        sample.SetPixel(36, 73, Color.FromArgb(128, 128, 64, 32));
        string initial = archive.Save(sample, now);
        string prefix = Path.Combine(root, $"{now:yyyy-MM-dd}", $"墨影-{now:yyyy-MM-dd HH-mm-ss}");
        Check(initial == prefix + ".png", "自动保存使用本地日期目录和 Windows 有效文件名");
        var bytes = File.ReadAllBytes(initial);
        Parallel.For(0, 12, _ =>
        {
            using var bitmap = new Bitmap(50, 10);
            archive.Save(bitmap, now);
        });
        var group = HistoryDay.Discover(root, today, default).Single();
        var items = group.Load(default);
        Check(items.Select(i => i.Sequence).SequenceEqual(Enumerable.Range(0, 13).Reverse()) &&
            File.ReadAllBytes(initial).SequenceEqual(bytes) && !Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories).Any(),
            "同秒并发不覆盖，顺序号连续且按数值倒序，未残留临时文件");
        using (var owner = new Form())
        {
            _ = owner.Handle;
            byte[]? copied = null;
            var job = ImageFinish.CopyAsync(owner, sample, archive, data =>
            {
                if (data.TryGetData("PNG", false, out MemoryStream? png)) { copied = png.ToArray(); }
            });
            Until(() => job.IsCompleted, "截图编码未完成");
            Check(job.GetAwaiter().GetResult() && !ImageFinish.HasPendingOutput && copied != null &&
                Directory.GetFiles(root, "*.png", SearchOption.AllDirectories).Count(p => File.ReadAllBytes(p).SequenceEqual(copied)) == 2,
                "自动保存和模拟剪贴板输出逐字节一致，不改动真实剪贴板");
        }
        // 验证长图编辑器交付最终图像，直接钉图不经过系统剪贴板。
        using (var editor = new RecordingAreaForm(sample) { Archive = archive, Opacity = 0 })
        {
            editor.Show();
            var button = Field<FlowLayoutPanel>(editor, "editBar").Controls.OfType<Button>().Single(b => b.AccessibleName == "钉在桌面");
            button.PerformClick();
            Until(() => editor.IsDisposed, "长图编辑器未完成");
            using var result = editor.TakeOutput();
            Check(editor.ActionTaken == ImageAction.Pin && Directory.GetFiles(root, "*.png", SearchOption.AllDirectories).Length == 15,
                "专用截图进入长图编辑后完成贴图只写一份结果");
        }
        var stale = items[0];
        File.WriteAllText(stale.Path, "replacement");
        bool blocked = false;
        try { stale.Recycle(File.Delete); }
        catch (IOException) { blocked = true; }
        Check(blocked && File.Exists(stale.Path), "图片被替换后旧缩略图不可删除新文件");

        var folder = Directory.CreateDirectory(Path.Combine(work, "图片组")).FullName;
        var store = new SettingsFile(Path.Combine(work, "config.ini"));
        Check(store.Read() is { ScreenshotFolder: "", AutoSaveKey: "", HistoryKey: "", FolderGrouping: ArchiveGrouping.Day,
            HistoryTime: HistoryTimeDisplay.PastDays }, "旧配置保留按天分类和往日常驻，不添加快捷键或自动落盘");
        var pair = new SettingsFile(Path.Combine(work, "pair.ini"));
        var snapshot = pair.Read() with { AutoSaveKey = "Ctrl+Alt+F13", ScreenshotFolder = root };
        pair.Prepare(pair.Read(), snapshot).Commit();
        pair.Prepare(snapshot, snapshot with { ScreenshotFolder = folder }).Commit();
        bool conflict = false;
        try { pair.Prepare(snapshot, snapshot with { AutoSaveKey = "Ctrl+Alt+F14" }).Commit(); }
        catch (IOException) { conflict = true; }
        Check(conflict && pair.Read().ScreenshotFolder == folder && pair.Read().AutoSaveKey == snapshot.AutoSaveKey,
            "目录并发变化时不把新的保存快捷键绑定到未确认的目录");
        conflict = false;
        try { pair.Prepare(snapshot, snapshot with { FolderGrouping = ArchiveGrouping.Direct }).Commit(); }
        catch (IOException) { conflict = true; }
        Check(conflict && pair.Read().FolderGrouping == ArchiveGrouping.Day, "分类与目录并发变更不会意外直存");
        var disk = new SearchStorage(Path.Combine(work, "index"));
        var volume = new SearchVolume(folder, Guid.NewGuid().ToString("N"), false, false);
        var session = new SearchSession(disk, () => [volume]);
        using var home = new Form1(true, session);
        _ = home.Handle;
        home.Show();
        home.ShowPage(true);
        Application.DoEvents();
        var settings = Field<GeneralSettingsPage>(home, "settings");
        var save = Field<Button>(settings, "commit");
        var message = Field<Label>(settings, "feedback");
        var shot = Field<ShortcutEditor>(settings, "shot");
        var special = Field<ShortcutEditor>(settings, "autoSave");
        var key = Field<ShortcutEditor>(settings, "history");
        var field = Field<FolderField>(settings, "screenshotField").Editor;
        var grouping = Field<SettingsChoice<ArchiveGrouping>>(settings, "folderGrouping");
        var doubleClick = Field<LauncherSwitch>(settings, "doubleClickToFinish");
        Check(store.Read().Screenshot.DoubleClickToFinish && doubleClick.Checked, "旧配置默认开启双击选区完成");
        var timeDisplay = Field<SettingsChoice<HistoryTimeDisplay>>(settings, "historyTime");
        var registry = Field<ShortcutRegistry>(home, "shortcuts");
        var regular = new Shortcut(KeyModifiers.Ctrl | KeyModifiers.Alt, Keys.F14);
        var hotkey = new Shortcut(KeyModifiers.Ctrl | KeyModifiers.Alt, Keys.F15);
        var show = new Shortcut(KeyModifiers.Ctrl | KeyModifiers.Alt, Keys.F16);
        shot.CaptureShortcut(regular);
        special.CaptureShortcut(hotkey);
        save.PerformClick();
        Check(field.Focused && message.Text.Contains("截图目录") && store.Read().AutoSaveKey == "", "只填自动保存键会跳到截图目录且不提交");
        field.Text = Path.Combine(folder, "不存在");
        save.PerformClick();
        Check(field.Focused && message.Text.Contains("可访问") && !registry.Active(CaptureAction.AutoSave), "无效目录不能激活保存键");
        field.Text = folder;
        special.CaptureShortcut(default);
        save.PerformClick();
        Check(special.Focused && message.Text.Contains("快捷键") && store.Read().ScreenshotFolder == "", "只填目录不能提交");
        special.CaptureShortcut(regular);
        key.CaptureShortcut(regular);
        save.PerformClick();
        Check(message.Text.Contains("相同") && !registry.Active(CaptureAction.History), "历史图片组仍参与按键冲突校验");
        key.CaptureShortcut(show);
        save.PerformClick();
        Check(message.Text == "设置已保存" && registry.Active(CaptureAction.AutoSave) && registry.Active(CaptureAction.Screenshot) &&
            registry.Active(CaptureAction.History) && store.Read().ScreenshotFolder == folder &&
            registry.SavesScreenshot(CaptureAction.Screenshot), "普通和自动同键复用注册，保存目录和历史键同时生效");
        home.ShowPage(false);
        void Press(CaptureAction action)
        {
            int id = Enumerable.Range(0x3100, 0x7000).Single(i => registry.Resolve(i, out var hit) && hit.Action == action);
            SendMessageTimeout(home.Handle, HotKey.WM_HOTKEY, id, null, 2, 3000, out _);
            Application.DoEvents();
        }
        void CheckPicker(bool expectsSave, ArchiveGrouping mode = ArchiveGrouping.Day)
        {
            var editor = Field<RecordingAreaForm>(home, "picker");
            Check(expectsSave ? editor.Archive?.Grouping == mode : editor.Archive == null,
                "原入口选区自动保存状态 " + (expectsSave ? mode.ToString() : "关闭"));
            editor.Close();
            Application.DoEvents();
        }
        Press(CaptureAction.Screenshot);
        CheckPicker(true);
        Field<Button>(home, "shotTile").PerformClick();
        CheckPicker(false);
        Field<ToolStripMenuItem>(home, "trayShot").PerformClick();
        CheckPicker(false);
        home.ShowPage(true);
        settings.ShowArchiveSettings();
        foreach (var dropdown in new Button[] { grouping, timeDisplay })
        {
            dropdown.Focus();
            dropdown.PerformClick();
            Application.DoEvents();
            PressTestKey(dropdown, Keys.End);
            PressTestKey(dropdown, Keys.Enter);
        }
        Check(grouping.Value == ArchiveGrouping.Direct && timeDisplay.Value == HistoryTimeDisplay.OnHover,
            "两个下拉菜单均可用键盘选到最后一项");
        Check(!Field<Label>(settings, "sample").Text.Contains(Path.DirectorySeparatorChar), "直接保存的路径预览没有子目录");
        doubleClick.Checked = false;
        Field<Button>(settings, "cancelButton").PerformClick();
        home.ShowPage(true);
        settings.ShowArchiveSettings();
        Check(grouping.Value == ArchiveGrouping.Day && timeDisplay.Value == HistoryTimeDisplay.PastDays, "取消不改变分类和时间偏好");
        Check(doubleClick.Checked && store.Read().Screenshot.DoubleClickToFinish, "取消后保留双击完成设置");
        doubleClick.Checked = false;
        special.CaptureShortcut(hotkey);
        grouping.Value = ArchiveGrouping.Month;
        timeDisplay.Value = HistoryTimeDisplay.Always;
        Field<LauncherSwitch>(settings, "pinnedZoom").Checked = true;
        Field<CaptureValueSlider>(settings, "zoomStep").Value = 12;
        save.PerformClick();
        Check(store.Read() is { FolderGrouping: ArchiveGrouping.Month, HistoryTime: HistoryTimeDisplay.Always },
            "保存后分类和时间可从配置恢复");
        Check(!store.Read().Screenshot.DoubleClickToFinish, "关闭双击完成后写入截图配置");
        home.ShowPage(false);
        Press(CaptureAction.Screenshot);
        CheckPicker(false);
        Press(CaptureAction.AutoSave);
        Check(!Field<ScreenshotSettings>(Field<RecordingAreaForm>(home, "picker"), "screenshotSettings").DoubleClickToFinish,
            "保存后新选区按新设置处理双击");
        CheckPicker(true, ArchiveGrouping.Month);
        Check(!Directory.EnumerateFileSystemEntries(folder).Any(), "取消以上选区没有写入任何图片");
        SaveImage(home, images, "home");
        home.ShowPage(true);
        Application.DoEvents();
        SaveImage(home, images, "keys");
        settings.ShowArchiveSettings();
        doubleClick.Checked = true;
        save.PerformClick();
        Check(store.Read().Screenshot.DoubleClickToFinish, "重新开启双击完成后保存生效");
        Field<Button>(settings, "browseScreenshots").Focus();
        Application.DoEvents();
        // 预览只显示示例路径，真实测试仍使用隔离目录。
        field.Text = Path.Combine(Path.GetPathRoot(work)!, "图片", "墨影截图");
        SaveImage(home, images, "archive");
        var font = Field<FontSizePicker>(settings, "fontSize");
        font.Value = UiFontSize.ExtraLarge;
        grouping.Value = ArchiveGrouping.ChineseDay;
        timeDisplay.Value = HistoryTimeDisplay.OnHover;
        var timeLabel = Field<Label>(settings, "timeLabel");
        Check(timeLabel.Width >= timeLabel.PreferredWidth && timeLabel.Right <= timeDisplay.Left &&
            timeDisplay.Right <= timeDisplay.Parent!.Width && grouping.Bottom <= Field<Label>(settings, "sample").Top &&
            Field<Button>(settings, "clearArchive").Bottom <= grouping.Parent!.Height, "特大字号分组内的时间、预览和操作不截断");
        SaveImage(home, images, "archive-xl");
        font.Value = UiFontSize.Standard;
        field.Text = folder;
        Field<Button>(settings, "cacheHeader").PerformClick();
        Until(() => Field<Label>(settings, "cacheSize").Text != "正在计算…", "读取缓存占用");
        SaveImage(home, images, "cleanup");
        Field<Button>(settings, "recordHeader").PerformClick();
        SaveImage(home, images, "record");
        Field<Button>(settings, "trayHeader").PerformClick();
        SaveImage(home, images, "tray");
        home.ShowPage(false);

        // 使用已有水墨资源作隔离样本，避免写入任何实际桌面内容。
        var photos = new ScreenshotArchive(folder);
        using var painting = typeof(Form1).Assembly.GetManifestResourceStream("NTLauncher.Resources.InkHome.png")!;
        using var art = new Bitmap(painting);
        using var mountains = typeof(Form1).Assembly.GetManifestResourceStream("NTLauncher.Resources.InkSettings.png")!;
        using var ridge = new Bitmap(mountains);
        using var logo = (Bitmap)Field<LauncherHeader>(home, "header").Logo.Clone();
        for (int n = 0; n < 50; n++)
        {
            photos.Save(n switch { 0 or 3 => art, 1 or 4 => ridge, 2 => logo, _ => sample }, now.AddDays(-n));
        }
        photos.Save(logo, now.AddHours(-1));
        using var background = new Form
        {
            FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
            Bounds = Screen.FromPoint(Control.MousePosition).WorkingArea, TopMost = true, BackColor = Color.FromArgb(228, 234, 240)
        };
        if (images != null && Application.HighDpiMode == HighDpiMode.PerMonitorV2) { background.Show(); }
        Press(CaptureAction.History);
        var popup = Field<HistoryForm>(home, "historyWindow");
        List<HistoryDay> Days(HistoryForm window) => Field<List<HistoryDay>>(window, "days");
        int Active(HistoryForm window) => (int)typeof(HistoryForm).GetProperty("ActiveDay", Hidden)!.GetValue(window)!;
        bool Loaded(HistoryForm window) => !window.IsDisposed && Days(window).Count > 0 && !Field<bool>(window, "pumping");
        Until(() => Loaded(popup), "等待首屏缩略图");
        Check(popup.Visible && IsWindowVisible(popup.Handle) && popup.FormBorderStyle == FormBorderStyle.None &&
            Active(popup) == 0 && Days(popup)[0].Items!.Count == 2 && Days(popup)[^1].Items == null,
            "真实热键唤起无边框历史图片组，首屏为当天，没有打开远期文件夹");
        Check(popup.ReadZoomStep() == 12, "历史图片组读取通用设置保存的缩放速度");
        Check(popup.TimeDisplay == HistoryTimeDisplay.Always, "从历史快捷键打开的窗口采用已保存的常驻设置");
        MoveOver(popup, 1, 1);
        SaveImage(popup, images, "history");
        if (images != null && background.Visible) { SaveFloatingPreview(popup, background, images, "vertical"); }
        MoveOver(popup, 158, 105);
        SaveImage(popup, images, "history-hover");
        var wheel = typeof(HistoryForm).GetMethod("OnMouseWheel", Hidden)!;
        wheel.Invoke(popup, [new MouseEventArgs(MouseButtons.None, 0, popup.LogicalToDeviceUnits(120), popup.LogicalToDeviceUnits(150), -480)]);
        Until(() => Active(popup) == 1 && !Field<bool>(popup, "scrolling") && Loaded(popup), "滚动未切换到昨天");
        SaveImage(popup, images, "history-yesterday");
        Check(Days(popup)[Active(popup)].Date == today.AddDays(-1), "跨天滚动自动点亮昨天");
        void Click(HistoryForm form, int x, int y)
        {
            int point = (form.LogicalToDeviceUnits(y) << 16) | form.LogicalToDeviceUnits(x);
            MoveOver(form, x, y);
            if (x == 276)
            {
                string expected = y == 83 ? "删除" : "钉在桌面";
                Check(HintAt(form, new Point(form.LogicalToDeviceUnits(x), form.LogicalToDeviceUnits(y))).Contains(expected),
                    "点击前悬浮命中 " + expected);
            }
            SendMouse(form.Handle, 0x201, 1, point);
            SendMouse(form.Handle, 0x202, 0, point);
            Application.DoEvents();
        }
        Click(popup, 207, 27);
        Until(() => Loaded(popup), "等待横向缩略图");
        Check(popup.Width > popup.Height * 2 && Active(popup) == 1 && store.Read().HistoryLayout == HistoryLayout.Horizontal,
            "切换窄横条保留昨天的位置并持久化排版");
        MoveOver(popup, 1, 1);
        SaveImage(popup, images, "history-horizontal");
        if (images != null && background.Visible) { SaveFloatingPreview(popup, background, images, "horizontal"); }
        MoveOver(popup, 320, 140);
        SaveImage(popup, images, "history-horizontal-hover");
        wheel.Invoke(popup, [new MouseEventArgs(MouseButtons.None, 0, popup.LogicalToDeviceUnits(150), popup.LogicalToDeviceUnits(130), -240)]);
        Until(() => Active(popup) == 2 && !Field<bool>(popup, "scrolling") && Loaded(popup), "横向滚动未切换到前天");
        Check(Active(popup) == 2, "横向滚轮与上方日期轴联动");
        popup.Close();
        Press(CaptureAction.History);
        popup = Field<HistoryForm>(home, "historyWindow");
        Until(() => Loaded(popup), "等待历史重开");
        Check(popup.Width > popup.Height * 2 && Active(popup) == 0, "重开保留横向排版并回到今天");
        Click(popup, 458, 26);
        Until(() => Loaded(popup), "等待纵向缩略图");
        Check(popup.Width < popup.Height && store.Read().HistoryLayout == HistoryLayout.Vertical, "可以改回窄长纵向");
        Click(popup, 38, 120);
        Check(Active(popup) == 1, "点击时间轴定位昨天");
        Click(popup, 55, 80);
        Check(Active(popup) == 0, "点击时间轴回到今天");
        popup.Refresh();
        Click(popup, 276, 166);
        Until(() => popup.IsDisposed && Application.OpenForms.OfType<PinnedCaptureForm>().Any(), "历史贴图未完成窗口交接");
        using (var pin = Application.OpenForms.OfType<PinnedCaptureForm>().Single())
        {
            Console.WriteLine($"TopMost={pin.TopMost} 原图={art.Size} 贴图={Field<Bitmap>(pin, "image").Size} 弹窗已关闭={popup.IsDisposed}");
            Check(pin.TopMost && Field<Bitmap>(pin, "image").Size == art.Size && popup.IsDisposed, "历史贴图使用原始像素并独立置顶");
            Check(Field<bool>(pin, "zoomEnabled") && pin.ReadZoomStep() == 12, "从历史组钉住的图片沿用开关和预览的缩放速度");
        }
        string? deleted = null;
        using (var other = new HistoryForm(folder, UiFontSize.Standard)
        {
            // 只在临时目录模拟回收站交接。
            RecycleFile = path => { deleted = path; File.Move(path, Path.Combine(work, "recycled.png")); }
        })
        {
            other.Show();
            Until(() => Loaded(other), "等待模拟删除窗口");
            var expected = Days(other)[0].Items![0];
            other.Refresh();
            Click(other, 276, 83);
            Check(deleted == expected.Path && !File.Exists(expected.Path) && Days(other)[0].Items!.Count == 1, "垃圾桶只移走点中的一项并同步列表");
            var jump = typeof(HistoryForm).GetMethod("Jump", Hidden)!;
            for (int i = 0; i < 50; i++) { jump.Invoke(other, [i]); }
            Until(() => Loaded(other), "快速跨天跳转排队未结束");
            Check(Active(other) == 49 && Field<Dictionary<HistoryEntry, Bitmap?>>(other, "thumbnails").Count < 15,
                "连续快速跳转 50 天，丢弃过期缩略图任务");
        }
        background.Close();
        Check(!session.Started, "历史功能不触发文件搜索建库");
        TestCacheAndSearch(home, session, disk, volume, images);
        home.ShowPage(true);
        settings.ShowArchiveSettings();
        Field<Button>(settings, "clearArchive").PerformClick();
        Check(registry.Active(CaptureAction.History), "清空草稿不立即改变已注册的历史快捷键");
        save.PerformClick();
        Check(!registry.Active(CaptureAction.AutoSave) && !registry.Active(CaptureAction.History) &&
            registry.Active(CaptureAction.Screenshot) && store.Read() is { ScreenshotFolder: "", AutoSaveKey: "", HistoryKey: "",
                FolderGrouping: ArchiveGrouping.Day, HistoryTime: HistoryTimeDisplay.PastDays, PinnedZoomEnabled: true, ZoomStepPercent: 12 },
            "清空并保存后撤销两个新按键，保留普通截图和贴图缩放");
        TestLargeDay(work, bytes, images);
        CheckFloatingActions(work);
    }

    private static void CheckArchiveGrouping(string work)
    {
        var root = Directory.CreateDirectory(Path.Combine(work, "混合分类")).FullName;
        var now = new DateTime(2024, 2, 29, 23, 59, 59);
        using var sample = new Bitmap(12, 16);
        string[] folders = ["2024-02-29", "20240229", "2024年02月29日", "2024-02", "2024年", ""];
        foreach (var mode in Enum.GetValues<ArchiveGrouping>())
        {
            var archive = new ScreenshotArchive(root, mode);
            string prefix = Path.Combine(root, folders[(int)mode], "墨影-2024-02-29 23-59-59");
            Check(archive.Save(sample, now) == prefix + ".png" && archive.Save(sample, now) == prefix + "-1.png" &&
                Path.Combine(root, ScreenshotArchive.RelativePath(mode, now)) == prefix + ".png", $"{mode} 闰日预览、落盘与同秒续号一致");
        }
        var next = now.AddSeconds(1);
        var monthly = new ScreenshotArchive(root, ArchiveGrouping.Month);
        monthly.Save(sample, next);
        var imported = Path.Combine(root, "2024年", "外部图片.png");
        File.Copy(Path.Combine(root, ScreenshotArchive.RelativePath(ArchiveGrouping.Direct, now)), imported);
        File.SetLastWriteTime(imported, now.AddDays(-1));
        foreach (var name in new[] { "20240230", "2024-13", "2024年02月30日", "其他", @"2024年\子目录" })
        {
            File.Copy(imported, Path.Combine(Directory.CreateDirectory(Path.Combine(root, name)).FullName, "忽略.png"));
        }
        var days = HistoryDay.Discover(root, DateOnly.FromDateTime(next), default);
        var all = days.Select(d => d.Load(default)).ToList();
        Check(all.Count == 3 && all[0].Single().Time == next && all[1].Count == 12 && all[1].Take(6).All(i => i.Sequence == 1) &&
            all[2].Single().Path == imported, "多种分类合并到同一天，保留跨月与外部图片，跳过无效日期和更深目录");
        Directory.Move(Path.Combine(root, "20240229"), Path.Combine(root, "临时移走"));
        Check(days[1].Load(default).Count == 10 && days[1].Error != null, "日期目录移走后仍能浏览同日其它分类并保留错误提示");
        var path = Path.Combine(work, "无效分类.ini");
        File.WriteAllText(path, "[Screenshot]\r\nFolderGrouping=unknown\r\nHistoryTime=99\r\n");
        Check(new SettingsFile(path).Read() is { FolderGrouping: ArchiveGrouping.Day, HistoryTime: HistoryTimeDisplay.PastDays },
            "无效分类和时间选项沿用原默认值");
    }

    private static void MoveOver(HistoryForm form, int x, int y)
    {
        // 鼠标消息只发给隔离测试窗，不移动用户的实际光标。
        int point = (form.LogicalToDeviceUnits(y) << 16) | form.LogicalToDeviceUnits(x);
        SendMouse(form.Handle, 0x200, 0, point);
        form.Refresh();
    }

    private static string HintAt(HistoryForm form, Point point)
    {
        var hit = typeof(HistoryForm).GetMethod("Hit", Hidden)!;
        return (string)((System.Runtime.CompilerServices.ITuple)hit.Invoke(form, [point])!)[2]!;
    }

    private static void CheckFloatingActions(string work)
    {
        var folder = Directory.CreateDirectory(Path.Combine(work, "悬浮按钮")).FullName;
        var store = new ScreenshotArchive(folder);
        using var source = new Bitmap(960, 540);
        var today = DateTime.Today;
        foreach (var (color, time) in new[]
        {
            (Color.FromArgb(232, 228, 220), today.Add(new TimeSpan(8, 46, 9))),
            (Color.FromArgb(16, 38, 60), today.AddDays(-1).Add(new TimeSpan(20, 17, 4)))
        })
        {
            using (var g = Graphics.FromImage(source)) { g.Clear(color); }
            store.Save(source, time);
        }
        foreach (var layout in Enum.GetValues<HistoryLayout>())
        {
            using var popup = new HistoryForm(folder, UiFontSize.ExtraLarge, layout);
            popup.Show();
            var thumbs = Field<Dictionary<HistoryEntry, Bitmap?>>(popup, "thumbnails");
            Until(() => thumbs.Count == 2 && !Field<bool>(popup, "pumping"), "等待悬浮按钮样本");
            int P(int n) => popup.LogicalToDeviceUnits(n);
            bool horizontal = layout == HistoryLayout.Horizontal;
            int x = P(horizontal ? 183 : 276), top = P(horizontal ? 119 : 83), bottom = P(horizontal ? 200 : 166);
            int dx = horizontal ? P(199) : 0, dy = horizontal ? 0 : P(132);
            string ActionAt(int px, int py) => HintAt(popup, new Point(px, py));
            bool HiddenAt(int ox, int oy) => ActionAt(x + ox, top + oy) == "复制图片" && ActionAt(x + ox, bottom + oy) == "复制图片";
            bool ButtonsAt(int ox, int oy) => ActionAt(x + ox, top + oy).Contains("删除") && ActionAt(x + ox, bottom + oy) == "钉在桌面";
            MoveOver(popup, 1, 1);
            Check(HiddenAt(0, 0) && HiddenAt(dx, dy), $"{layout} 未悬停时两张图片都没有按钮热区");
            using var frame = new Bitmap(popup.Width, popup.Height);
            var stamps = Field<Dictionary<HistoryEntry, (string Stamp, int Width)>>(popup, "stamps");
            // 直接检查渲染结果，避免把缓存过时间文字误认为时间仍显示在图上。
            bool StampVisible(bool today)
            {
                int left = P(horizontal ? 24 : 87) + (today ? 0 : dx), y = bottom - P(4) + (today ? 0 : dy);
                for (int row = y; row < y + P(13); row++)
                {
                    for (int col = left; col < left + P(50); col++)
                    {
                        int red = frame.GetPixel(col, row).R;
                        if (today ? red < 160 : red > 155) { return true; }
                    }
                }
                return false;
            }
            popup.DrawToBitmap(frame, popup.ClientRectangle);
            Check(!StampVisible(true) && StampVisible(false) &&
                stamps.Values.Any(s => s.Stamp == "20:17:04"),
                $"{layout} 今天默认不显示时间，昨天常驻时间仅显示时分秒");
            MoveOver(popup, 145, 137);
            Check(ButtonsAt(0, 0) && HiddenAt(dx, dy), $"{layout} 只显示悬停图片的按钮");
            popup.DrawToBitmap(frame, popup.ClientRectangle);
            Check(StampVisible(true) && StampVisible(false) && stamps.Values.Any(s => s.Stamp == "08:46:09"),
                $"{layout} 悬停今天仅显示时分秒，往日时间不受影响");
            var lightTop = frame.GetPixel(x - P(9), top);
            var lightBottom = frame.GetPixel(x - P(9), bottom);
            MoveOver(popup, horizontal ? 344 : 145, horizontal ? 137 : 269);
            Check(HiddenAt(0, 0) && ButtonsAt(dx, dy), $"{layout} 移到第二张时第一张的按钮立即消失");
            popup.DrawToBitmap(frame, popup.ClientRectangle);
            Check(!StampVisible(true) && StampVisible(false), $"{layout} 离开今天后时间隐藏，昨天时间保留");
            // 在同一按钮底板的无图标处取样。亮底和暗底都必须透出，且不能与裸图像素相同。
            foreach (int y in new[] { top, bottom })
            {
                var light = y == top ? lightTop : lightBottom;
                var dark = frame.GetPixel(x + dx - P(9), y + dy);
                Check(light.R is > 90 and < 185 && dark.R is > 16 and < 50 && light.R - dark.R > 75 &&
                    frame.GetPixel(x - P(9), y).R > 220,
                    $"{layout} {(y == top ? "删除" : "图钉")} 悬浮在缩略图内，深浅底色可辨");
            }
            Check(ActionAt(x + dx, (top + bottom) / 2 + dy) == "复制图片", $"{layout} 两按钮之间仍可复制");
            SendMouse(popup.Handle, 0x2A3, 0, 0);
            popup.Refresh();
            Check(HiddenAt(0, 0) && HiddenAt(dx, dy), $"{layout} 移出浮窗后隐藏图标和点击区域");
            popup.TimeDisplay = HistoryTimeDisplay.Always;
            popup.DrawToBitmap(frame, popup.ClientRectangle);
            Check(StampVisible(true) && StampVisible(false) && HiddenAt(0, 0) && HiddenAt(dx, dy),
                $"{layout} 常驻两天的时间，删除和图钉仍隐藏");
            popup.TimeDisplay = HistoryTimeDisplay.OnHover;
            popup.DrawToBitmap(frame, popup.ClientRectangle);
            Check(!StampVisible(true) && !StampVisible(false), $"{layout} 仅悬停模式移出后隐藏所有时间");
            MoveOver(popup, horizontal ? 344 : 145, horizontal ? 137 : 269);
            popup.DrawToBitmap(frame, popup.ClientRectangle);
            Check(!StampVisible(true) && StampVisible(false), $"{layout} 仅悬停模式只显示当前图片时间");
        }
    }

    private static void CheckArchiveWindow(string work)
    {
        var dir = Directory.CreateDirectory(Path.Combine(work, "自动保存显示状态")).FullName;
        var archive = new ScreenshotArchive(dir);
        // 使用正式选区窗观察启用和显示事件。只导出合成图，剪贴板回调不触碰系统数据。
        using var sample = new Bitmap(1920, 1080);
        using var owner = new RecordingAreaForm(CaptureMode.Screenshot) { Archive = archive, Opacity = 0 };
        owner.Show();
        Application.DoEvents();
        int visibleChanges = 0, reappeared = 0, copies = 0;
        owner.EnabledChanged += (_, _) => { if (owner.Visible) { visibleChanges++; } };
        owner.VisibleChanged += (_, _) => { if (owner.Visible) { reappeared++; } };
        var job = ImageFinish.CopyAsync(owner, sample, archive, _ => copies++);
        bool hidden = !owner.Visible;
        Until(() => job.IsCompleted, "等待截图归档");
        Console.WriteLine($"保存期间可见的启用状态切换={visibleChanges}，开始时已隐藏={hidden}，重新显示={reappeared}");
        Check(job.GetAwaiter().GetResult() && hidden && !owner.Visible && visibleChanges == 0 && reappeared == 0 &&
            copies == 1 && Directory.GetFiles(dir, "*.png", SearchOption.AllDirectories).Length == 1 && !ImageFinish.HasPendingOutput,
            "保存到图片组时立即收起选区，不反复重绘，只复制并保存一次");
        owner.Show();
        var failed = ImageFinish.CopyAsync(owner, sample, archive, _ => throw new IOException("模拟剪贴板失败"));
        Until(() => failed.IsCompleted, "等待失败恢复");
        bool caught = false;
        try { failed.GetAwaiter().GetResult(); }
        catch (IOException) { caught = true; }
        Check(caught && owner.Visible && owner.Enabled && !ImageFinish.HasPendingOutput &&
            Directory.GetFiles(dir, "*.png", SearchOption.AllDirectories).Length == 1, "复制失败时恢复原选区，允许重试且不误存");
    }

    private static void TestLargeDay(string work, byte[] bytes, string? images)
    {
        string root = Directory.CreateDirectory(Path.Combine(work, "大图组")).FullName;
        DateTime day = DateTime.Today.AddDays(-1);
        string folder = Directory.CreateDirectory(Path.Combine(root, day.ToString("yyyy-MM-dd"))).FullName;
        for (int i = 0; i < 1000; i++)
        {
            File.WriteAllBytes(Path.Combine(folder, $"墨影-{day.AddSeconds(i):yyyy-MM-dd HH-mm-ss}.png"), bytes);
        }
        File.WriteAllText(Path.Combine(folder, "墨影-" + day.ToString("yyyy-MM-dd") + " 18-00-00.png"), "bad");
        var sw = Stopwatch.StartNew();
        using var popup = new HistoryForm(root, UiFontSize.ExtraLarge, HistoryLayout.Horizontal);
        popup.Show();
        var thumbs = Field<Dictionary<HistoryEntry, Bitmap?>>(popup, "thumbnails");
        Until(() => thumbs.Count >= 2 && !Field<bool>(popup, "pumping"), "等待单日一千张缩略图首屏");
        var days = Field<List<HistoryDay>>(popup, "days");
        Console.WriteLine($"DPI={popup.DeviceDpi}，1001 张首屏 {sw.ElapsedMilliseconds} ms，预读 {thumbs.Count} 张");
        Check(days[0].Items?.Count == 0 && days[1].Items?.Count == 1001 && thumbs.Count <= 6 &&
            thumbs.Values.Any(t => t == null) && thumbs.Values.Any(t => t != null), "当天空态和损坏图片不影响相邻缩略图，按需读取首屏");
        Check(days[1].Items![1].Time == day.AddSeconds(999), "往日标签选取文件名时间，不受复制或修改时间影响");
        SaveImage(popup, images, "history-xl");
        var scroll = typeof(HistoryForm).GetMethod("ScrollTo", Hidden)!;
        for (int i = 0; i < 14; i++)
        {
            scroll.Invoke(popup, [popup.LogicalToDeviceUnits(4500) * (i + 1), false]);
            Until(() => !Field<bool>(popup, "pumping"), "等待预览");
        }
        Check(thumbs.Count <= 40 && Field<long>(popup, "memory") <= 32 * 1024 * 1024, "多次跳转后保持缩略图缓存上限");
    }

    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);

    private static void SaveFloatingPreview(HistoryForm popup, Form background, string images, string name)
    {
        // 只在测试窗及自己的纯色底板位于前景时，读取窗边以核对桌面合成的实际阴影。
        popup.Refresh();
        Application.DoEvents();
        DwmFlush();
        var box = Rectangle.Inflate(popup.Bounds, popup.LogicalToDeviceUnits(40), popup.LogicalToDeviceUnits(40));
        if (!background.Bounds.Contains(box) || GetForegroundWindow() != popup.Handle ||
            WindowFromPoint(box.Location) != background.Handle ||
            WindowFromPoint(new Point(box.Right - 1, box.Bottom - 1)) != background.Handle) { return; }
        using var image = new Bitmap(box.Width, box.Height);
        using (var g = Graphics.FromImage(image)) { g.CopyFromScreen(box.Location, Point.Empty, box.Size); }
        image.Save(Path.Combine(images, name + ".png"), ImageFormat.Png);
        Console.WriteLine($"合成窗口 {name}，底色 {image.GetPixel(0, 0)}，窗底 {image.GetPixel(image.Width / 2, popup.Bottom - box.Top + 4)}");
    }

    private static void TestCacheAndSearch(Form1 home, SearchSession session, SearchStorage disk, SearchVolume volume, string? images)
    {
        var search = Field<Button>(home, "searchTile");
        search.PerformClick();
        var window = Field<SearchForm>(home, "searchWindow");
        var list = Field<SearchList>(window, "list");
        Until(() => session.Started && !session.Scanning && list.ResultCount > 50 && disk.CacheBytes() > 0, "等待磁盘快照");
        window.Controls.OfType<RadioButton>().Single(r => r.Text == "图片").Checked = true;
        Until(() => list.ResultCount == 50 && !Field<bool>(window, "waiting"), "图片标签未重新查询");
        Check(list.Selected?.Entry.IsDirectory == false && Field<TextBox>(window, "input").Focused, "文件搜索类型标签真实筛选并回到输入框");
        window.Size = window.MinimumSize;
        SaveImage(window, images, "search-narrow");
        string original = Path.Combine(disk.DirectoryPath, "options.json");
        byte[] options = File.ReadAllBytes(original);
        string other = Path.Combine(disk.DirectoryPath, "personal.idx");
        File.WriteAllText(other, "keep");
        File.WriteAllText(Path.Combine(disk.DirectoryPath, $"{volume.Id}.idx.{Guid.NewGuid():N}.tmp"), "incomplete");
        long size = disk.CacheBytes();
        var clear = Field<GeneralSettingsPage>(home, "settings").ClearCache!();
        Until(() => clear.IsCompleted, "停止索引未完成");
        Check(clear.GetAwaiter().GetResult() == size && disk.CacheBytes() == 0 && window.IsDisposed && !session.Started &&
            options.SequenceEqual(File.ReadAllBytes(original)) && File.Exists(other) &&
            Directory.EnumerateFiles(volume.Root, "*.png", SearchOption.AllDirectories).Count() == 50,
            "清理停止查询与索引、移除卷快照和临时文件，保留设置、图片及未知文件");
        search.PerformClick();
        Until(() => !session.Scanning && session.Count > 50 && disk.CacheBytes() > 0, "清理后无法重建");
        Check(session.Started, "清理后重新唤起即可建库");
    }
}
