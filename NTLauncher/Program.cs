using System.Security.Principal;

namespace NTLauncher;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // 仅显式授权和撤销时由现有实例启动；参数不合法也不能落入普通托盘入口。
        if (args is [HotKeyTask.Argument, ..])
        {
            Environment.ExitCode = HotKeyTask.Manage(args);
            return;
        }
        // 只有托盘主动请求的热键进程走独立入口。即使参数无效也不能启动第二个主窗口。
        if (args is [ElevatedScreenshotHotKey.Argument, ..])
        {
            Environment.ExitCode = ElevatedScreenshotHotKey.RunWorker(args);
            return;
        }
        // 翻译进程只读写父进程的匿名管道，不争用托盘单例或热键。
        if (args is ["--translate-local", _, ..] && Console.IsInputRedirected && Console.IsOutputRedirected)
        {
            Environment.ExitCode = LocalTranslation.RunWorker(args[1..]);
            return;
        }
        // 保留原单实例标识，避免升级期间旧版和墨影同时占用托盘及热键。翻译进程已在上面分流。
        using var identity = WindowsIdentity.GetCurrent();
        string name = @"Local\QQNTScreenshot-" + identity.User!.Value;
        bool tray = args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-Show");
        using var mutex = new Mutex(true, name, out bool first);
        if (!first)
        {
            if (!tray)
            {
                show.Set();
            }
            return;
        }
        ApplicationConfiguration.Initialize();
        using var form = new Form1(tray);
        var handle = form.Handle;
        var wait = ThreadPool.RegisterWaitForSingleObject(show, (_, _) =>
        {
            if (form.IsHandleCreated && !form.IsDisposed)
            {
                try
                {
                    form.BeginInvoke(new Action(() => form.ShowPage(false)));
                }
                catch (InvalidOperationException) { }
            }
        }, null, Timeout.Infinite, false);
        try
        {
            Application.Run(form);
        }
        finally { wait.Unregister(null); mutex.ReleaseMutex(); }
    }
}
