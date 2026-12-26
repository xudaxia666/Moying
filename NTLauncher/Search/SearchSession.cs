using System.Security.Cryptography;
using System.Text;

namespace NTLauncher.Search;

// 会话归托盘所有，关闭搜索窗只取消查询；首次明确打开时才创建标记和索引。
internal sealed class SearchSession(SearchStorage storage, Func<SearchVolume[]> listVolumes, Func<string[]>? defaults = null) : IDisposable
{
    public static SearchSession ForLauncher()
    {
        // 与设置的安装范围一致，隔离便携副本、开发输出和临时测试目录。
        string install = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory).ToUpperInvariant();
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(install)))[..16];
        return new(new SearchStorage(Path.Combine(AppIdentity.DataDirectory, "Search", id)), SearchVolume.Connected, SearchExclusions.Defaults);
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
    internal long Generation => generation;
    internal bool Started => started;
    internal bool Clearing { get; private set; }
    internal Task<long> CacheSizeAsync() => Task.Run(() => storage.CacheBytes());

    internal async Task<long> ClearCacheAsync()
    {
        if (Clearing || disposed) { throw new InvalidOperationException("当前无法清理索引。"); }
        Clearing = true;
        try
        {
            // 必须等已取消的卷扫描和写盘任务全部退出，否则旧快照可能在清理后再次写回。
            Disable();
            await Task.WhenAll(stopping);
            return await Task.Run(() => storage.CacheBytes(remove: true));
        }
        finally { Clearing = false; }
    }
    internal bool Scanning => !started || polling && active.Length == 0 || active.Any(i => i.Scanning);
    internal long Count => active.Sum(i => i.Count);
    internal long Revision => active.Aggregate(generation, (n, i) => n + i.Revision);
    internal string Status
    {
        get
        {
            if (!started) { return "文件搜索未启动"; }
            if (failure.Length > 0) { return failure; }
            if (active.Length == 0) { return polling ? "正在检查磁盘…" : "没有可搜索的磁盘"; }
            var error = active.FirstOrDefault(i => i.Warning.Length > 0);
            if (error != null) { return $"{error.Volume.Root} {error.Warning}"; }
            if (Scanning) { return $"正在建索引 · 已收录 {Count:N0} 项，结果可能不完整"; }
            return (active.Any(i => i.Method == "NTFS") ? "NTFS 加速" : "本地索引") + $" · {Count:N0} 项";
        }
    }
    internal readonly record struct VolumeStatus(string Root, string Engine, long Count, string State, bool Ready)
    {
        public override string ToString() => $"{Root}   {Engine}   {Count:N0} 项   {State}";
    }

    // 只把当前可显示的卷状态交给窗口，不让设置页持有已拔出磁盘的索引句柄。
    internal IEnumerable<VolumeStatus> VolumeStatuses => active.Select(i => new VolumeStatus(
        i.Volume.Root, $"{i.Method} · {(i.Native != null ? "Rust" : "兼容模式")}", i.Count,
        (i.Scanning ? "索引中" : i.Warning.Length > 0 ? i.Warning : "就绪") +
        (i.Restricted == 0 ? "" : $" · 已跳过不可访问目录 {i.Restricted:N0} 次"),
        !i.Scanning && i.Warning.Length == 0));
    internal string Details => string.Join(Environment.NewLine, VolumeStatuses);

    internal void Start()
    {
        if (Clearing) { throw new InvalidOperationException("正在清理索引，请稍后打开文件搜索。"); }
        if (disposed || started) { return; }
        Options = storage.Load();
        if (defaults != null && !Options.ExclusionsInitialized && !Options.ExclusionPaths().Any())
        {
            // 仅在首次搜索或尚未配置过排除项的旧版上初始化。已有自定义列表不会被改写。
            Options = Options.WithExclusions(defaults());
            storage.Save(Options);
        }
        else if (!HasHistory) { storage.Save(Options); }
        started = true;
        volumesTimer.Tick += Poll;
        volumesTimer.Start();
        Poll(null, EventArgs.Empty);
    }

    public void Configure(SearchOptions next, bool rebuild)
    {
        if (!started || disposed) { throw new InvalidOperationException("文件搜索已关闭"); }
        bool sameScope = Options.SameScope(next);
        // 缓存范围签名沿用原有路径顺序，避免仅调整周期时因等价路径重排导致下次冷启动。
        if (sameScope) { next = Options with { UpdateIntervalSeconds = next.UpdateIntervalSeconds }; }
        bool changed = !sameScope || Options.UpdateIntervalSeconds != next.UpdateIntervalSeconds;
        if (!changed && !rebuild) { return; }
        if (changed) { storage.Save(next); }
        Options = next;
        // 仅改周期时保留正在处理的请求、待更新目录、卷游标和搜索结果。
        if (sameScope && !rebuild)
        {
            foreach (var index in active) { index.UpdateIntervalSeconds = next.UpdateIntervalSeconds; }
            return;
        }
        generation += 1L << 40;
        foreach (var index in active) { StopIndex(index, false); }
        active = [];
        forceRebuild = rebuild;
        Poll(null, EventArgs.Empty);
    }

    private bool forceRebuild;
    private async void Poll(object? sender, EventArgs args)
    {
        if (polling || disposed || !started) { return; }
        polling = true;
        long request = generation;
        try
        {
            var found = await Task.Run(listVolumes);
            if (disposed || !started || request != generation) { return; }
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
        catch (Exception e)
        {
            if (!disposed && started && request == generation) { failure = "磁盘检查失败：" + e.GetBaseException().Message; }
        }
        finally
        {
            polling = false;
            if (request != generation && active.Length == 0 && !disposed && started) { Poll(null, EventArgs.Empty); }
        }
    }

    // 在 UI 线程固定卷集合，随后在工作线程查询。与旧版相同，先按名称再按路径显示命中。
    internal Func<ISearchRows> PrepareQuery(string text, SearchKind kind, CancellationToken token, Action<SearchRows>? first = null)
    {
        if (active.Length > 0 && active.All(i => i.Native != null))
        {
            var view = new NativeRows(active);
            return () => view.Run(text, kind, token);
        }
        var snapshot = Snapshot();
        var query = new FileQuery(text, kind);
        return () => query.Run(snapshot, token, first);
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
            !new SearchExclusions(Options).Matches(path);
    }

    private void StopIndex(SearchIndex index, bool persist)
    {
        index.Stop(persist);
        stopping.RemoveAll(task => task.IsCompleted);
        index.Dispose();
        stopping.Add(index.Released);
    }

    internal void Disable()
    {
        if (!started || disposed) { return; }
        // 先作废未返回的磁盘探测和旧查询，再切断所有活跃引用。保留磁盘快照，下次按 USN 补查。
        started = false;
        generation += 1L << 40;
        volumesTimer.Stop();
        volumesTimer.Tick -= Poll;
        var previous = active;
        active = [];
        combined = null;
        combinedRevision = -1;
        Available = [];
        forceRebuild = false;
        failure = "";
        foreach (var index in previous) { StopIndex(index, false); }
        // 仅在明确关闭功能并且原生句柄已释放时清理大型临时缓冲。快速再次开启则跳过旧会话的回收。
        long disabled = generation;
        _ = Task.WhenAll(stopping).ContinueWith(_ =>
        {
            if (Interlocked.Read(ref generation) == disabled && !Volatile.Read(ref started) &&
                GC.GetTotalMemory(false) > 32L * 1024 * 1024)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
            }
        }, TaskScheduler.Default);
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
