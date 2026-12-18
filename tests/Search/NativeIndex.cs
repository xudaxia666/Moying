using NTLauncher.Search;

internal static partial class Program
{
    private static void NativeIndex(string work)
    {
        Check(NativeCatalog.Available, "x64 测试实际加载 Rust DLL");
        var storage = new SearchStorage(Path.Combine(work, "native-cache"));
        var opt = new SearchOptions { Fast = true, Excluded = [@"Q:\ignored"] };
        var disk = new SearchVolume(@"Q:\", "fixture", false, true);
        var second = new SearchVolume(@"R:\", "other", false, true);
        using var index = new SearchIndex(storage, opt, disk);
        using var other = new SearchIndex(storage, opt, second);
        var native = index.Native!;
        var marker = new JournalPoint(17, 3000);
        var groups = Enumerable.Range(0, 1070).Select(i => new SearchFolder($@"Q:\组{i:D4}", [
            new IndexedName("子目录",true,44),new IndexedName($"Test-{i}.TXT",false,i)])).ToArray();
        var root = new SearchFolder(@"Q:\", [new IndexedName("组0000", true, 11)]);
        var folders = new[] { root }.Concat(groups).ToArray();
        storage.Write(disk, opt, folders, marker, default);
        string cache = Path.Combine(storage.DirectoryPath, "fixture.idx");
        var original = File.ReadAllBytes(cache);
        var point = storage.Read(disk, opt, native, _ => true, default);
        Check(marker == point && native.Count == 2141, "Rust 可读取旧缓存的目录、时间及 USN 游标");
        storage.Write(disk, opt, native, point, default);
        Check(File.ReadAllBytes(cache).AsSpan().SequenceEqual(original), "Rust 写回旧版格式逐字节一致");
        var roundtrip = new List<SearchFolder>();
        Check(storage.Read(disk, opt, roundtrip.Add, default) == point && roundtrip.Count == folders.Length,
            "原有 C# 读取器可使用 Rust 生成的缓存");
        native.Clear();
        storage.Read(disk, opt, native, p => p != groups[4].Path, default);
        Check(!native.Contains(groups[4].Path) && native.Count == 2139, "读取时拒绝不可列举目录");
        native.Put(groups[4]);
        Check(native.Children(groups[4].Path)!.SequenceEqual(["子目录"]), "普通刷新只取已有子目录，保留原始名称");
        other.Native!.Put(new SearchFolder(@"R:\Test-1", [new IndexedName("test-1.txt", false, 20), new IndexedName("other", false, 30)]));
        NativeRows Search(string word) => new NativeRows([index, other]).Run(word, SearchKind.All, default);
        using (var rows = Search("test-1"))
        {
            Check(rows.NameCount > 64 && rows.Count == rows.NameCount + 1 && rows[rows.NameCount - 1].Entry.Name == "test-1.txt" &&
                rows[rows.NameCount].Entry.Name == "other", "多卷先名称后路径、互斥且可跨页");
            foreach (int n in new[] { 0, 63, 64, rows.NameCount - 1, rows.NameCount })
            {
                if (rows.Locate(rows[n].FullPath, -1) != n) { throw new Exception("重定位顺序错误"); }
            }
            Check(rows.Locate(@"Q:\missing", -1) == -1, "未命中的旧选中路径不可定位到其他行");
        }
        using (var stale = Search(""))
        {
            var old = stale[2];
            native.Put(new SearchFolder(groups[0].Path, [new IndexedName("CHANGED.TXT", false, 8)]));
            native.Drop(groups[1].Path);
            using var updated = Search("");
            Check(stale[2] == old && updated[1].Entry.Name == "CHANGED.TXT" && updated.Count == stale.Count - 3,
                "旧页不随改名和删除重排，新查询按新块定位");
            Check(updated.Locate(@"Q:\组0002\Test-2.TXT", -1) == 3, "删除后修复同块内目录位置");
        }
        native.BeginScan();
        native.Put(groups[2]); native.Put(groups[777]);
        native.Prune();
        Check(native.Count == 4 && native.Contains(groups[777].Path), "全量校验后只保留本轮可见目录");
        native.Put(new SearchFolder(@"Q:\组0002\子目录", [new IndexedName("hidden", false, 9)]));
        native.Drop(groups[2].Path);
        Check(native.Count == 2 && !native.Contains(@"Q:\组0002\子目录") && native.Contains(groups[777].Path),
            "撤权和改名能删除跨块子树并保留其他目录");
        using (var cts = new CancellationTokenSource())
        {
            var pending = new NativeRows([index, other]);
            cts.Cancel();
            try { pending.Run("test", SearchKind.All, cts.Token); throw new Exception("取消未生效"); }
            catch (OperationCanceledException) { Check(pending.IsClosed, "已取消的查询及时释放快照"); }
            try { storage.Write(disk, opt, native, marker, cts.Token); throw new Exception("取消保存未生效"); }
            catch (OperationCanceledException) { Check(File.ReadAllBytes(cache).AsSpan().SequenceEqual(original), "取消写入保留完整旧索引"); }
        }
        native.Clear();
        File.WriteAllBytes(cache, original[..^3]);
        try { storage.Read(disk, opt, native, _ => true, default); throw new Exception("未拒绝截断缓存"); }
        catch (InvalidDataException) { native.Clear(); Check(native.Count == 0, "拒绝截断缓存并可完整清理"); }
        using var fallback = new SearchIndex(storage, opt, disk, useNative: false);
        Check(fallback.Native == null, "兼容引擎无需原生句柄");
        using var pendingPoll = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var polling = new SearchSession(new SearchStorage(Path.Combine(work, "poll")), () =>
        {
            pendingPoll.Set(); release.Wait(TimeSpan.FromSeconds(3)); return [disk];
        });
        polling.Start();
        Until(() => pendingPoll.IsSet, "等待卷轮询启动");
        polling.Disable();
        release.Set();
        Until(() => !Field<bool>(polling, "polling"), "等待在途卷轮询退出");
        Check(!polling.Started && polling.Available.Length == 0 && Field<SearchIndex[]>(polling, "active").Length == 0,
            "关闭后不允许过期卷查询重新挂载磁盘");
    }
}
