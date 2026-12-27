using NTLauncher;
using NTLauncher.History;
using NTLauncher.Search;

internal static partial class Program
{
    private static void HistoryMemory(string work, bool press)
    {
        var path = Path.Combine(work, "config.ini");
        var store = new SettingsFile(path);
        string a = Directory.CreateDirectory(Path.Combine(work, "目录 A")).FullName;
        string b = Directory.CreateDirectory(Path.Combine(work, "目录 B")).FullName;
        var other = new ArchivePreset("F20", b, ArchiveGrouping.Direct, Name: "同名");
        const string key = "Ctrl+Alt+F17";
        var original = store.Read() with
        {
            AutoSaveKey = "F19", ScreenshotFolder = a, HistoryKey = key, PresetName = "同名", AdditionalPresets = [other]
        };
        store.Prepare(store.Read(), original).Commit();
        File.AppendAllText(path, "LastHistoryPreset={broken}\r\n[Other]\r\nKeep=unchanged\r\n");
        Check(store.Read().LastHistoryPreset == null, "旧配置或损坏的历史选择回退到快捷键绑定组");

        Form1 Launch()
        {
            var home = new Form1(true, new SearchSession(new SearchStorage(Path.Combine(work, "index")), () => []));
            _ = home.Handle;
            home.Show();
            Application.DoEvents();
            return home;
        }
        void Send(Form1 home, string shortcut = key)
        {
            var registry = Field<ShortcutRegistry>(home, "shortcuts");
            int id = Enumerable.Range(0x3100, 0x7000).Single(i => registry.Resolve(i, out var cmd) &&
                cmd.Action == CaptureAction.History && cmd.Key.ToString() == shortcut);
            SendMessageTimeout(home.Handle, HotKey.WM_HOTKEY, id, null, 2, 3000, out _);
            Application.DoEvents();
        }
        HistoryForm Popup(Form1 home) => Field<HistoryForm>(home, "historyWindow");
        void Cycle(HistoryForm popup)
        {
            var msg = Message.Create(popup.Handle, 0x100, (int)Keys.Tab, 0);
            typeof(HistoryForm).GetMethod("ProcessCmdKey", Hidden)!.Invoke(popup, [msg, Keys.Control | Keys.Tab]);
        }

        using (var home = Launch())
        {
            var before = File.ReadAllBytes(path);
            Send(home);
            var popup = Popup(home);
            Check(popup.Folder == a, "首次历史键打开所绑定的目录");
            for (int i = 0; i < 5; i++) { Cycle(popup); }
            Check(popup.Folder == b && before.SequenceEqual(File.ReadAllBytes(path)), "连续切组仅修改本次浏览状态");
            PressTestKey(popup, Keys.Escape);
            var saved = store.Read();
            Check(popup.IsDisposed && saved.LastHistoryPreset == new HistorySelection(b, "F20", key) &&
                saved.ArchivePresets.SequenceEqual(original.ArchivePresets) && File.ReadAllText(path).Contains("Keep=unchanged"),
                "Esc 后只保存最后的选择，保留原来的截图设置和其它配置");
            Check(File.ReadAllBytes(path + ".bak").SequenceEqual(before), "选择写入使用原子替换并保留上一份配置");
            Send(home);
            Check(Popup(home).Folder == b, "再按相同快捷键打开上次浏览的无历史键组");
            Send(home);
            Check(Popup(home) == null && File.ReadAllBytes(path + ".bak").SequenceEqual(before), "重复查看同一组不重复写配置");
        }
        // 模拟历史浮窗打开前已进入通用设置，不能让旧草稿在保存改名时抹掉新选择。
        store.Prepare(original, original with { AdditionalPresets = [other with { Name = "已改名" }] }).Commit();
        using (var home = Launch())
        {
            if (press)
            {
                Check(Field<ShortcutRegistry>(home, "shortcuts").Presets(CaptureAction.History).Single().HistoryKey == key,
                    "真实按键已由测试窗口注册");
                home.ShowPage(false);
                PressTestKey(home);
                Until(() => Popup(home) != null, "未收到测试窗口专用历史快捷键");
            }
            else { Send(home); }
            var popup = Popup(home);
            Check(popup.Folder == b && popup.Preset.Name == "已改名", "重新启动并改名后仍打开正确预设");
            Cycle(popup);
            Check(popup.Folder == a, "切回初始组");
        }
        Check(store.Read().LastHistoryPreset?.Folder == a, "退出启动器时记住尚未收起的历史窗选择");

        var prefs = store.Read();
        var third = new ArchivePreset("F23", a, HistoryKey: "F22", Name: "同名");
        store.Prepare(prefs, prefs with { AdditionalPresets = [other, third] }).Commit();
        using (var home = Launch())
        {
            Send(home, "F22");
            Check(Popup(home).Preset == third, "不同的历史键仍直达相应预设");
            Cycle(Popup(home));
            Popup(home).Close();
            Send(home, "F22");
            Check(Popup(home).Preset.AutoSaveKey == "F19", "目录和名称相同时仍区分不同预设");
            Send(home, "F22");
            Send(home);
            Cycle(Popup(home));
            Popup(home).Close();
            Send(home, "F22");
            Check(Popup(home).Preset == third, "其它独立历史键不会被上次选择覆盖");
            Send(home);
            Check(Popup(home).Preset.AutoSaveKey == "F19", "窗口打开时可用另一个历史键直达");
            Cycle(Popup(home));
            Popup(home).Close();
        }
        prefs = store.Read();
        Check(prefs.LastHistoryPreset?.Folder == b, "多键切换后保存最后一组");
        store.Prepare(prefs, prefs with { AdditionalPresets = [third] }).Commit();
        Check(store.Read().LastHistoryPreset == null, "移除记住的预设时清理旧选择");
        using (var home = Launch())
        {
            Send(home);
            Check(Popup(home).Folder == a, "移除后恢复历史键原绑定组");
        }
        store.Prepare(store.Read(), original).Commit();
        using (var home = Launch())
        {
            home.ShowPage(false);
            var tile = Field<Button>(home, "historyTile");
            tile.Focus();
            tile.PerformClick();
            Application.DoEvents();
            PressTestKey(tile, Keys.End);
            PressTestKey(tile, Keys.Enter);
            Check(Popup(home).Folder == b, "首页手动选到没有快捷键的第二组");
            Popup(home).Close();
            Send(home);
            Check(Popup(home).Folder == b, "历史键恢复从首页手动打开的组");
            Send(home);
            // 仅删除测试自己创建的空目录，模拟程序运行中该目录变得不可用。
            Directory.Delete(b);
            Send(home);
            Check(Popup(home).Folder == a && !Directory.Exists(b), "记住的目录离线时回到绑定组，不创建旧目录");
        }
        var missing = new HistorySelection(Path.Combine(work, "不存在的目录"), "F20", key);
        Check(missing.Find(original.ArchivePresets) == null && new HistorySelection(b, "F20", key).Find([other, third]) == other,
            "不按预设下标或名称恢复，不能跳到未配置的目录");
    }
}
