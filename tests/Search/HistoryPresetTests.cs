using System.Text.Json;
using NTLauncher;
using NTLauncher.History;
using NTLauncher.Search;

internal static partial class Program
{
    private static void HistoryPresets(string work, string? images)
    {
        string first = Directory.CreateDirectory(Path.Combine(work, "产品")).FullName;
        string second = Directory.CreateDirectory(Path.Combine(work, "笔记")).FullName;
        var a = new ScreenshotArchive(first, ArchiveGrouping.Day);
        var b = new ScreenshotArchive(second, ArchiveGrouping.Direct);
        using var stream = typeof(Form1).Assembly.GetManifestResourceStream("NTLauncher.Resources.InkHome.png")!;
        using var mountain = new Bitmap(stream);
        using var source = typeof(Form1).Assembly.GetManifestResourceStream("NTLauncher.Resources.InkSettings.png")!;
        using var ridge = new Bitmap(source);
        DateTime date = DateTime.Today.AddHours(16);
        for (int i = 0; i < 20; i++) { a.Save(i % 2 == 0 ? mountain : ridge, date.AddDays(-i)); }
        b.Save(ridge, date);
        b.Save(mountain, date.AddHours(-2));

        // 从 1.8.0 真实字段格式加载附加组，没有名称，也没有第二个历史键。
        string path = Path.Combine(work, "config.ini");
        string old = JsonSerializer.Serialize(new[] { new { AutoSaveKey = "F20", Folder = second, Grouping = 5, HistoryKey = "" } });
        File.AppendAllText(path, $"[Screenshot]\r\nAutoSaveHotKey=F19\r\nFolder={first}\r\nHistoryHotKey=F21\r\nHistoryTime=Always\r\nAdditionalPresets={old}\r\n");
        var store = new SettingsFile(path);
        var original = store.Read();
        Check(original.ArchivePresets.Length == 2 && original.ArchivePresets.All(p => p.Name == "") &&
            original.AdditionalPresets[0].DisplayName == "笔记", "旧版首组和 JSON 附加组保留，空名称显示目录");
        using var home = new Form1(true, new SearchSession(new SearchStorage(Path.Combine(work, "index")), () => []));
        _ = home.Handle;
        home.Show();
        using var logo = (Bitmap)Field<LauncherHeader>(home, "header").Logo.Clone();
        a.Save(logo, date.AddHours(-1));
        home.ShowPage(true);
        var registry = Field<ShortcutRegistry>(home, "shortcuts");
        var page = Field<GeneralSettingsPage>(home, "settings");
        page.ShowArchiveSettings();
        var title = Field<FolderField>(page, "presetNameField").Editor;
        var dropdown = Field<Button>(page, "presetChoice");
        var history = Field<ShortcutEditor>(page, "history");
        var save = Field<Button>(page, "commit");
        var tile = Field<Button>(home, "historyTile");
        void Choose(Button button, Keys key)
        {
            button.Focus();
            button.PerformClick();
            Application.DoEvents();
            PressTestKey(button, key);
            PressTestKey(button, Keys.Enter);
            Application.DoEvents();
        }
        void PressHistory()
        {
            int id = Enumerable.Range(0x3100, 0x7000).Single(i => registry.Resolve(i, out var cmd) && cmd.Action == CaptureAction.History);
            SendMessageTimeout(home.Handle, HotKey.WM_HOTKEY, id, null, 2, 3000, out _);
            Application.DoEvents();
        }
        HistoryForm Opened() => Field<HistoryForm>(home, "historyWindow");
        List<HistoryDay> Days(HistoryForm form) => Field<List<HistoryDay>>(form, "days");
        Dictionary<HistoryEntry, Bitmap?> Thumbs(HistoryForm form) => Field<Dictionary<HistoryEntry, Bitmap?>>(form, "thumbnails");
        void WaitGroup(HistoryForm form, string root)
        {
            Until(() => !form.IsDisposed && form.Folder == root && Days(form).Count > 0 && Days(form)[0].Items != null &&
                !Field<bool>(form, "pumping") && Thumbs(form).Count > 0, "等待所选目录的缩略图");
            Check(Days(form).SelectMany(day => day.Items ?? []).Concat(Thumbs(form).Keys)
                .All(image => image.Path.StartsWith(root + Path.DirectorySeparatorChar)), "列表和缩略图均属于当前组 " + Path.GetFileName(root));
            form.Refresh();
        }
        void Cycle(HistoryForm form, bool reverse = false)
        {
            var message = Message.Create(form.Handle, 0x100, (int)Keys.Tab, 0);
            var key = Keys.Control | Keys.Tab | (reverse ? Keys.Shift : Keys.None);
            typeof(HistoryForm).GetMethod("ProcessCmdKey", Hidden)!.Invoke(form, [message, key]);
        }

        Check(dropdown.Text.Contains("产品") && registry.HistoryPresets.Length == 2 &&
            registry.Presets(CaptureAction.History).Length == 1, "配置一个历史键即可浏览两组");
        title.Text = "工作记录";
        Choose(dropdown, Keys.End);
        Check(title.Text == "" && history.Text == "", "新旧预设的名称和历史键互不串写");
        title.Text = "学习笔记";
        Choose(dropdown, Keys.Home);
        Check(title.Text == "工作记录" && dropdown.Text == title.Text && history.Text == "F21" &&
            store.Read().PresetName == "", "切换预设保留名称草稿，保存前不写盘");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) { save.PerformClick(); }
        Check(registry.HistoryPresets.All(p => p.Name == ""), "设置写入失败，旧组名称仍生效");
        save.PerformClick();
        var saved = store.Read();
        Check(saved.ArchivePresets.SequenceEqual(new[] { original.ArchivePresets[0] with { Name = "工作记录" },
            original.ArchivePresets[1] with { Name = "学习笔记" } }) && saved.ArchivePresets.SequenceEqual(registry.HistoryPresets),
            "首组和无历史键附加组保存名称，原目录、保存键和分类不变");
        title.Text = "未保存";
        Field<Button>(page, "cancelButton").PerformClick();
        home.ShowPage(true);
        page.ShowArchiveSettings();
        Check(title.Text == "工作记录", "取消改名保留原名称");
        home.ShowPage(false);
        PressHistory();
        var popup = Opened();
        using (new PreviewInputScope(popup))
        {
            WaitGroup(popup, first);
            var selector = Field<Button>(popup, "presetButton");
            var initial = popup.Bounds;
            var handle = popup.Handle;
            Check(selector.Visible && selector.Text == "工作记录" && selector.Right < popup.Width - popup.LogicalToDeviceUnits(174),
                "竖排标题显示自定义名称和切换入口，避开排版按钮");
            SaveImage(popup, images, "history-named");
            int point = ((selector.Height / 2) << 16) | (selector.Width / 2);
            SendMouse(selector.Handle, 0x201, 1, point);
            SendMouse(selector.Handle, 0x202, 0, point);
            Application.DoEvents();
            var menu = Field<ToolbarPopup>(popup, "presetMenu");
            Check(menu.Visible && menu.Items.Count == 2 && ((ToolStripMenuItem)menu.Items[0]).Checked &&
                menu.Items[0].Text == "工作记录  ·  F21" && menu.Items[1].Text == "学习笔记",
                "点击标题展开菜单，标出当前组和已注册的历史键");
            PressTestKey(selector, Keys.Escape);
            Check(!popup.IsDisposed && Field<ToolbarPopup?>(popup, "presetMenu") == null && popup.Folder == first,
                "菜单按 Esc 只收起选单，不关闭历史窗");
            typeof(HistoryForm).GetMethod("Jump", Hidden)!.Invoke(popup, [12]);
            WaitGroup(popup, first);
            MoveOver(popup, 146, 116);
            Until(() => Field<Form?>(popup, "preview")?.Visible == true, "旧组大图未就绪");
            var preview = Field<Form>(popup, "preview");
            Choose(selector, Keys.End);
            WaitGroup(popup, second);
            Check(Opened() == popup && popup.Handle == handle && popup.Bounds == initial && preview.IsDisposed &&
                Field<Form?>(popup, "preview") == null && selector.Text == "学习笔记" && Field<int>(popup, "offset") == 0 &&
                Days(popup).Count == 1 && Days(popup)[0].Items?.Count == 2, "点击切到无键组，原窗原位，清除旧预览并重置时间轴");
            SaveImage(popup, images, "history-second");
            PressHistory();
            Check(popup.IsDisposed && store.Read().LastHistoryPreset?.Folder == second, "切换后按唤起键收起并记住无键组");
        }
        PressHistory();
        popup = Opened();
        using (new PreviewInputScope(popup))
        {
            WaitGroup(popup, second);
            var selector = Field<Button>(popup, "presetButton");
            Check(selector.Text == "学习笔记", "同一历史键直接恢复上次选择的组和标题");
            Choose(selector, Keys.Home);
            WaitGroup(popup, first);
            Check(selector.Text == "工作记录", "恢复后仍能从标题菜单切回原组");
            int at = (popup.LogicalToDeviceUnits(27) << 16) | popup.LogicalToDeviceUnits(207);
            SendMouse(popup.Handle, 0x201, 1, at);
            SendMouse(popup.Handle, 0x202, 0, at);
            WaitGroup(popup, first);
            var horizontal = popup.Bounds;
            Choose(selector, Keys.End);
            WaitGroup(popup, second);
            Check(horizontal.Width > 2 * horizontal.Height && popup.Bounds == horizontal &&
                store.Read().HistoryLayout == HistoryLayout.Horizontal, "横排切组维持尺寸、窗口位置和排版设置");
            SaveImage(popup, images, "history-named-horizontal");
            Cycle(popup, true);
            WaitGroup(popup, first);
            for (int i = 0; i < 21; i++) { Cycle(popup); }
            WaitGroup(popup, second);
            Check(selector.Text == "学习笔记" && Days(popup).Count == 1 &&
                Field<Dictionary<HistoryEntry, Bitmap?>>(popup, "thumbnails").Count == 2, "连续切换后旧加载任务不能覆盖最后一次选择");
            MoveOver(popup, 115, 149);
            typeof(HistoryForm).GetMethod("PreviewReady", Hidden)!.Invoke(popup, [null, EventArgs.Empty]);
            Cycle(popup);
            WaitGroup(popup, first);
            Until(() => !Field<bool>(popup, "previewLoading"), "等候旧预览读取");
            Check(Field<Form?>(popup, "preview") == null, "切组前发起的大图请求返回时不弹出旧图");
            PressHistory();
            Check(popup.IsDisposed, "同一组再次按历史键收起");
        }

        home.ShowPage(true);
        page.ShowArchiveSettings();
        history.CaptureShortcut(default);
        save.PerformClick();
        home.ShowPage(false);
        Check(!registry.Active(CaptureAction.History) && registry.HistoryPresets.Length == 2, "清空最后一个历史键仍保留全部可浏览组");
        Choose(tile, Keys.End);
        WaitGroup(Opened(), second);
        Opened().Close();
        Check(store.Read().LastHistoryPreset?.Folder == second, "首页明确选择的组也能记住");
        home.ShowPage(true);
        page.ShowArchiveSettings();
        history.CaptureShortcut(new NTLauncher.Shortcut(KeyModifiers.None, Keys.F21));
        title.Text = "设计 & 验收 = 业务截图超长名称";
        Choose(dropdown, Keys.End);
        title.Text = "设计 & 验收 = 业务截图超长名称";
        Field<LauncherSwitch>(page, "enable").Checked = false;
        Field<FontSizePicker>(page, "fontSize").Value = UiFontSize.ExtraLarge;
        save.PerformClick();
        Check(store.Read().ArchivePresets.All(p => p.Name == title.Text) && !registry.Active(CaptureAction.AutoSave) &&
            registry.HistoryPresets.Length == 2 && registry.HistoryPresets[0].HistoryKey == "" && store.Read().HistoryKey == "F21",
            "允许同名、长名称和特殊字符，关闭全局快捷键保留浏览入口，不在菜单误报按键");
        home.ShowPage(false);
        Choose(tile, Keys.Home);
        popup = Opened();
        WaitGroup(popup, first);
        Choose(Field<Button>(popup, "presetButton"), Keys.End);
        WaitGroup(popup, second);
        SaveImage(popup, images, "history-long-title");
        popup.Close();
        home.ShowPage(true);
        page.ShowArchiveSettings();
        Field<Button>(page, "clearArchive").PerformClick();
        save.PerformClick();
        Check(store.Read().ArchivePresets.Single() is { Name: "设计 & 验收 = 业务截图超长名称", Folder: var folder } && folder == second,
            "移除首组后附加组名称跟随正确目录提升，原图片不移动");
        title.Clear();
        save.PerformClick();
        Check(store.Read().PresetName == "" && dropdown.Text.Contains("笔记"), "清空自定义名称回退到目录显示");
        home.ShowPage(false);
        tile.PerformClick();
        Application.DoEvents();
        WaitGroup(Opened(), second);
        Check(Field<Button?>(Opened(), "presetButton") == null, "单组无历史键从首页直接打开，不显示空菜单");
        Opened().Close();

        // 模拟目录已在打开后离线。先前组的命中区域和位图必须和列表一起消失。
        var offline = new ArchivePreset("F20", Path.Combine(work, "离线"), Name: "离线组");
        var valid = saved.ArchivePresets[0];
        using var viewer = new HistoryForm([valid, offline], valid, UiFontSize.ExtraLarge, HistoryLayout.Vertical);
        viewer.Show();
        WaitGroup(viewer, first);
        viewer.SelectPreset(offline);
        Until(() => Field<string>(viewer, "notice").Contains("无法读取"), "丢失目录需要显示错误");
        Check(Days(viewer).Count == 0 && Thumbs(viewer).Count == 0 && Field<long>(viewer, "memory") == 0 &&
            string.IsNullOrEmpty(HintAt(viewer, new Point(viewer.LogicalToDeviceUnits(145), viewer.LogicalToDeviceUnits(120)))),
            "离线组显示错误，不残留其他组的图片或操作热区");
        Choose(Field<Button>(viewer, "presetButton"), Keys.Home);
        WaitGroup(viewer, first);
        Check(viewer.Visible && Field<string>(viewer, "notice") == "", "从离线组可直接切回有效组");
    }
}
