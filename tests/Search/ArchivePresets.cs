using NTLauncher;
using NTLauncher.History;
using NTLauncher.Search;
using Shortcut = NTLauncher.Shortcut;

internal static partial class Program
{
    private static void ArchivePresets(string work, string[] args)
    {
        var images = args.Skip(1).FirstOrDefault(s => !s.StartsWith("--"));
        string a = Directory.CreateDirectory(Path.Combine(work, "工作截图")).FullName;
        string b = Directory.CreateDirectory(Path.Combine(work, "资料 = B")).FullName;
        var path = Path.Combine(work, "config.ini");
        File.AppendAllText(path, $"[Screenshot]\r\nAutoSaveHotKey=F19\r\nFolder={a}\r\nFolderGrouping=Direct\r\nHistoryHotKey=F21\r\n");
        var file = new SettingsFile(path);
        byte[] before = File.ReadAllBytes(path);
        using var home = new Form1(true, new SearchSession(new SearchStorage(Path.Combine(work, "index")), () => []));
        _ = home.Handle;
        home.Show();
        home.ShowPage(true);
        var page = Field<GeneralSettingsPage>(home, "settings");
        page.ShowArchiveSettings();
        var registry = Field<ShortcutRegistry>(home, "shortcuts");
        var save = Field<Button>(page, "commit");
        var add = Field<Button>(page, "addPreset");
        var choice = Field<Button>(page, "presetChoice");
        var clear = Field<Button>(page, "clearArchive");
        var feedback = Field<Label>(page, "feedback");
        var special = Field<ShortcutEditor>(page, "autoSave");
        var regular = Field<ShortcutEditor>(page, "shot");
        var history = Field<ShortcutEditor>(page, "history");
        var folder = Field<FolderField>(page, "screenshotField").Editor;
        var grouping = Field<SettingsChoice<ArchiveGrouping>>(page, "folderGrouping");
        var loupe = Field<LauncherSwitch>(page, "showPixelLoupe");
        var hide = Field<LauncherSwitch>(page, "hideMoying");
        var color = Field<ShortcutEditor>(page, "copyColor");
        Shortcut Key(Keys k) => new(KeyModifiers.None, k);
        var second = new Shortcut(KeyModifiers.Ctrl | KeyModifiers.Alt, Keys.F17);
        void Choose(bool last)
        {
            choice.Focus();
            choice.PerformClick();
            Application.DoEvents();
            PressTestKey(choice, last ? Keys.End : Keys.Home);
            PressTestKey(choice, Keys.Enter);
        }
        void Send(Shortcut key)
        {
            int id = Enumerable.Range(0x3100, 0x7000).Single(i => registry.Resolve(i, out var hit) && hit.Key == key);
            SendMessageTimeout(home.Handle, HotKey.WM_HOTKEY, id, null, 2, 3000, out _);
            Application.DoEvents();
        }
        RecordingAreaForm Picker() => Field<RecordingAreaForm>(home, "picker");
        void Cancel()
        {
            Picker().Close();
            Application.DoEvents();
        }
        Check(loupe.Checked && hide.Checked && color.Enabled && special.Text == "F19" && folder.Text == a &&
            history.Text == "F21" && grouping.Value == ArchiveGrouping.Direct, "旧版配置自动作为首组，取色和隐藏默认开启");
        loupe.Checked = hide.Checked = false;
        add.PerformClick();
        special.CaptureShortcut(second);
        Field<Button>(page, "cancelButton").PerformClick();
        home.ShowPage(true);
        page.ShowArchiveSettings();
        Check(loupe.Checked && hide.Checked && special.Text == "F19" && before.SequenceEqual(File.ReadAllBytes(path)),
            "取消放弃新增预设和两个开关的草稿");
        save.Focus();
        Send(Key(Keys.F19));
        Check(!home.Visible && Field<PixelLoupe>(Picker(), "pixelLoupe").Visible, "默认快捷键隐藏墨影，显示取色面板");
        Cancel();
        Check(page.Visible && choice.Visible && !Directory.EnumerateFileSystemEntries(a).Any(), "取消选区返回原设置页，不写图片");
        add.PerformClick();
        Check(special.Focused && folder.Text == "" && history.Text == "", "新增组直接录入保存键，不带入原目录和历史键");
        special.CaptureShortcut(Key(Keys.F19));
        Check(feedback.Text.Contains("预设 1") && special.Conflict, "不同组不能复用保存键");
        save.PerformClick();
        Check(special.Focused && special.Conflict && before.SequenceEqual(File.ReadAllBytes(path)), "冲突定位到当前组，旧配置完整保留");
        special.CaptureShortcut(Key(Keys.F21));
        Check(feedback.Text.Contains("历史图片组"), "保存键不能占用另一组历史键");
        special.CaptureShortcut(second);
        history.CaptureShortcut(Key(Keys.F22));
        grouping.Value = ArchiveGrouping.Month;
        Choose(false);
        Check(special.Text == "F19" && folder.Text == a && grouping.Value == ArchiveGrouping.Direct,
            "下拉切回首组，目录和分类独立");
        save.PerformClick();
        Check(folder.Focused && special.Text == second.ToString() && feedback.Text.Contains("目录"), "保存定位到未填写目录的隐藏组");
        folder.Text = b;
        regular.CaptureShortcut(second);
        color.CaptureShortcut(second);
        Check(color.Conflict, "开启取色时校验局部按键冲突");
        loupe.Checked = hide.Checked = false;
        Check(!color.Enabled && !color.Conflict, "关闭取色后保留键位，不继续占用");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) { save.PerformClick(); }
        Check(registry.Presets(CaptureAction.AutoSave).Length == 1 && Field<LauncherSettings>(home, "prefs").Screenshot.HideMoying,
            "配置不可写时旧预设和开关继续生效");
        save.PerformClick();
        var saved = file.Read();
        Check(feedback.Text == "设置已保存" && saved.ArchivePresets.SequenceEqual(new ArchivePreset[]
            { new("F19", a, ArchiveGrouping.Direct, "F21"), new(second.ToString(), b, ArchiveGrouping.Month, "F22") }) &&
            !saved.Screenshot.HideMoying && !saved.Screenshot.ShowPixelLoupe && saved.Screenshot.CopyColorKey == second &&
            registry.Screenshot.Preset == saved.AdditionalPresets[0], "两组独立读回，第二组和普通截图共用同一注册");
        Check(registry.Presets(CaptureAction.History).Length == 2, "两个历史入口独立注册");
        var conflictFile = new SettingsFile(Path.Combine(work, "concurrent.ini"));
        conflictFile.Prepare(conflictFile.Read(), saved).Commit();
        conflictFile.Prepare(saved, saved with { AdditionalPresets = [] }).Commit();
        bool rejected = false;
        try { conflictFile.Prepare(saved, saved with { AutoSaveKey = "F23" }).Commit(); }
        catch (IOException) { rejected = true; }
        Check(rejected && conflictFile.Read().AutoSaveKey == "F19", "不同预设的并发修改也不能悄悄合并到未确认的目录");
        var unavailable = saved with { ScreenshotFolder = Path.Combine(work, "离线目录") };
        Check(registry.Apply(unavailable, () => { }, startup: true).Count == 1 &&
            registry.Presets(CaptureAction.AutoSave).SequenceEqual(saved.AdditionalPresets) &&
            registry.Presets(CaptureAction.History).SequenceEqual(saved.AdditionalPresets), "启动时首组目录离线，其它有效组仍然可用");
        registry.Apply(saved, () => { });
        bool failed = false;
        try { registry.Apply(saved with { ScreenshotFolder = b, AutoSaveKey = "F23" }, () => throw new IOException()); }
        catch (IOException) { failed = true; }
        using (var probe = new Form())
        {
            Check(failed && registry.Presets(CaptureAction.AutoSave).Contains(saved.ArchivePresets[0]) &&
                HotKey.RegisterHotKey(probe.Handle, 501, KeyModifiers.None, Keys.F23), "写入失败后释放新增键，保留原键与目录的对应关系");
            HotKey.UnregisterHotKey(probe.Handle, 501);
        }
        home.ShowPage(false);
        home.ShowPage(true);
        page.ShowArchiveSettings();
        Choose(true);
        Check(folder.Text == b && history.Text == "F22" && grouping.Value == ArchiveGrouping.Month &&
            !loupe.Checked && !hide.Checked, "重新进入设置页完整还原第二组");
        save.Focus();
        home.TopMost = true;
        home.Activate();
        Application.DoEvents();
        var center = home.PointToScreen(new Point(home.Width / 2, home.Height / 2));
        Until(() => GetAncestor(WindowFromPoint(center), 2) == home.Handle, "测试窗口被遮挡", 2000);
        DwmFlush();
        Send(Key(Keys.F19));
        var snap = Field<CaptureWindows>(Picker(), "windows");
        Check(home.Visible && snap.At(center, CaptureMode.Screenshot)?.Window == home.Handle &&
            Field<PixelLoupe?>(Picker(), "pixelLoupe") == null, "关闭隐藏后可贴合墨影设置页，关闭取色后不创建放大镜");
        Cancel();
        Check(folder.Text == b && page.Visible, "截图后保留当前预设和设置页");
        home.ShowPage(false);
        var point = home.PointToScreen(new Point(home.Width / 2, home.Height / 2));

        // 只截测试启动器，完成操作改写到内存剪贴板，核对实际保存路径与最终图片内容。
        void Finish(Shortcut key, string root, ArchiveGrouping mode)
        {
            home.Activate();
            Application.DoEvents();
            DwmFlush();
            if (key == second && args.Contains("--press"))
            {
                Check(registry.ScreenshotKey == second, "真实按键已由测试窗注册");
                PressTestKey(home);
                Until(() => Picker() != null, "未收到真实截图快捷键");
            }
            else { Send(key); }
            var picker = Picker();
            var target = Field<CaptureWindows>(picker, "windows").At(point, CaptureMode.Screenshot);
            Check(target?.Window == home.Handle && picker.Archive?.Grouping == mode, key + " 命中测试主窗和对应分类");
            byte[]? copied = null;
            typeof(RecordingAreaForm).GetProperty("WriteClipboard", Hidden)!.SetValue(picker, (Action<DataObject>)(data =>
            {
                if (data.TryGetData("PNG", false, out MemoryStream? png)) { copied = png.ToArray(); }
            }));
            var p = picker.PointToClient(point);
            int location = (p.Y << 16) | (p.X & 0xffff);
            SendMouse(picker.Handle, 0x200, 0, location);
            SendMouse(picker.Handle, 0x201, 1, location);
            SendMouse(picker.Handle, 0x202, 0, location);
            Check(picker.Choice?.Window == home.Handle, "自动选区保持墨影窗体边界");
            var output = Path.Combine(root, ScreenshotArchive.RelativePath(mode, picker.Archive!.CapturedAt));
            Field<Dictionary<CaptureIcon, CaptureIconButton>>(picker, "iconButtons")[CaptureIcon.Done].PerformClick();
            Until(() => picker.IsDisposed, "确认截图未完成");
            Application.DoEvents();
            using var image = new Bitmap(output);
            Check(copied != null && copied.SequenceEqual(File.ReadAllBytes(output)) && image.Size == target!.Bounds.Size &&
                Directory.GetFiles(root, "*.png", SearchOption.AllDirectories).Length == 1, key + " 仅对应目录归档一次，成图与复制字节一致");
            var footer = image.GetPixel(image.Width / 4, image.Height - home.LogicalToDeviceUnits(20));
            Check(footer.GetBrightness() < 0.35f && image.GetPixel(image.Width / 4, home.LogicalToDeviceUnits(15)).GetBrightness() > 0.75f,
                "实际 PNG 包含墨影的浅色标题栏和深色设置按钮");
        }

        Finish(Key(Keys.F19), a, ArchiveGrouping.Direct);
        Finish(second, b, ArchiveGrouping.Month);
        home.TopMost = false;
        Field<Button>(home, "shotTile").PerformClick();
        Check(home.Visible && Picker().Archive == null, "首页截图可包含自身且不触发任何预设");
        Cancel();
        Send(Key(Keys.F21));
        Check(Field<HistoryForm>(home, "historyWindow").Folder == a, "第一组历史仅查看目录 A");
        Send(Key(Keys.F22));
        Check(Field<HistoryForm>(home, "historyWindow").Folder == b, "切换历史键直接打开目录 B");
        Send(Key(Keys.F22));
        Check(Field<HistoryForm?>(home, "historyWindow") == null, "同组历史键再次按下收起浮窗");
        var tile = Field<Button>(home, "historyTile");
        tile.Focus();
        tile.PerformClick();
        Application.DoEvents();
        PressTestKey(tile, Keys.End);
        PressTestKey(tile, Keys.Enter);
        Check(Field<HistoryForm?>(home, "historyWindow")?.Folder == b, "首页历史菜单可选第二组");
        var popup = Field<HistoryForm>(home, "historyWindow");
        var overHistory = popup.PointToScreen(new Point(popup.Width / 2, popup.Height / 2));
        nint handle = popup.Handle;
        Send(Key(Keys.F19));
        Check(Field<CaptureWindows>(Picker(), "windows").At(overHistory, CaptureMode.Screenshot)?.Window == handle,
            "关闭隐藏时可截图历史浮窗，失焦收起不影响快照");
        Cancel();

        home.ShowPage(true);
        page.ShowArchiveSettings();
        clear.PerformClick();
        Check(folder.Text == b && registry.Presets(CaptureAction.AutoSave).Length == 2, "移除第一组只修改草稿");
        color.CaptureShortcut(Key(Keys.C));
        loupe.Checked = hide.Checked = true;
        save.PerformClick();
        Check(file.Read().ArchivePresets.SequenceEqual(new[] { saved.AdditionalPresets[0] }) &&
            registry.Presets(CaptureAction.AutoSave).Length == 1 && registry.Presets(CaptureAction.History).Length == 1 &&
            Directory.GetFiles(a, "*.png").Length == 1, "移除并保存后保留另一组和原始文件，释放旧键");
        save.Focus();
        Send(second);
        Check(!home.Visible && Field<PixelLoupe>(Picker(), "pixelLoupe").Visible, "重新开启两个选项后立即生效");
        Cancel();

        if (images != null)
        {
            // 示例键仅用于画面展示，不注册、不写配置。
            regular.Text = "F1";
            special.Text = "F3";
            var name = Field<FolderField>(page, "presetNameField").Editor;
            name.Text = "工作记录";
            folder.Text = @"D:\图片\工作截图";
            history.Text = "F5";
            add.PerformClick();
            special.Text = "F4";
            name.Text = "学习笔记";
            folder.Text = @"D:\图片\学习资料";
            history.Text = "";
            grouping.Value = ArchiveGrouping.Direct;
            Field<Button>(page, "browseScreenshots").Focus();
            Application.DoEvents();
            SaveImage(home, images, "presets");
        }

        var font = Field<FontSizePicker>(page, "fontSize");
        font.Value = UiFontSize.ExtraLarge;
        page.Size = new Size(home.LogicalToDeviceUnits(640), home.LogicalToDeviceUnits(360));
        page.UpdateMetrics();
        var scroll = Field<Panel>(page, "scrolling");
        scroll.ScrollControlIntoView(hide);
        Check(scroll.VerticalScroll.Visible && save.Top >= scroll.Bottom && save.Bottom <= page.Height &&
            scroll.RectangleToScreen(scroll.ClientRectangle).Contains(hide.RectangleToScreen(hide.ClientRectangle)) &&
            choice.Right < add.Left && add.Right < clear.Left && clear.Right <= choice.Parent!.Width,
            "小屏特大字号可滚动到新开关，预设操作不重叠，保存按钮固定可见");
    }
}
