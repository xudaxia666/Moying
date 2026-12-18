using System.Collections.Concurrent;
using System.Diagnostics;

namespace NTLauncher.Search;

// 可见快照按目录替换，不在 UI 线程遍历磁盘。查询一次只持有一个版本，避免目录改名时拼出错误路径。
internal sealed class SearchIndex(SearchStorage storage, SearchOptions options, SearchVolume volume, bool rebuild = false,
    bool useNative = true) : IDisposable
{
    internal NativeCatalog? Native { get; } = useNative && NativeCatalog.Available ? new NativeCatalog() : null;
    private readonly object gate = new();
    private readonly Dictionary<string, SearchFolder> groups = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> dirty = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> securityDirty = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stop = new();
    private FileSystemWatcher? watcher, securityWatcher;
    private SearchFolder[]? frozen;
    private long revision, count;
    private int inaccessible;
    private int reset, stopped;
    private volatile bool scanning = true;
    private volatile string warning = "";
    private volatile string accelerationWarning = "";
    private volatile string method = "普通";
    private int retrySeconds;
    private long lastFailure;
    internal volatile int UpdateIntervalSeconds = options.UpdateIntervalSeconds;
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    internal Func<SearchVolume, JournalPoint, CancellationToken, DirectoryUpdate> Fetch { get; init; } = IndexClient.Fetch;
    private JournalPoint journal;
    private Task? loop;
    private readonly EnumerationOptions enumeration = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        BufferSize = 65536,
        ReturnSpecialDirectories = false
    };

    public SearchVolume Volume => volume;
    public bool Scanning => scanning;
    public long Count => Native?.Count ?? Interlocked.Read(ref count);
    public long Revision => Interlocked.Read(ref revision) + (Native?.Revision ?? 0);
    public string Warning => warning.Length > 0 ? warning : accelerationWarning;
    public int Restricted => Volatile.Read(ref inaccessible);
    public string Method => method;
    public Task Completion => loop ?? Task.CompletedTask;
    internal Task Released { get; private set; } = Task.CompletedTask;
    public void Start() => loop ??= Task.Run(Run);
    public SearchFolder[] Snapshot()
    {
        if (Native != null) { throw new InvalidOperationException("原生索引只允许分页读取"); }
        lock (gate) { return frozen ??= groups.Values.ToArray(); }
    }
    private bool Contains(string path)
    {
        if (Native != null) { return Native.Contains(path); }
        lock (gate) { return groups.ContainsKey(path); }
    }

    private readonly SearchExclusions exclusions = new(options);
    private bool Excluded(string path) => SearchOptions.Under(path, storage.DirectoryPath) || exclusions.Matches(path);

    private void Put(SearchFolder folder)
    {
        if (Native != null) { Native.Put(folder); return; }
        lock (gate)
        {
            groups.TryGetValue(folder.Path, out var before);
            if (before != null && before.Entries.AsSpan().SequenceEqual(folder.Entries)) { return; }
            groups[folder.Path] = folder;
            Interlocked.Add(ref count, folder.Entries.Length - (before?.Entries.Length ?? 0));
            frozen = null;
            Interlocked.Increment(ref revision);
        }
    }

    private void Drop(string root)
    {
        if (Native != null) { Native.Drop(root); return; }
        lock (gate)
        {
            foreach (var path in groups.Keys.Where(p => SearchOptions.Under(p, root)).ToArray())
            {
                Interlocked.Add(ref count, -groups[path].Entries.Length);
                groups.Remove(path);
                frozen = null;
                Interlocked.Increment(ref revision);
            }
        }
    }

    private static bool DiskError(Exception e) => e is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    // 始终使用当前用户的目录枚举读取真实名称、硬链接别名和最后写入时间；不递归进入联接点。
    private SearchFolder? ReadFolder(string path, CancellationToken token, Action<string>? descend = null)
    {
        try
        {
            if (Excluded(path)) { return null; }
            var dir = new DirectoryInfo(path);
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) { return null; }
            var items = new List<IndexedName>();
            foreach (var file in dir.EnumerateFileSystemInfos("*", enumeration))
            {
                token.ThrowIfCancellationRequested();
                bool child = file is DirectoryInfo;
                if ((child || path == volume.Root) && Excluded(file.FullName)) { continue; }
                items.Add(new IndexedName(file.Name, child, file.LastWriteTimeUtc.Ticks));
                if (child && (file.Attributes & FileAttributes.ReparsePoint) == 0) { descend?.Invoke(file.FullName); }
            }
            return new SearchFolder(path, items.ToArray());
        }
        catch (Exception e) when (DiskError(e))
        {
            Interlocked.Increment(ref inaccessible);
            if (path == volume.Root) { warning = "磁盘暂时不可访问"; }
            return null;
        }
    }

    private void ScanTree(string root, CancellationToken token, HashSet<string>? seen = null)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out string? path))
        {
            token.ThrowIfCancellationRequested();
            var group = ReadFolder(path, token, pending.Push);
            if (group != null)
            {
                seen?.Add(path);
                Put(group);
            }
        }
    }

    private void FullScan(CancellationToken token)
    {
        Native?.BeginScan();
        var seen = Native == null ? new HashSet<string>(StringComparer.Ordinal) : null;
        ScanTree(volume.Root, token, seen);
        if (Native != null) { Native.Prune(); }
        else { Prune(seen!); }
    }

    private void Prune(HashSet<string> seen)
    {
        lock (gate)
        {
            foreach (var key in groups.Keys.Where(p => !seen.Contains(p)).ToArray())
            {
                Interlocked.Add(ref count, -groups[key].Entries.Length);
                groups.Remove(key);
                frozen = null;
                Interlocked.Increment(ref revision);
            }
        }
    }

    private void Refresh(string parent, bool recursive, CancellationToken token)
    {
        if (Excluded(parent) || !SearchOptions.Under(parent, volume.Root)) { return; }
        string[]? previous;
        if (Native != null) { previous = Native.Children(parent); }
        else
        {
            lock (gate)
            {
                previous = groups.TryGetValue(parent, out var old)
                    ? old.Entries.Where(e => e.IsDirectory).Select(e => e.Name).ToArray() : null;
            }
        }
        // 子目录通知可能比上层删除或 ACL 变化更晚到达，不能绕过已不可见的祖先重新收录。
        if (!SearchAccess.CanList(parent, volume.Root))
        {
            if (previous != null || recursive) { Drop(parent); }
            return;
        }
        if (recursive)
        {
            // 权限撤回或链接变更先撤销旧子树，之后才允许按当前用户权限重新枚举。
            Drop(parent);
            ScanTree(parent, token);
            return;
        }
        var children = new HashSet<string>(StringComparer.Ordinal);
        var next = ReadFolder(parent, token, child => children.Add(child));
        if (next == null)
        {
            if (previous != null) { Drop(parent); }
            return;
        }
        Put(next);
        if (previous != null)
        {
            foreach (var name in previous)
            {
                string child = Path.Combine(parent, name);
                if (!children.Contains(child) && Contains(child)) { Drop(child); }
            }
        }
        foreach (string child in children)
        {
            if (Contains(child)) { continue; }
            ScanTree(child, token);
        }
    }

    private void Enqueue(string path, bool security = false)
    {
        if (Volatile.Read(ref stopped) != 0 || Volatile.Read(ref reset) != 0 || Excluded(path)) { return; }
        var queue = security ? securityDirty : dirty;
        if (security)
        {
            // 文件权限变化刷新父目录，目录权限变化还要作废已有子树。普通写入不能引发整棵子树重扫。
            bool indexed;
            try { indexed = Contains(path); }
            catch (ObjectDisposedException) when (Volatile.Read(ref stopped) != 0) { return; }
            if (indexed || Directory.Exists(path))
            {
                queue[path] = true;
                if (queue.Count > 8192) { Interlocked.Exchange(ref reset, 1); return; }
            }
        }
        string? parent = Path.GetDirectoryName(path);
        // 频繁覆盖同一目录里的文件只入队一次。极端突发时由重新校验兜底，避免积压无限增长。
        if (parent != null && queue.TryAdd(parent, false) && queue.Count > 32768)
        {
            Interlocked.Exchange(ref reset, 1);
        }
    }

    private void Watch()
    {
        try
        {
            watcher = new FileSystemWatcher(volume.Root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 65536,
                NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.LastWrite
            };
            watcher.Created += (_, e) => Enqueue(e.FullPath);
            watcher.Deleted += (_, e) => Enqueue(e.FullPath);
            watcher.Renamed += (_, e) => { Enqueue(e.OldFullPath); Enqueue(e.FullPath); };
            watcher.Changed += (_, e) => Enqueue(e.FullPath);
            watcher.Error += (_, _) => Interlocked.Exchange(ref reset, 1);
            watcher.EnableRaisingEvents = true;
            securityWatcher = new FileSystemWatcher(volume.Root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 32768,
                NotifyFilter = NotifyFilters.Security
            };
            securityWatcher.Changed += (_, e) => Enqueue(e.FullPath, true);
            securityWatcher.Error += (_, _) => Interlocked.Exchange(ref reset, 1);
            securityWatcher.EnableRaisingEvents = true;
        }
        catch (Exception e) when (DiskError(e) || e is ArgumentException)
        {
            watcher?.Dispose();
            securityWatcher?.Dispose();
            watcher = null;
            warning = "目录监听不可用，定期校验";
        }
    }

    private void Drain(ConcurrentDictionary<string, bool> queue, CancellationToken token)
    {
        if (queue.IsEmpty) { return; }
        foreach (var path in queue.Keys)
        {
            token.ThrowIfCancellationRequested();
            if (queue.TryRemove(path, out bool recursive)) { Refresh(path, recursive, token); }
        }
    }

    private void Load(CancellationToken token)
    {
        var readable = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            // 旧索引不能成为权限证明。逐级验证目录仍然可列举，禁止通过过期缓存穿越联接点。
            bool CanRead(string path)
            {
                // 只缓存最近一批已授权祖先，避免校验完成后滞留整卷路径。
                if (readable.Count >= 8192) { readable.Clear(); }
                return !Excluded(path) && SearchAccess.CanList(path, volume.Root, readable);
            }
            if (Native != null)
            {
                journal = storage.Read(volume, options, Native, CanRead, token);
                return;
            }
            journal = storage.Read(volume, options, group =>
            {
                if (CanRead(group.Path)) { Put(group); }
            }, token);
        }
        catch (Exception e) when (DiskError(e) || e is InvalidDataException or ArgumentException or FormatException)
        {
            if (Native != null) { Native.Clear(); }
            else { Drop(volume.Root); }
            journal = default;
        }
    }

    private void Reconcile(CancellationToken token, bool retry = false)
    {
        if (!retry)
        {
            scanning = true;
            inaccessible = 0;
        }
        if (options.Fast && volume.Ntfs && !volume.Portable)
        {
            bool received = false;
            try
            {
                // 加速组件仅提供经过权限过滤的目录范围。普通进程读取目录项，确保日期、权限与普通模式一致。
                var update = Fetch(volume, journal, token);
                token.ThrowIfCancellationRequested();
                received = true;
                if (update.Full)
                {
                    Native?.BeginScan();
                    var seen = Native == null ? new ConcurrentDictionary<string, byte>(StringComparer.Ordinal) : null;
                    Parallel.ForEach(update.Folders, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token }, path =>
                    {
                        var folder = ReadFolder(path, token);
                        if (folder != null) { Put(folder); seen?.TryAdd(path, 0); }
                    });
                    if (Native != null) { Native.Prune(); }
                    else { Prune(new HashSet<string>(seen!.Keys, StringComparer.Ordinal)); }
                }
                else
                {
                    foreach (var folder in update.Folders) { token.ThrowIfCancellationRequested(); Refresh(folder, false, token); }
                }
                // 目录处理完成后才能提交新游标、清除降级提示。取消旧会话不能写入恢复记录。
                token.ThrowIfCancellationRequested();
                journal = update.Point;
                method = "NTFS";
                if (retrySeconds != 0)
                {
                    accelerationWarning = "";
                    retrySeconds = 0;
                    storage.LogAcceleration(volume, "NTFS 加速已恢复");
                }
                return;
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                var cause = e.GetBaseException();
                string reason = cause switch
                {
                    IndexServiceException service => service.Message,
                    TimeoutException => "连接服务超时",
                    EndOfStreamException => "服务未返回完整数据",
                    InvalidDataException => "索引响应无效",
                    UnauthorizedAccessException => "访问被拒绝",
                    _ => received ? "处理目录失败" : "服务通信失败"
                };
                // 退避只针对加速请求。保留上次有效游标供增量重试，不重复全盘普通扫描。
                method = "普通";
                retrySeconds = retrySeconds == 0 ? 30 : Math.Min(retrySeconds * 2, 900);
                lastFailure = Clock.GetTimestamp();
                accelerationWarning = $"加速不可用，已使用普通索引（{reason}，将自动重试）";
                storage.LogAcceleration(volume, $"{(received ? "处理目录" : "请求服务")}：{reason} " +
                    $"{cause.GetType().Name} 0x{cause.HResult:X8}，{retrySeconds} 秒后重试");
                if (retry) { return; }
            }
        }
        method = "普通";
        FullScan(token);
    }

    private bool Save(CancellationToken token)
    {
        try
        {
            var point = scanning || method != "NTFS" ? default : journal;
            if (Native != null) { storage.Write(volume, options, Native, point, token); }
            else { storage.Write(volume, options, Snapshot(), point, token); }
            return true;
        }
        catch (Exception e) when (DiskError(e))
        {
            warning = "索引保存失败，下次将重新扫描";
            return false;
        }
    }

    private async Task Run()
    {
        CancellationToken token = stop.Token;
        long saved = -1;
        try
        {
            long begin = Stopwatch.GetTimestamp();
            Watch();
            if (!rebuild) { Load(token); }
            long loaded = Stopwatch.GetTimestamp();
            Reconcile(token);
            long reconciled = Stopwatch.GetTimestamp();
            Drain(securityDirty, token);
            Drain(dirty, token);
            long caughtUp = Stopwatch.GetTimestamp();
            scanning = false;
            Interlocked.Increment(ref revision);
            if (Save(token)) { saved = Revision; }
            if (SearchEvents.Log.IsEnabled())
            {
                SearchEvents.Log.Ready((int)Stopwatch.GetElapsedTime(begin, loaded).TotalMilliseconds,
                    (int)Stopwatch.GetElapsedTime(loaded, reconciled).TotalMilliseconds,
                    (int)Stopwatch.GetElapsedTime(reconciled, caughtUp).TotalMilliseconds,
                    (int)Stopwatch.GetElapsedTime(caughtUp).TotalMilliseconds, Count);
            }
            long lastSave = Clock.GetTimestamp(), lastWatch = lastSave, lastBatch = lastSave;
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(180, token).ConfigureAwait(false);
                int interval = UpdateIntervalSeconds;
                // 监听器失效时仍按原有频率校验权限，不能因普通更新周期较长而推迟。
                if (Interlocked.Exchange(ref reset, 0) != 0 ||
                    (watcher == null && Clock.GetElapsedTime(lastWatch).TotalMinutes >= 2))
                {
                    // 通知溢出可能遗漏删除。先重新挂载监听再核对，扫描期间的新变更继续排队。
                    watcher?.Dispose();
                    securityWatcher?.Dispose();
                    dirty.Clear();
                    securityDirty.Clear();
                    Watch();
                    Reconcile(token);
                    lastWatch = Clock.GetTimestamp();
                    scanning = false;
                    Interlocked.Increment(ref revision);
                }
                // 权限变化始终优先，普通变更按固定周期合并。持续写入不会把下一批无限推迟。
                Drain(securityDirty, token);
                if (interval == 0 || Clock.GetElapsedTime(lastBatch).TotalSeconds >= interval || dirty.Count >= 8192)
                {
                    Drain(dirty, token);
                    lastBatch = Clock.GetTimestamp();
                }
                if (retrySeconds > 0 && Clock.GetElapsedTime(lastFailure).TotalSeconds >= retrySeconds)
                {
                    Reconcile(token, retry: true);
                    if (retrySeconds == 0) { Interlocked.Increment(ref revision); }
                }
                // 缓存是可重建的全卷快照，避免开发工具持续写盘时每分钟重写数百 MB。
                // 正常退出仍按原逻辑保存；异常退出由上次游标或普通扫描补齐。
                if (Revision != saved && Clock.GetElapsedTime(lastSave).TotalSeconds >= Math.Max(900, interval))
                {
                    if (Save(token)) { saved = Revision; }
                    lastSave = Clock.GetTimestamp();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) { warning = "索引中断：" + e.GetBaseException().Message; }
        finally
        {
            watcher?.Dispose();
            securityWatcher?.Dispose();
            // 退出时如果还没有完成初始校验，保留上一份完整快照，不能提交加载到一半的目录。
            if (Volatile.Read(ref stopped) == 1 && !scanning && Revision != saved && Count > 0) { Save(CancellationToken.None); }
            scanning = false;
        }
    }

    public void Stop(bool persist)
    {
        if (Interlocked.CompareExchange(ref stopped, persist ? 1 : 2, 0) == 0) { stop.Cancel(); }
    }

    public void Dispose()
    {
        Stop(true);
        void Release() { Native?.Dispose(); stop.Dispose(); }
        if (loop == null || loop.IsCompleted) { Release(); }
        else { Released = loop.ContinueWith(_ => Release(), TaskScheduler.Default); }
    }
}
