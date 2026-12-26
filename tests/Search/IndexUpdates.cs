using NTLauncher;
using NTLauncher.Search;

internal static partial class Program
{
    private static void IndexUpdates(string work, string? imageDir = null)
    {
        string root = Directory.CreateDirectory(Path.Combine(work, "更新测试")).FullName;
        var storage = new SearchStorage(Path.Combine(work, "update-cache"));
        Directory.CreateDirectory(storage.DirectoryPath);
        var config = Path.Combine(storage.DirectoryPath, "options.json");
        File.WriteAllText(config, """{"Fast":false,"PortableIds":[],"Excluded":[]}""");
        Check(storage.Load().UpdateIntervalSeconds == 0, "旧配置兼容实时模式");
        var volume = new SearchVolume(root, "updates", false, false);
        File.WriteAllText(Path.Combine(root, "原始.txt"), "");
        using var session = new SearchSession(storage, () => [volume]);
        session.Start();
        Until(() => !session.Scanning && session.Count == 1, "等待初次索引");
        using var form = new SearchForm(session, UiFontSize.Standard) { Opacity = 0, ShowInTaskbar = false };
        form.Show();
        var list = Field<SearchList>(form, "list");
        var status = Field<Label>(form, "status");
        Until(() => list.ResultCount == 1 && !Field<bool>(form, "waiting"), "等待首次结果");
        int flashes = 0;
        status.TextChanged += (_, _) => { if (status.Text.Contains("正在匹配路径")) { flashes++; } };
        File.WriteAllText(Path.Combine(root, "新增.txt"), "");
        Until(() => list.ResultCount == 2, "空搜索未自动更新");
        var prior = Field<SearchIndex[]>(session, "active").Single();
        session.Configure(storage.Load(), false);
        bool reused = ReferenceEquals(prior, Field<SearchIndex[]>(session, "active").SingleOrDefault());
        Console.WriteLine($"后台匹配提示次数={flashes} 重复保存保留索引={reused}");
        Check(flashes == 0 && reused, "文件变化静默刷新，保存相同设置复用索引");
        Check(!File.Exists(config + ".bak"), "相同配置不重复写盘");
        var input = Field<TextBox>(form, "input");
        input.Text = "新增";
        Until(() => list.ResultCount == 1 && !Field<bool>(form, "waiting"), "快速查询");
        File.WriteAllText(Path.Combine(root, "新增2.txt"), "");
        Until(() => list.ResultCount == 2, "带关键词刷新结果");
        Check(flashes == 0, "快速检索与带关键词的后台更新不显示匹配提示");

        using (var panel = new SearchPreferences(session, UiFonts.For(UiFontSize.Standard)))
        {
            panel.Opacity = 0;
            panel.Show(form);
            Application.DoEvents();
            Field<Button>(panel, "updateTab").PerformClick();
            var mode = Field<SettingsChoice<SearchPreferences.UpdateMode>>(panel, "mode");
            var unit = Field<SettingsChoice<SearchPreferences.IntervalUnit>>(panel, "unit");
            var interval = Field<NumericUpDown>(panel, "interval");
            Check(mode.Value == SearchPreferences.UpdateMode.Realtime && !interval.Visible, "实时模式隐藏时间输入");
            mode.Value = SearchPreferences.UpdateMode.Periodic;
            unit.Value = SearchPreferences.IntervalUnit.Hours;
            Check(interval.Maximum == 24 && interval.Visible, "小时上限为一天");
            unit.Value = SearchPreferences.IntervalUnit.Minutes;
            interval.Value = 17;
            SaveImage(panel, imageDir, "interval");
            Field<Button>(panel, "save").PerformClick();
            Check(!panel.ScopeChanged && storage.Load().UpdateIntervalSeconds == 1020 &&
                prior.UpdateIntervalSeconds == 1020 && ReferenceEquals(prior, Field<SearchIndex[]>(session, "active").Single()),
                "正常设置入口保存自定义 17 分钟，热更新现有卷");
            panel.Close();
        }
        using (var panel = new SearchPreferences(session, UiFonts.For(UiFontSize.ExtraLarge)))
        {
            panel.Opacity = 0;
            panel.Show(form);
            Application.DoEvents();
            Field<Button>(panel, "updateTab").PerformClick();
            Check(Field<Button>(panel, "unit").Text == "分钟" && Field<NumericUpDown>(panel, "interval").Value == 17,
                "重开设置还原自定义周期");
            SaveImage(panel, imageDir, "interval-xl");
            panel.Close();
        }
        for (int i = 0; i < 80; i++) { File.WriteAllText(Path.Combine(root, $"新增批量{i}.txt"), i.ToString()); }
        Thread.Sleep(550);
        Application.DoEvents();
        Check(list.ResultCount == 2 && session.Count == 3, "长周期内暂缓普通写入");
        session.Configure(session.Options with { UpdateIntervalSeconds = 2 }, false);
        Until(() => list.ResultCount == 82, "更改周期后待处理目录不能丢失");
        Check(flashes == 0 && session.Count == 83, "按秒合并批量写入，不闪动");
        var fast = session.Options with { UpdateIntervalSeconds = 0 };
        session.Configure(fast, false);
        File.Delete(Path.Combine(root, "原始.txt"));
        Until(() => session.Count == 82, "切回实时后处理删除");
        session.Configure(fast, true);
        Until(() => !session.Scanning && session.Count == 82, "显式重新建库完成");
        Check(!ReferenceEquals(prior, Field<SearchIndex[]>(session, "active").Single()), "相同配置仍可显式重新建库");
        form.Hide();
        Recovery(work);
    }

    private sealed class IndexClock : TimeProvider
    {
        private long now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref now);
        public void Advance(int seconds) => Interlocked.Add(ref now, seconds * 1000L);
    }

    private static void Recovery(string work)
    {
        string root = Directory.CreateDirectory(Path.Combine(work, "模拟卷")).FullName;
        var storage = new SearchStorage(Path.Combine(work, "retry-cache"));
        var volume = new SearchVolume(root, "retry", false, true);
        var clock = new IndexClock();
        var options = new SearchOptions { Fast = true };
        var initial = Path.Combine(root, "敏感名称.txt");
        File.WriteAllText(initial, "a");
        string log = Path.Combine(storage.DirectoryPath, "index.log");
        string cache = Path.Combine(storage.DirectoryPath, "retry.idx");
        int calls = 0;
        using var index = new SearchIndex(storage, options, volume)
        {
            Clock = clock,
            Fetch = (_, _, _) => Interlocked.Increment(ref calls) switch
            {
                1 => throw new TimeoutException(initial),
                2 => throw new EndOfStreamException(initial),
                _ => new DirectoryUpdate(true, new(3, 45), [root])
            }
        };
        index.Start();
        try
        {
            Until(() => !index.Scanning && File.Exists(cache), "普通回退建库");
            Check(index.Count == 1 && index.Method == "普通" && index.Warning.Contains("超时"), "请求超时仍可搜索且可查原因");
            var saved = File.GetLastWriteTimeUtc(cache);
            File.WriteAllText(Path.Combine(root, "第二个.txt"), "");
            Until(() => index.Count == 2, "降级期间普通索引仍能更新");
            long revision = index.Revision;
            clock.Advance(30);
            Until(() => index.Warning.Contains("完整数据"), "等待第一次自动重试");
            clock.Advance(59);
            Thread.Sleep(400);
            Check(calls == 2 && index.Revision == revision && !index.Scanning, "重试失败退避，不重复扫描普通卷");
            clock.Advance(1);
            Until(() => index.Method == "NTFS" && index.Warning.Length == 0 &&
                File.ReadAllText(log).Contains("已恢复"), "等待自动恢复");
            string diagnostic = File.ReadAllText(log);
            Check(calls == 3 && diagnostic.Contains("TimeoutException") && diagnostic.Contains("EndOfStreamException") &&
                !diagnostic.Contains("敏感名称") && !diagnostic.Contains(work), "两次模拟失败后自动恢复，日志不含路径或文件名");
            Check(File.GetLastWriteTimeUtc(cache) == saved, "变更后 90 秒内不重写整卷缓存");
            clock.Advance(810);
            Until(() => File.GetLastWriteTimeUtc(cache) > saved, "等待合并保存");
            Check(storage.Read(volume, options, _ => { }, default) == new JournalPoint(3, 45), "合并保存时写入已恢复的有效游标");
        }
        finally
        {
            index.Stop(false);
            index.Completion.Wait(TimeSpan.FromSeconds(5));
        }
    }
}
