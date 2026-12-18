using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Globalization;

internal static partial class Program
{
    private delegate bool EnumCallback(nint handle, nint data);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumCallback cb, nint state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumCallback cb, nint state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint handle, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint handle, StringBuilder name, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint handle, uint id, nint w, string? value,
        int flags, int timeout, out nint result);
    private static int Send(nint handle, uint id, string? text = null)
    {
        if (SendMessageTimeout(handle, id, 0, text, 2, 3000, out var result) == 0) { throw new TimeoutException("窗口无响应"); }
        return (int)result;
    }
    private static string ClassName(nint hwnd)
    {
        var name = new StringBuilder(256);
        GetClassName(hwnd, name, name.Capacity);
        return name.ToString();
    }

    // 仅使用经校验的便携版和同一份离线清单，不调用默认实例，不注册服务或索引本机卷。
    private static void Compare(string work, string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string dir = Path.GetFullPath(args[1]);
        string exe = Path.Combine(work, "Everything.exe");
        File.Copy(Path.Combine(dir, "Everything.exe"), exe);
        string efu = Path.Combine(dir, "million.efu");
        if (!File.Exists(efu)) { throw new FileNotFoundException(efu); }
        string ini = Path.Combine(work, "Everything.ini");
        File.WriteAllText(ini, """
            [Everything]
            app_data=0
            run_as_admin=0
            check_for_updates_on_startup=0
            auto_include_fixed_volumes=0
            auto_include_fixed_refs_volumes=0
            auto_include_removable_volumes=0
            auto_include_removable_refs_volumes=0
            show_tray_icon=0
            search_as_you_type=1
            search_delay=0
            show_in_taskbar=0
            """);
        string instance = "MoyingBench" + Guid.NewGuid().ToString("N");
        ProcessStartInfo Start(params string[] parameters)
        {
            var info = new ProcessStartInfo(exe)
            {
                WorkingDirectory = work,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true
            };
            foreach (string item in new[] { "-instance", instance, "-config", ini }.Concat(parameters)) { info.ArgumentList.Add(item); }
            return info;
        }
        using var app = Process.Start(Start("-no-db", "-filelist", efu))!;
        try
        {
            nint edit = 0, list = 0;
            string observed = "";
            var clock = Stopwatch.StartNew();
            while ((edit == 0 || list == 0) && clock.ElapsedMilliseconds < 12000 && !app.HasExited)
            {
                Thread.Sleep(100);
                var classes = new List<string>();
                EnumWindows((h, _) =>
                {
                    GetWindowThreadProcessId(h, out var pid);
                    if (pid != app.Id) { return true; }
                    classes.Add(ClassName(h));
                    nint candidate = 0, view = 0;
                    EnumChildWindows(h, (child, _) =>
                    {
                        string cls = ClassName(child);
                        classes.Add(cls);
                        if (cls == "Edit" && candidate == 0) { candidate = child; }
                        if (cls == "SysListView32") { view = child; }
                        return true;
                    }, 0);
                    if (candidate != 0 && view != 0) { edit = candidate; list = view; return false; }
                    return true;
                }, 0);
                observed = string.Join(',', classes.Distinct());
            }
            Console.WriteLine(observed);
            if (edit == 0 || list == 0) { throw new InvalidOperationException("未发现独立 Everything 查询窗口"); }
            const uint count = 0x1004, setText = 0x000C;
            Until(() => Send(list, count) > 0, "离线清单为空", 10000);
            Console.WriteLine("initial count=" + Send(list, count));
            Send(edit, setText, "file:");
            Thread.Sleep(300);
            Console.WriteLine("file count=" + Send(list, count));
            Until(() => Send(list, count) == 1000000, "离线文件表行数不匹配", 2000);
            Console.WriteLine("Everything " + FileVersionInfo.GetVersionInfo(exe).FileVersion + " EFU loaded=" + clock.ElapsedMilliseconds + " ms");
            var cases = new (string word, int n)[] { ("invoice",1000),(".pdf",100010),("合同",1000),("a",608711),
                ("path:麒麟云",5000),("zzqxyz",0),("合同 .pdf",99),("path:a",1000000) };
            var data = cases.Select(_ => new List<double>()).ToArray();
            int loops = args.Contains("--quick") ? 4 : 50;
            for (int n = -4; n < loops; n++)
            {
                for (int i = 0; i < cases.Length; i++)
                {
                    var c = cases[i];
                    clock.Restart();
                    Send(edit, setText, "file: " + c.word);
                    while (Send(list, count) != c.n)
                    {
                        if (clock.ElapsedMilliseconds > 3000) { throw new Exception($"查询 {c.word} 预计 {c.n} 行，实际 {Send(list, count)}"); }
                        Thread.Yield();
                    }
                    // WM_NULL 确认结果控件可响应；这项与屏幕合成、逐像素可见时间分开。
                    Send(list, 0);
                    if (n >= 0) { data[i].Add(clock.Elapsed.TotalMilliseconds); }
                }
            }
            for (int i = 0; i < data.Length; i++) { Console.WriteLine($"{cases[i].word} {cases[i].n} {Percentiles(data[i])}"); }
            app.Refresh();
            Console.WriteLine($"Private={app.PrivateMemorySize64 / 1048576d:F2} MiB Working={app.WorkingSet64 / 1048576d:F2} MiB");
        }
        finally
        {
            if (!app.HasExited)
            {
                using var close = Process.Start(Start("-exit"));
                close?.WaitForExit(3000);
                if (!app.WaitForExit(3000)) { app.Kill(); app.WaitForExit(3000); }
            }
        }
    }
}
