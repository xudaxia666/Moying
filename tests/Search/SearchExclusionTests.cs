using NTLauncher;
using NTLauncher.Search;

internal static partial class Program
{
    private static void SearchExclusionTests(string work, string? images = null)
    {
        string root = Directory.CreateDirectory(Path.Combine(work, "exclude-volume")).FullName;
        string PathIn(string relative) => Path.Combine(root, relative);
        void Touch(string relative)
        {
            string path = PathIn(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "sample");
        }
        string[] defaults = [@"**\node_modules", PathIn("dev-cache"), PathIn("Windows"), PathIn("pagefile.sys"),
            PathIn(@"AppData\**\Cache"), PathIn(@"soft\Application")];
        string[] hidden = [@"Windows\System32\hidden.bin", @"dev-cache\new-tool\hidden.json",
            @"app\node_modules\a\hidden.ts", @"app\pkg\NODE_MODULES\b\hidden.js",
            @"AppData\Example\Cache\hidden.log", @"soft\Application\hidden.exe"];
        string[] visible = [@"WindowsApps2\keep.bin", @"app\src\Cache\keep.cs", @"app\build\keep.class",
            @"app\target\keep.jar", @"app\my_node_modules\keep.ts", @"app\node_modules_backup\keep.ts",
            @"dev-backups\keep.zip", @"AppData\Example\Cache2\keep.log", @"soft\WeChatFile\keep.docx",
            @"soft\JianyingPro Drafts\keep.json"];
        foreach (string path in hidden.Concat(visible).Append("pagefile.sys")) { Touch(path); }
        var storage = new SearchStorage(Path.Combine(work, "exclude-cache"));
        var volume = new SearchVolume(root, "exclusion", false, false);
        SearchSession Session() => new(storage, () => [volume], () => defaults);
        int Matches(SearchSession s, string word)
        {
            using var result = Query(s, word);
            return result.Count;
        }
        storage.Save(new SearchOptions { Fast = true, UpdateIntervalSeconds = 1 });
        using (var s = Session())
        {
            s.Start();
            Until(() => !s.Scanning && Matches(s, "keep.") == visible.Length, "等待按默认路径建库");
            Check(s.Options.ExclusionsInitialized && s.Options.Fast && s.Options.UpdateIntervalSeconds == 1 &&
                File.Exists(Path.Combine(storage.DirectoryPath, "options.json.bak")), "已有空列表只初始化一次且保留偏好和备份");
            Check(Matches(s, "hidden.") == 0 && Matches(s, "pagefile.sys") == 0 &&
                !s.IsOnline(PathIn(hidden[2])) && s.IsOnline(PathIn(visible[3])), "目录名精确匹配、系统文件和缓存子树排除，开发项目及个人文件保留");
            Touch(@"app\node_modules\new\hidden-new.js");
            Touch(@"dev-cache\another\hidden-new.js");
            Touch(@"app\src\keep-new.js");
            Until(() => Matches(s, "keep-new.js") == 1, "等待增量变更");
            Check(Matches(s, "hidden-new.js") == 0, "目录通知不能重新收录被排除的内容");
            using var panel = new SearchPreferences(s, UiFonts.For(UiFontSize.Standard)) { Opacity = 0, ShowInTaskbar = false };
            panel.Show(); Application.DoEvents();
            var list = Field<ListBox>(panel, "excluded");
            Check(list.Items.Count == defaults.Length, "每项都可在索引设置中查看");
            SaveImage(panel, images, "exclusions");
            var filter = Field<TextBox>(panel, "filter");
            filter.Text = "NODE_Modules";
            Check(list.Items.Count == 1 && list.Items[0]!.ToString() == defaults[0], "排除路径筛选不区分大小写");
            filter.Clear();
            list.SetSelected(list.Items.IndexOf(defaults[0]), true);
            list.SetSelected(list.Items.IndexOf(defaults[1]), true);
            var remove = list.Parent!.Controls.OfType<Button>().Single(b => b.Text == "移除");
            remove.PerformClick();
            filter.Text = "windows";
            Check(list.Items.Count == 1, "筛选移除后的草稿");
            Check(s.Options.ExclusionPaths().Count() == defaults.Length, "移除尚未保存时不改变在线范围");
            Field<Button>(panel, "save").PerformClick();
            panel.Close();
            Until(() => !s.Scanning && Matches(s, "hidden-new.js") == 2, "保存移除后重新收录");
            Check(Matches(s, "hidden.") == 3 && s.Options.ExclusionPaths().Count() == defaults.Length - 2, "恢复指定两项保留筛选后不可见的其他排除项");
            s.Configure(s.Options.WithExclusions([]), false);
            Until(() => !s.Scanning && Matches(s, "hidden.") == hidden.Length, "清空所有排除");
        }
        using (var again = Session())
        {
            again.Start();
            Until(() => !again.Scanning && Matches(again, "hidden.") == hidden.Length, "清空排除后重启");
            Check(!again.Options.ExclusionPaths().Any(), "用户主动清空后重启不复填");
        }
        storage.Save(new SearchOptions { Excluded = [PathIn("Windows")] });
        using (var custom = Session())
        {
            custom.Start();
            Check(custom.Options.ExclusionPaths().SequenceEqual([PathIn("Windows")]), "原有非空自定义列表不被覆盖");
        }
        // 服务返回包含排除项的目录列表时也必须在桌面端过滤；不得把原有的全范围缓存视为新范围的索引。
        var filtered = new SearchOptions { Fast = true }.WithExclusions(defaults);
        var fastDisk = volume with { Ntfs = true };
        var serviceFolders = Directory.GetDirectories(root, "*", SearchOption.AllDirectories).Prepend(root).ToArray();
        using var index = new SearchIndex(storage, filtered, fastDisk)
        {
            Fetch = (_, _, _) => new DirectoryUpdate(true, new(123, 456), serviceFolders)
        };
        index.Start();
        try
        {
            Until(() => !index.Scanning && index.Method == "NTFS", "等待模拟 NTFS 全量过滤");
            if (index.Native != null)
            {
                using var rows = new NativeRows([index]).Run("hidden", SearchKind.All, CancellationToken.None);
                Check(rows.Count == 0 && !index.Native.Contains(PathIn(@"dev-cache\new-tool")) &&
                    !index.Native.Contains(PathIn(@"app\pkg\NODE_MODULES")) && index.Native.Contains(PathIn(@"app\src\Cache")),
                    "NTFS 全量目录同样过滤系统和缓存内容，保留项目同名目录");
            }
        }
        finally { index.Stop(false); index.Completion.Wait(TimeSpan.FromSeconds(5)); }
    }
}
