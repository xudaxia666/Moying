using NTLauncher;
using NTLauncher.Search;

internal static partial class Program
{
    private static void SearchSwitch(string work, string? images)
    {
        string root = Directory.CreateDirectory(Path.Combine(work, "switch-root")).FullName;
        File.WriteAllText(Path.Combine(root, "alpha.txt"), "");
        var prefs = Path.Combine(work, "config.ini");
        string initial = File.ReadAllText(prefs);
        Check(new SettingsFile(prefs).Read().FileSearchEnabled, "未配置开关时兼容原有搜索");
        File.AppendAllText(prefs, "Enabled=false\r\n");
        var storage = new SearchStorage(Path.Combine(work, "switch-cache"));
        storage.Save(new SearchOptions());
        int polls = 0;
        var session = new SearchSession(storage, () =>
        {
            Interlocked.Increment(ref polls);
            return [new SearchVolume(root, "switch", false, false)];
        });
        using var launcher = new Form1(true, session);
        _ = launcher.Handle;
        launcher.Show();
        Application.DoEvents();
        var shortcuts = Field<ShortcutRegistry>(launcher, "shortcuts");
        var tray = Field<ToolStripMenuItem>(launcher, "traySearch");
        Check(!shortcuts.Active(CaptureAction.Search) && !tray.Enabled && polls == 0,
            "关闭文件搜索后有旧缓存也不轮询磁盘、不注册热键、不启动搜索");
        launcher.ShowPage(true);
        Application.DoEvents();
        var settings = Field<GeneralSettingsPage>(launcher, "settings");
        var power = Field<LauncherSwitch>(settings, "searchEnabled");
        var save = Field<Button>(settings, "commit");
        var key = Field<ShortcutEditor>(settings, "search");
        Check(!key.Enabled && key.Text == "Ctrl+Alt+F18", "关闭保留原组合键");
        Field<SettingsSection>(settings, "trayHeader").PerformClick();
        Application.DoEvents();
        Check(power.Visible && power.Bottom <= power.Parent!.ClientSize.Height, "开关在启动与托盘区域可见");
        SaveImage(launcher, images, "file-search-off");
        power.Checked = true;
        Check(!session.Started && !tray.Enabled, "编辑开关草稿不提前执行");
        save.PerformClick();
        Until(() => session.Started && !session.Scanning && session.Count == 1, "启用搜索");
        Check(tray.Enabled && key.Enabled && shortcuts.Active(CaptureAction.Search) && new SettingsFile(prefs).Read().FileSearchEnabled,
            "保存启用后恢复索引、托盘入口和快捷键");
        SaveImage(launcher, images, "file-search-on");
        tray.PerformClick();
        var form = Field<SearchForm>(launcher, "searchWindow");
        var list = Field<SearchList>(form, "list");
        Until(() => list.ResultCount == 1, "打开搜索窗口");
        var old = Field<SearchIndex[]>(session, "active").Single();
        Check((Field<ISearchRows>(list, "rows") is NativeRows) == NativeCatalog.Available, "正式窗口选用可用的原生查询或兼容模式");
        var oldRows = Field<ISearchRows>(list, "rows");
        power.Checked = false;
        // 写入故障只能影响本次保存，不允许提前销毁仍在使用的窗口。
        using (var hold = File.Open(prefs, FileMode.Open, FileAccess.Read, FileShare.None)) { save.PerformClick(); }
        Check(session.Started && !form.IsDisposed && tray.Enabled && shortcuts.Active(CaptureAction.Search),
            "配置被占用时不关闭现有搜索");
        Field<TextBox>(form, "input").Text = "alpha";
        save.PerformClick();
        Until(() => form.IsDisposed && old.Released.IsCompleted && (old.Native == null || old.Native.IsClosed), "等待引擎和查询退出");
        int calls = polls;
        Check(!session.Started && !tray.Enabled && !shortcuts.Active(CaptureAction.Search) && session.Count == 0 &&
            !Field<System.Windows.Forms.Timer>(session, "volumesTimer").Enabled && (oldRows is not NativeRows native || native.IsClosed),
            "保存关闭后撤销热键、关闭搜索窗和卷轮询并释放原生句柄");
        tray.PerformClick();
        File.WriteAllText(Path.Combine(root, "offline.txt"), "");
        Application.DoEvents();
        Check(polls == calls && session.Count == 0 && !new SettingsFile(prefs).Read().FileSearchEnabled, "关闭期间不偷偷恢复");
        power.Checked = true;
        save.PerformClick();
        Until(() => session.Count == 2 && !session.Scanning, "重新开启补齐关闭期间新增文件");
        using (var rows = Query(session, "offline")) { Check(rows.Count == 1 && rows[0].Entry.Name == "offline.txt", "重新开启后真实文件可检索"); }
        File.WriteAllText(prefs, initial);
    }
}
