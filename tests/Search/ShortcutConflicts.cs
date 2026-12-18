using NTLauncher;
using NTLauncher.Search;
using System.Runtime.InteropServices;
using Shortcut = NTLauncher.Shortcut;

internal static partial class Program
{
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct KeyStroke
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(12)] public uint Flags;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, KeyStroke[] data, int size);

    // 两次都只发送已由本测试进程注册的同一组合键，且必须先确认测试窗口拥有前台焦点。
    private static void PressTestKey(Form owner)
    {
        owner.Activate();
        Until(() => GetForegroundWindow() == owner.Handle && Control.ModifierKeys == Keys.None,
            "测试窗未获得前台焦点，未发送按键", 45000);
        static KeyStroke Key(Keys key, bool up = false) => new() { Type = 1, Key = (ushort)key, Flags = up ? 2u : 0u };
        KeyStroke[] input = [Key(Keys.ControlKey), Key(Keys.Menu), Key(Keys.F17),
            Key(Keys.F17, true), Key(Keys.Menu, true), Key(Keys.ControlKey, true)];
        if (!Environment.Is64BitProcess || GetForegroundWindow() != owner.Handle ||
            SendInput((uint)input.Length, input, Marshal.SizeOf<KeyStroke>()) != input.Length)
        {
            throw new InvalidOperationException("测试组合键发送未完成");
        }
    }
    private sealed class HotKeyOwner : Form
    {
        internal bool Received { get; private set; }
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == HotKey.WM_HOTKEY) { Received = true; }
            base.WndProc(ref message);
        }
    }

    private static void VerifyConflicts(string work, bool press = false)
    {
        string file = Path.Combine(work, "config.ini");
        byte[] before = File.ReadAllBytes(file);
        using var other = new HotKeyOwner();
        using var launcher = new Form1(true, new SearchSession(new SearchStorage(Path.Combine(work, "not-used")), () => []));
        launcher.Show();
        Application.DoEvents();
        launcher.ShowPage(true);
        var settings = Field<GeneralSettingsPage>(launcher, "settings");
        var search = Field<ShortcutEditor>(settings, "search");
        var record = Field<ShortcutEditor>(settings, "record");
        var feedback = Field<Label>(settings, "feedback");
        var save = Field<Button>(settings, "commit");
        var enabled = Field<LauncherSwitch>(settings, "enable");
        var registry = Field<ShortcutRegistry>(launcher, "shortcuts");
        var original = new Shortcut(KeyModifiers.Ctrl | KeyModifiers.Alt, Keys.F18);
        var external = new Shortcut(KeyModifiers.Ctrl | KeyModifiers.Alt, Keys.F17);
        const int testId = 600;
        void Occupy() => Check(HotKey.RegisterHotKey(other.Handle, testId, external.Modifiers, external.Key),
            "另一窗口确实占用测试组合键");
        void AssertBlocked(string scene)
        {
            Check(feedback.Text.Contains("占用") && feedback.Text.Contains(external.ToString()) &&
                feedback.ForeColor == LauncherStyle.Red, scene + "提示占用与键名");
            Check(before.SequenceEqual(File.ReadAllBytes(file)) && registry.Active(CaptureAction.Search) &&
                Field<LauncherSettings>(launcher, "prefs").SearchKey == original.ToString(), scene + "保留原文件与生效键");
        }
        try
        {
            Occupy();
            if (press)
            {
                // 只接收测试窗口已占用的组合键，覆盖系统不一定下发普通按键消息的情况。
                launcher.Text = "墨影 · 快捷键占用验证";
                launcher.Activate();
                search.Focus();
                Console.WriteLine("READY Ctrl+Alt+F17");
                PressTestKey(launcher);
                Until(() => other.Received, "未向测试占用者发送组合键", 2000);
                Console.WriteLine("PASS 测试占用者收到真实 WM_HOTKEY");
                Until(() => feedback.Visible && feedback.Text.Contains("占用"), "未收到已占用按键的提示", 1500);
                Console.WriteLine(feedback.Text);
            }
            else { search.CaptureShortcut(external); }
            AssertBlocked("录入时");
            save.PerformClick();
            AssertBlocked("保存时");
            enabled.Checked = false;
            save.PerformClick();
            AssertBlocked("关闭总开关编辑新键时");
            enabled.Checked = true;
            search.CaptureShortcut(original);
            Check(!feedback.Text.Contains("占用"), "本程序已持有的原键不误报");
            record.CaptureShortcut(original);
            Check(feedback.Text.Contains("相同") && feedback.Text.Contains("文件搜索"), "内部冲突提示具体动作");
            record.CaptureShortcut(default);
            Check(HotKey.UnregisterHotKey(other.Handle, testId), "释放外部占用");
            search.CaptureShortcut(external);
            Check(!feedback.Text.Contains("占用") && !feedback.Text.Contains("相同"), "换键后实时清除冲突");
            Occupy();
            save.PerformClick();
            AssertBlocked("录入后被其他程序抢占时");
            Check(HotKey.UnregisterHotKey(other.Handle, testId), "外部占用未被强制覆盖");
            save.PerformClick();
            Check(new SettingsFile(file).Read().SearchKey == external.ToString() && feedback.Text == "设置已保存", "解除占用后可正常保存");
            if (press)
            {
                launcher.ShowPage(false);
                launcher.Text = "墨影 · 搜索唤起验证";
                Console.WriteLine("READY Ctrl+Alt+F17 search");
                PressTestKey(launcher);
                Until(() => Field<SearchForm?>(launcher, "searchWindow") is { Visible: true } form &&
                    IsWindowVisible(form.Handle) && Field<TextBox>(form, "input").Focused, "已保存组合键没有唤起搜索", 5000);
                Console.WriteLine("PASS 释放并保存后同一按键唤起搜索，输入框已聚焦");
            }
        }
        finally
        {
            HotKey.UnregisterHotKey(other.Handle, testId);
            File.WriteAllBytes(file, before);
        }
    }
}
