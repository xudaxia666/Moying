using System.Collections.Concurrent;
using System.Diagnostics;

namespace NTLauncher.Search;

// 可见快照按目录替换，不在 UI 线程遍历磁盘。查询一次只持有一个版本，避免目录改名时拼出错误路径。
internal sealed class SearchIndex(SearchStorage storage, SearchOptions options, SearchVolume volume, bool rebuild = false) : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, SearchFolder> groups = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> dirty = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stop = new();
    private FileSystemWatcher? watcher, securityWatcher;
    private SearchFolder[]? frozen;
    private long revision, count;
    private int inaccessible;
    private int reset, stopped;
    private volatile bool scanning = true;
    private volatile string warning = "";
    private volatile string method = "普通";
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
    public long Count => Interlocked.Read(ref count);
    public long Revision => Interlocked.Read(ref revision);
    public string Warning => warning;
    public int Restricted => Volatile.Read(ref inaccessible);
    public string Method => method;
    public Task Completion => loop ?? Task.CompletedTask;
    public void Start() => loop ??= Task.Run(Run);
    public SearchFolder[] Snapshot()
    {
        lock (gate) { return frozen ??= groups.Values.ToArray(); }
    }

    private bool Excluded(string path) => SearchOptions.Under(path, storage.DirectoryPath) ||
        options.Excluded.Any(exclusion => SearchOptions.Under(path, exclusion));

    private void Put(SearchFolder folder)
    {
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
            var dir = new DirectoryInfo(path);
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint) || Excluded(path)) { return null; }
            var items = new List<IndexedName>();
            foreach (var file in dir.EnumerateFileSystemInfos("*", enumeration))
            {
                token.ThrowIfCancellationRequested();
                bool child = file is DirectoryInfo;
                if (child && Excluded(file.FullName)) { continue; }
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
        var seen = new HashSet<string>(StringComparer.Ordinal);
        ScanTree(volume.Root, token, seen);
        Prune(seen);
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
        SearchFolder? old;
        lock (gate) { groups.TryGetValue(parent, out old); }
        // 子目录通知可能比上层删除或 ACL 变化更晚到达，不能绕过已不可见的祖先重新收录。
        if (!SearchAccess.CanList(parent, volume.Root))
        {
            if (old != null || recursive) { Drop(parent); }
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
            if (old != null) { Drop(parent); }
            return;
        }
        Put(next);
        if (old != null)
        {
            foreach (var row in old.Entries)
            {
                if (!row.IsDirectory) { continue; }
                string child = Path.Combine(parent, row.Name);
                if (!children.Contains(child)) { Drop(child); }
            }
        }
        foreach (string child in children)
        {
            lock (gate) { if (groups.ContainsKey(child)) { continue; } }
            ScanTree(child, token);
        }
    }

    private void Enqueue(string path, bool security = false)
    {
        if (Excluded(path)) { return; }
        if (dirty.Count > 8192) { Interlocked.Exchange(ref reset, 1); return; }
        if (security)
        {
            // 文件权限变化刷新父目录，目录权限变化还要作废已有子树。普通写入不能引发整棵子树重扫。
            bool indexed;
            lock (gate) { indexed = groups.ContainsKey(path); }
            if (indexed || Directory.Exists(path)) { dirty[path] = true; }
        }
        string? parent = Path.GetDirectoryName(path);
        if (parent != null) { dirty.TryAdd(parent, false); }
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

    private void Drain(CancellationToken token)
    {
        foreach (var path in dirty.Keys)
        {
            token.ThrowIfCancellationRequested();
            if (dirty.TryRemove(path, out bool recursive)) { Refresh(path, recursive, token); }
        }
    }

    private void Load(CancellationToken token)
    {
        var readable = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            // 旧索引不能成为权限证明。逐级验证目录仍然可列举，禁止通过过期缓存穿越联接点。
            journal = storage.Read(volume, options, group =>
            {
                if (!Excluded(group.Path) && SearchAccess.CanList(group.Path, volume.Root, readable)) { Put(group); }
            }, token);
        }
        catch (Exception e) when (DiskError(e) || e is InvalidDataException or ArgumentException or FormatException)
        {
            Drop(volume.Root);
            journal = default;
        }
    }

    private void Reconcile(CancellationToken token)
    {
        scanning = true;
        inaccessible = 0;
        if (options.Fast && volume.Ntfs && !volume.Portable)
        {
            try
            {
                // 加速组件仅提供经过权限过滤的目录范围。普通进程读取目录项，确保日期、权限与普通模式一致。
                var update = IndexClient.Fetch(volume, journal, token);
                method = "NTFS";
                if (warning.StartsWith("加速不可用", StringComparison.Ordinal)) { warning = ""; }
                if (update.Full)
                {
                    var seen = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
                    Parallel.ForEach(update.Folders, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token }, path =>
                    {
                        var folder = ReadFolder(path, token);
                        if (folder != null) { Put(folder); seen[path] = 0; }
                    });
                    Prune(new HashSet<string>(seen.Keys, StringComparer.Ordinal));
                }
                else
                {
                    foreach (var folder in update.Folders) { token.ThrowIfCancellationRequested(); Refresh(folder, false, token); }
                }
                journal = update.Point;
                return;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                warning = "加速不可用，已使用普通索引";
            }
        }
        method = "普通";
        journal = default;
        FullScan(token);
    }

    private bool Save(CancellationToken token)
    {
        try
        {
            storage.Write(volume, options, Snapshot(), scanning ? default : journal, token);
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
            Watch();
            if (!rebuild) { Load(token); }
            Reconcile(token);
            Drain(token);
            scanning = false;
            Interlocked.Increment(ref revision);
            if (Save(token)) { saved = Revision; }
            var lastSave = Stopwatch.StartNew();
            var sinceWatch = Stopwatch.StartNew();
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(180, token).ConfigureAwait(false);
                if (Interlocked.Exchange(ref reset, 0) != 0 || (watcher == null && sinceWatch.Elapsed.TotalMinutes >= 2))
                {
                    // 通知溢出可能遗漏删除。先重新挂载监听再核对，扫描期间的新变更继续排队。
                    watcher?.Dispose();
                    securityWatcher?.Dispose();
                    dirty.Clear();
                    Watch();
                    Reconcile(token);
                    sinceWatch.Restart();
                    scanning = false;
                    Interlocked.Increment(ref revision);
                }
                Drain(token);
                if (Revision != saved && lastSave.Elapsed.TotalSeconds >= 60)
                {
                    if (Save(token)) { saved = Revision; }
                    lastSave.Restart();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) { warning = "索引中断：" + e.GetBaseException().Message; }
        finally
        {
            watcher?.Dispose();
            securityWatcher?.Dispose();
            if (Volatile.Read(ref stopped) == 1 && Revision != saved && Count > 0) { Save(CancellationToken.None); }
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
        if (loop == null || loop.IsCompleted) { stop.Dispose(); }
        else { _ = loop.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default); }
    }
}
