using System.Diagnostics;
using System.Globalization;
using System.Text;
using NTLauncher;
using NTLauncher.Search;

internal static partial class Program
{
    private static void Bench(string work, string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        // 固定的虚拟盘数据与 EFU 一一对应。排除造数据和导出清单的时间，不扫描用户文件。
        int groups = 20000, perGroup = 50;
        var random = new Random(1729);
        string[] pieces = ["Report_Monthly","AssetCatalogue","ChatComponent","DataProvider","document","application",
            "project_config","resource","项目资料","产品说明文档"];
        string[] suffix = [".xlsx", ".pdf", ".docx", ".png", ".jpg", ".cs", ".ts", ".java", ".json", ".log"];
        var session = new SearchSession(new SearchStorage(work), () => []);
        var index = new SearchIndex(new SearchStorage(work), new(), new SearchVolume(@"Q:\", "sample", false, false), useNative: false);
        typeof(SearchSession).GetField("active", Hidden)!.SetValue(session, new[] { index });
        var map = Field<Dictionary<string, SearchFolder>>(index, "groups");
        using var process = Process.GetCurrentProcess();
        long memory = GC.GetTotalMemory(true);
        long baseline = process.PrivateMemorySize64;
        DateTime date = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (int g = 0; g < groups; g++)
        {
            string dir = $@"Q:\Workspace\{(g % 200 == 31 ? "麒麟云" : "Release")}\Annual_{2018 + g % 9}\Project_{g:D5}\Attachment";
            var a = new IndexedName[perGroup];
            for (int j = 0; j < perGroup; j++)
            {
                int i = g * perGroup + j;
                string prefix = i % 1000 == 73 ? "采购合同" : i % 1000 == 74 ? "Invoice" : pieces[random.Next(pieces.Length)];
                a[j] = new IndexedName($"{prefix}_{i:X8}{suffix[random.Next(suffix.Length)]}", false, date.AddSeconds(i).Ticks);
            }
            map.Add(dir, new SearchFolder(dir, a));
        }
        var catalog = index.Snapshot();
        typeof(SearchIndex).GetField("count", Hidden)!.SetValue(index, 1000000L);
        typeof(SearchIndex).GetField("scanning", Hidden)!.SetValue(index, false);
        typeof(SearchSession).GetField("started", Hidden)!.SetValue(session, true);
        Console.WriteLine($"N={groups * perGroup} folders={groups} catalog heap delta={(GC.GetTotalMemory(true) - memory) / 1048576d:F2} MiB");
        int pos = Array.IndexOf(args, "--efu");
        if (pos >= 0)
        {
            using var output = new StreamWriter(new FileStream(args[pos + 1], FileMode.CreateNew), new UTF8Encoding(true), 65536);
            output.WriteLine("Filename,Size,Date Modified,Date Created,Attributes");
            foreach (var folder in catalog)
            {
                foreach (var f in folder.Entries)
                {
                    output.WriteLine($"\"{folder.Path}\\{f.Name}\",1024,{new DateTime(f.Ticks, DateTimeKind.Utc).ToFileTimeUtc()},,32");
                }
            }
            Console.WriteLine("EFU complete");
        }

        var storage = new SearchStorage(work);
        var disk = new SearchVolume(@"Q:\", "benchmark", false, false);
        var t = Stopwatch.StartNew();
        storage.Write(disk, new(), catalog, default, default);
        Console.WriteLine($"snapshot save={t.Elapsed.TotalMilliseconds:F1} ms bytes={new FileInfo(Path.Combine(work, "benchmark.idx")).Length}");
        t.Restart();
        int loaded = 0;
        storage.Read(disk, new(), g => loaded += g.Entries.Length, default);
        Console.WriteLine($"deserialize without ACL checks={t.Elapsed.TotalMilliseconds:F1} ms loaded={loaded}");
        Check(loaded == 1000000, "完整快照");
        using var form = new SearchForm(session, UiFontSize.Standard) { ShowInTaskbar = false, Opacity = 0.01 };
        form.Reveal();
        var input = Field<TextBox>(form, "input");
        var list = Field<SearchList>(form, "list");
        bool Waiting() => Field<bool>(form, "waiting");
        Until(() => !Waiting(), "首次查询");
        string[] words = ["invoice", "合同", ".pdf", "a", "麒麟云", "zzqxyz", "合同 .pdf"];
        (int NameCount, int Count)[] expected = [(1000, 1000), (1000, 1000), (100010, 100010), (608711, 1000000), (0, 5000), (0, 0), (99, 99)];
        var first = words.Select(_ => new List<double>()).ToArray();
        var all = words.Select(_ => new List<double>()).ToArray();
        int repeats = args.Contains("--quick") ? 4 : 50;
        for (int round = -4; round < repeats; round++)
        {
            for (int i = 0; i < words.Length; i++)
            {
                double initial = 0;
                t.Restart();
                input.Text = words[i];
                // 等到正常结果列表完成对应一帧重绘，并单独记录所有路径补齐的时间。
                while (Waiting())
                {
                    Application.DoEvents();
                    if (initial == 0 && list.ResultCount > 0)
                    {
                        list.Update();
                        initial = t.Elapsed.TotalMilliseconds;
                    }
                    if (t.ElapsedMilliseconds > 5000) { throw new TimeoutException(); }
                    Thread.Yield();
                }
                list.Update();
                double elapsed = t.Elapsed.TotalMilliseconds;
                if (list.NameCount != expected[i].NameCount || list.ResultCount != expected[i].Count) { throw new InvalidDataException(words[i]); }
                if (round >= 0) { first[i].Add(initial == 0 ? elapsed : initial); all[i].Add(elapsed); }
            }
        }
        for (int i = 0; i < words.Length; i++)
        {
            Console.WriteLine($"{words[i]} names={expected[i].NameCount} total={expected[i].Count} first={Percentiles(first[i])} complete={Percentiles(all[i])}");
        }
        var opening = new List<double>();
        for (int n = 0; n < repeats; n++)
        {
            form.Hide();
            t.Restart();
            form.Reveal();
            if (!input.CanSelect || !form.Visible) { throw new Exception("窗口未就绪"); }
            opening.Add(t.Elapsed.TotalMilliseconds);
            Until(() => !Waiting(), "等待本轮搜索");
        }
        form.Hide();
        Console.WriteLine($"reuse window until input selectable={Percentiles(opening)}");
        Console.WriteLine($"retained heap delta={(GC.GetTotalMemory(true) - memory) / 1048576d:F2} MiB");
        process.Refresh();
        Console.WriteLine($"process private delta={(process.PrivateMemorySize64 - baseline) / 1048576d:F2} MiB (includes WinForms and test allocations)");
        session.Dispose();
    }

    private static string Percentiles(List<double> items)
    {
        items.Sort();
        int mid = items.Count / 2;
        return $"{(items[mid] + items[mid - 1]) / 2:F2}/{items[(int)Math.Ceiling(.95 * items.Count) - 1]:F2} ms";
    }
}
