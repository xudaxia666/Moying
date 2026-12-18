using System.Security.Cryptography;
using System.Text;

namespace NTLauncher.Search;

// 会话归托盘所有，关闭搜索窗只取消查询；首次明确打开时才创建标记和索引。
internal sealed class SearchSession(SearchStorage storage, Func<SearchVolume[]> listVolumes) : IDisposable
{
    public static SearchSession ForLauncher()
    {
        // 与设置的安装范围一致，隔离便携副本、开发输出和临时测试目录。
        string install = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory).ToUpperInvariant();
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(install)))[..16];
        return new(new SearchStorage(Path.Combine(AppIdentity.DataDirectory, "Search", id)), SearchVolume.Connected);
    }

    private readonly System.Windows.Forms.Timer volumesTimer = new() { Interval = 3000 };
    private SearchIndex[] active = [];
    private readonly List<Task> stopping = [];
    private bool polling, disposed, started;
    private long generation;
    private SearchFolder[]? combined;
    private long combinedRevision = -1;
    private string failure = "";
    internal SearchOptions Options { get; private set; } = new();
    internal SearchVolume[] Available { get; private set; } = [];
    internal bool HasHistory => storage.Started;
    internal bool Scanning => !started || polling && active.Length == 0 || active.Any(i => i.Scanning);
    internal long Count => active.Sum(i => i.Count);
    internal long Revision => active.Aggregate(generation, (n, i) => n + i.Revision);
    internal string Status
    {
        get
        {
            if (failure.Length > 0) { return failure; }
            if (active.Length == 0) { return polling ? "正在检查磁盘…" : "没有可搜索的磁盘"; }
            var error = active.FirstOrDefault(i => i.Warning.Length > 0);
            if (error != null) { return $"{error.Volume.Root} {error.Warning}"; }
            if (Scanning) { return $"正在建索引 · 已收录 {Count:N0} 项，结果可能不完整"; }
            return (active.Any(i => i.Method == "NTFS") ? "NTFS 加速" : "本地索引") + $" · {Count:N0} 项";
        }
    }
    internal string Details => string.Join(Environment.NewLine, active.Select(i =>
        $"{i.Volume.Root}   {i.Method}   {i.Count:N0} 项   {(i.Scanning ? "索引中" : i.Warning.Length > 0 ? i.Warning : "就绪")}" +
        (i.Restricted == 0 ? "" : $" · 已跳过不可访问目录 {i.Restricted:N0} 次")));

    internal void Start()
    {
        if (disposed || started) { return; }
        Options = storage.Load();
        if (!HasHistory) { storage.Save(Options); }
        started = true;
        volumesTimer.Tick += Poll;
        volumesTimer.Start();
        Poll(null, EventArgs.Empty);
    }

    public void Configure(SearchOptions next, bool rebuild)
    {
        storage.Save(next);
        Options = next;
        generation += 1L << 40;
        foreach (var index in active) { StopIndex(index, false); }
        active = [];
        forceRebuild = rebuild;
        Poll(null, EventArgs.Empty);
    }

    private bool forceRebuild;
    private async void Poll(object? sender, EventArgs args)
    {
        if (polling || disposed) { return; }
        polling = true;
        long request = generation;
        try
        {
            var found = await Task.Run(listVolumes);
            if (disposed || request != generation) { return; }
            Available = found;
            if (combinedRevision != Revision) { combined = null; }
            var next = new List<SearchIndex>();
            foreach (var volume in found.Where(Options.Includes))
            {
                var current = Array.Find(active, i => i.Volume == volume);
                next.Add(current ?? new SearchIndex(storage, Options, volume, forceRebuild));
            }
            foreach (var old in active.Except(next)) { StopIndex(old, false); }
            if (!active.SequenceEqual(next))
            {
                active = next.ToArray();
                generation += 1L << 40;
                foreach (var item in active) { item.Start(); }
            }
            forceRebuild = false;
            failure = "";
        }
        catch (Exception e) { failure = "磁盘检查失败：" + e.GetBaseException().Message; }
        finally
        {
            polling = false;
            if (request != generation && active.Length == 0 && !disposed && forceRebuild) { Poll(null, EventArgs.Empty); }
        }
    }

    internal SearchFolder[] Snapshot()
    {
        if (active.Length == 1) { return active[0].Snapshot(); }
        // 只在挂载范围或目录内容变动后合并，连续输入不复制整机目录引用数组。
        long version = Revision;
        if (combined == null || combinedRevision != version)
        {
            combined = active.SelectMany(i => i.Snapshot()).ToArray();
            combinedRevision = version;
        }
        return combined;
    }

    public bool IsOnline(string path)
    {
        var current = Array.Find(active, i => SearchOptions.Under(path, i.Volume.Root));
        return current != null && listVolumes().Contains(current.Volume) && Options.Includes(current.Volume) &&
            !Options.Excluded.Any(p => SearchOptions.Under(path, p));
    }

    private void StopIndex(SearchIndex index, bool persist)
    {
        index.Stop(persist);
        stopping.RemoveAll(task => task.IsCompleted);
        stopping.Add(index.Completion);
        index.Dispose();
    }

    public void Dispose()
    {
        if (disposed) { return; }
        disposed = true;
        volumesTimer.Dispose();
        foreach (var item in active) { StopIndex(item, true); }
        active = [];
        // 只在真正退出时等待最后一次原子保存，超时保留上一份完整快照。
        try { Task.WaitAll(stopping.ToArray(), TimeSpan.FromSeconds(3)); }
        catch (AggregateException) { }
    }
}
