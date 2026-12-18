using System.Diagnostics;
using System.Runtime.InteropServices;
using NTLauncher;
using NTLauncher.Search;

internal static partial class Program
{
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint handle);

    private static void CheckHiddenSearchStartup()
    {
        // 系统的首次显示指令仅消费一次，两种实际入口必须各启一个新进程。
        foreach (bool settings in new[] { false, true })
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true
            };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                start.ArgumentList.Add(typeof(Program).Assembly.Location);
            }
            start.ArgumentList.Add("--first-search");
            if (settings) { start.ArgumentList.Add("--settings"); }
            using var child = Process.Start(start)!;
            Check(child.WaitForExit(15000) && child.ExitCode == 0,
                settings ? "从设置页首次唤起搜索" : "从隐藏托盘首次唤起搜索");
        }
    }

    private static void VerifyFirstSearch(string work, bool settings)
    {
        var storage = new SearchStorage(Path.Combine(work, "cache"));
        using var launcher = new Form1(true, new SearchSession(storage, () => []));
        var handle = launcher.Handle;
        launcher.Show();
        Application.DoEvents();
        if (settings) { launcher.ShowPage(true); Application.DoEvents(); }
        var registry = Field<ShortcutRegistry>(launcher, "shortcuts");
        int id = Enumerable.Range(0x3100, 0x7000).First(i => registry.Resolve(i, out var hit) && hit.Action == CaptureAction.Search);
        void Press() => SendMessageTimeout(handle, HotKey.WM_HOTKEY, id, null, 2, 3000, out _);
        Press();
        Application.DoEvents();
        var form = Field<SearchForm>(launcher, "searchWindow");
        Check(storage.Started && registry.Active(CaptureAction.Search), "收到搜索快捷键并初始化搜索");
        for (int n = 0; n < 3; n++)
        {
            if (n == 1) { form.WindowState = FormWindowState.Minimized; Press(); }
            if (n == 2) { form.Close(); Field<ToolStripMenuItem>(launcher, "traySearch").PerformClick(); }
            Application.DoEvents();
            var input = Field<TextBox>(form, "input");
            Console.WriteLine($"settings={settings} step={n} managed={form.Visible} native={IsWindowVisible(form.Handle)} focus={input.Focused}");
            Check(form.Visible && IsWindowVisible(form.Handle) && input.Focused &&
                form.WindowState != FormWindowState.Minimized && Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(form.Bounds)),
                "搜索窗口在屏幕上可见且输入框获得焦点");
        }
    }
}
