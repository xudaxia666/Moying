using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Security.Cryptography;
using System.Text;
using NTLauncher;
using NTLauncher.Search;

internal static partial class Program
{
    private sealed class StageListener : EventListener
    {
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Moying-FileSearch") { EnableEvents(source, EventLevel.Informational); }
        }
        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventId == 2 && e.Payload != null)
            {
                Console.WriteLine("load/reconcile/drain/save (ms) and rows=" + string.Join("/", e.Payload));
            }
            if (e.EventId == 0) { Console.WriteLine("EventSource error: " + e.Message); }
        }
    }
    // 仅显式 --real-search 时复制调用者指定的已安装实例的缓存。读写校验、删除都在私有测试目录。
    private static void RealSearch(string work, string install)
    {
        string app = Path.TrimEndingDirectorySeparator(Path.GetFullPath(install));
        if (!File.Exists(Path.Combine(app, "Moying.dll"))) { throw new InvalidOperationException("缺少已安装的墨影"); }
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(app.ToUpperInvariant())))[..16];
        var source = new SearchStorage(Path.Combine(AppIdentity.DataDirectory, "Search", key));
        if (!source.Started) { throw new InvalidOperationException("无可用索引"); }
        var storage = new SearchStorage(Path.Combine(work, "real-cache"));
        var options = source.Load();
        storage.Save(options);
        var volumes = SearchVolume.Connected().Where(x => !x.Portable && options.Includes(x)).ToArray();
        foreach (var v in volumes)
        {
            string name = v.Id + ".idx";
            File.Copy(Path.Combine(source.DirectoryPath, name), Path.Combine(storage.DirectoryPath, name));
        }
        using var events = new StageListener();
        var timer = Stopwatch.StartNew();
        using var session = new SearchSession(storage, () => SearchVolume.Connected().Where(x => volumes.Contains(x)).ToArray());
        using var process = Process.GetCurrentProcess();
        void Memory(string phase)
        {
            process.Refresh();
            Console.WriteLine($"{phase} ws={process.WorkingSet64 / 1048576d:F1} private={process.PrivateMemorySize64 / 1048576d:F1} peak={process.PeakWorkingSet64 / 1048576d:F1} MiB");
        }
        Memory("before");
        var before = DateTime.UtcNow;
        session.Start();
        Until(() => !session.Scanning && session.Count > 0, "真实缓存加载超时", 240000);
        var active = Field<SearchIndex[]>(session, "active");
        Console.WriteLine($"ready {timer.Elapsed.TotalSeconds:F1}s rows={session.Count} drives={active.Length} mode={string.Join("/", active.Select(v => v.Method))}");
        Check(active.Length == volumes.Length && active.All(i => i.Native != null && i.Warning == "") &&
            active.All(i => Field<Dictionary<string, SearchFolder>>(i, "groups").Count == 0), "真实卷使用原生引擎，托管端无常驻目录副本");
        Until(() => volumes.All(v => File.GetLastWriteTimeUtc(Path.Combine(storage.DirectoryPath, v.Id + ".idx")) > before),
            "等待各卷原生保存", 60000);
        Memory("ready");
        using var window = new SearchForm(session, UiFontSize.Standard) { Opacity = 0, ShowInTaskbar = false };
        window.Show();
        var input = Field<TextBox>(window, "input");
        var list = Field<SearchList>(window, "list");
        Until(() => list.ResultCount > 0 && !Field<bool>(window, "waiting"), "真实搜索窗口首次加载", 30000);
        string[] terms = ["合同", "*.pdf", "node_modules", "a", "Moying", "zzqxyzk44133", @"\src\", "合同 .pdf"];
        var times = terms.Select(_ => new List<double>()).ToArray();
        var totals = new int[terms.Length];
        var order = Enumerable.Range(0, terms.Length).ToArray();
        var random = new Random(1218);
        int last = -1;
        for (int round = -3; round < 20; round++)
        {
            random.Shuffle(order);
            if (order[0] == last) { (order[0], order[1]) = (order[1], order[0]); }
            foreach (int i in order)
            {
                var t = Stopwatch.StartNew();
                input.Text = terms[i];
                while (Field<bool>(window, "waiting"))
                {
                    Application.DoEvents();
                    if (t.Elapsed.TotalSeconds > 10) { throw new TimeoutException("检索超时"); }
                    Thread.Yield();
                }
                list.Update();
                double ms = t.Elapsed.TotalMilliseconds;
                if (Field<ISearchRows>(list, "rows") is not NativeRows) { throw new Exception("未使用 Rust 查询"); }
                if (round >= 0) { times[i].Add(ms); }
                totals[i] = list.ResultCount;
                last = i;
            }
        }
        for (int i = 0; i < terms.Length; i++) { Console.WriteLine($"q{i} count={totals[i]} median/p95={Percentiles(times[i])}"); }
        Console.WriteLine("all median/p95=" + Percentiles(times.SelectMany(x => x).ToList()));
        Memory("queries");
        input.Text = "";
        Until(() => !Field<bool>(window, "waiting"), "等待空搜索");
        var warm = Stopwatch.StartNew();
        while (warm.Elapsed.TotalSeconds < 8) { Application.DoEvents(); Thread.Sleep(10); }
        Memory("idle");
        window.Dispose();
        session.Disable();
        Until(() => active.All(v => v.Released.IsCompleted && v.Native!.IsClosed), "等待原生索引释放", 10000);
        Thread.Sleep(1500);
        Memory("disabled");
    }
}
