using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace NativeSearch;

// 沿用 tests/Search/EverythingComparison 的独立实例和查询窗口计时边界。
// 不控制桌面的默认实例，不调用安装、提权或在线检查入口。
internal static class Everything
{
    private delegate bool Callback(nint hwnd, nint state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Callback callback, nint state);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint hwnd, Callback callback, nint state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint h, StringBuilder name, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint h, StringBuilder title, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint SendMessageTimeout(nint h, uint message, nint w, string? value, int flags, int ms, out nint result);
    private static int Send(nint h, uint message, string? value = null)
    {
        if (SendMessageTimeout(h, message, 0, value, 2, 5000, out var result) == 0) { throw new InvalidDataException($"Windows message {message:X} error={Marshal.GetLastWin32Error()}"); }
        return (int)result;
    }
    private static (nint, nint, nint) Controls(int pid, bool requireReady = false)
    {
        nint edit = 0, list = 0, top = 0;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var owner);
            if (owner != pid) { return true; }
            if (requireReady)
            {
                var title = new StringBuilder(64);
                GetWindowText(h, title, title.Capacity);
                if (title.ToString() != "Moying search ready") { return true; }
            }
            nint input = 0, view = 0;
            EnumChildWindows(h, (child, _) =>
            {
                var name = new StringBuilder(80);
                GetClassName(child, name, name.Capacity);
                if ((name.ToString() == "Edit" || name.ToString().Contains(".EDIT.", StringComparison.OrdinalIgnoreCase)) && input == 0) { input = child; }
                if (name.ToString().Contains("SysListView32", StringComparison.OrdinalIgnoreCase)) { view = child; }
                return true;
            }, 0);
            if (input == 0 || view == 0) { return true; }
            edit = input; list = view; top = h; return false;
        }, 0);
        return (edit, list, top);
    }

    internal static void Run(string work, int rounds)
    {
        string exe = Path.Combine(work, "Everything.exe");
        // 二次核对真正启动的文件，基准不复用其他来源的同名程序。
        using var pinned = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        Program.Check(Convert.ToHexString(SHA256.HashData(pinned)) ==
            "F191F756996A14A11E5445FA7103D302EFD510CF2FBF920E6C0C8ED51D512E36", "便携程序校验失败");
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
            match_diacritics=1
            search_delay=0
            show_in_taskbar=0
            search_history_enabled=0
            run_history_enabled=0
            """);
        string instance = "MoyingBench" + Guid.NewGuid().ToString("N");
        ProcessStartInfo Start(params string[] args)
        {
            var info = new ProcessStartInfo(exe) { WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            foreach (string arg in new[] { "-instance", instance, "-config", ini }.Concat(args)) { info.ArgumentList.Add(arg); }
            return info;
        }
        int expected = Snapshot.Load(work, (_, _, _) => { });
        var sw = Stopwatch.StartNew();
        using var app = Process.Start(Start("-no-db", "-filelist", Path.Combine(work, "input.efu")))!;
        try
        {
            nint edit = 0, list = 0;
            while (sw.Elapsed.TotalSeconds < 90 && !app.HasExited)
            {
                (edit, list, _) = Controls(app.Id);
                if (list != 0 && Send(list, 0x1004) > 0) { break; }
                Thread.Sleep(50);
            }
            Program.Check(list != 0 && !app.HasExited, "Everything 未加载");
            int initial = Send(list, 0x1004);
            Program.Check(Math.Abs(initial - expected) < Math.Max(32, expected / 1000), "EFU 总数偏差过大");
            Console.WriteLine($"Everything {FileVersionInfo.GetVersionInfo(exe).FileVersion} rows={initial} source={expected} ms={sw.Elapsed.TotalMilliseconds:F1}");
            Program.Report(app, "loaded");
            Send(edit, 0x000C, "file:");
            Thread.Sleep(1000);
            Console.WriteLine($"Everything files={Send(list, 0x1004)}");
            Send(edit, 0x000C, @"path:regex:^[A-Z]:\\?$");
            Thread.Sleep(1000);
            Console.WriteLine($"Everything root matches={Send(list, 0x1004)}");
            Measure(app, edit, list, rounds, true, false);
            Measure(app, edit, list, rounds, true, true);
        }
        finally
        {
            if (!app.HasExited)
            {
                using var stop = Process.Start(Start("-exit"));
                stop?.WaitForExit(5000);
                if (!app.WaitForExit(10000)) { throw new InvalidOperationException("独立实例仍在运行"); }
            }
        }
    }

    internal static void CompareWindow(string work, int rounds, string engine)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(engine + "-window"); start.ArgumentList.Add(work);
        using var app = Process.Start(start)!;
        var t = Stopwatch.StartNew();
        nint top = 0;
        try
        {
            nint edit = 0, list = 0;
            while (!app.HasExited && t.Elapsed.TotalSeconds < 40)
            {
                (edit, list, top) = Controls(app.Id, true);
                if (list != 0 && Send(list, 0x1004) > 0) { break; }
                Thread.Sleep(50);
            }
            Program.Check(list != 0 && !app.HasExited, "未找到测试列表");
            Console.WriteLine($"{engine} window rows={Send(list, 0x1004)}");
            Program.Report(app, "window ready");
            Measure(app, edit, list, rounds, false, false);
            if (engine == "native") { Measure(app, edit, list, rounds, false, true); }
        }
        finally
        {
            if (!app.HasExited && top != 0) { Send(top, 0x10); }
            if (!app.WaitForExit(5000)) { throw new InvalidOperationException("测试窗口未正常退出"); }
        }
    }

    private static void Measure(Process app, nint edit, nint list, int rounds, bool external, bool namesOnly)
    {
        var sw = new Stopwatch();
        Console.WriteLine(namesOnly ? "NAME" : "FULL");
        var cases = Program.Cases;
        var expectedHits = new int[cases.Length];
        string Text(int i) => external ? (namesOnly ? cases[i].Text : cases[i].Everything) :
            (namesOnly ? "name|" : "full|") + cases[i].Text;
        int[] active = Enumerable.Range(0, cases.Length).Where(i => !namesOnly || !cases[i].Text.Contains('\\')).ToArray();
        // 先独立测定各查询的结果行数，以不同的相邻结果数排除上一轮已完成的列表。
        foreach (int k in active)
        {
            Send(edit, 0x000C, Text(k));
            if (external) { Thread.Sleep(700); }
            expectedHits[k] = Send(list, 0x1004);
            Console.WriteLine($"q{k} total={expectedHits[k]}");
        }
        Program.Check(active.Select(i => expectedHits[i]).Distinct().Count() > 1, "所有测试词结果数相同，请换用能命中的测试词");
        var times = cases.Select(_ => new List<double>()).ToArray();
        var ws = new List<double>(); var priv = new List<double>();
        foreach (var (i, measure) in Program.Schedule(rounds, namesOnly))
        {
            // 排除 node_modules 等目录后可能连续出现零命中。先切换到条数不同的查询，不计入本轮耗时。
            if (Send(list, 0x1004) == expectedHits[i])
            {
                int alternate = active.First(k => expectedHits[k] != expectedHits[i]);
                sw.Restart();
                Send(edit, 0x000C, Text(alternate));
                while (Send(list, 0x1004) != expectedHits[alternate])
                {
                    if (sw.Elapsed.TotalSeconds > 8) { throw new InvalidDataException("等待过渡查询超时"); }
                    Thread.Yield();
                }
                Send(list, 0);
            }
            sw.Restart();
            Send(edit, 0x000C, Text(i));
            while (Send(list, 0x1004) != expectedHits[i])
            {
                if (sw.Elapsed.TotalSeconds > 8) { throw new InvalidDataException($"计时超时 q{i}"); }
                Thread.Yield();
            }
            Send(list, 0);
            var elapsed = sw.Elapsed.TotalMilliseconds;
            if (measure)
            {
                times[i].Add(elapsed);
                var m = Program.Memory(app); ws.Add(m.Working); priv.Add(m.Private);
            }
        }
        foreach (int i in active) { Console.WriteLine($"q{i} total={expectedHits[i]} median/p95={Program.Timing(times[i])}"); }
        Console.WriteLine($"warm ws={Program.Median(ws):F1} private={Program.Median(priv):F1} all={Program.Timing(times.SelectMany(v => v).ToList())}");
        Program.Report(app, "warmEnd");
    }
}
