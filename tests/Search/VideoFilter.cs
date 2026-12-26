using NTLauncher;
using NTLauncher.Search;

internal static partial class Program
{
    private static void VideoFilter(string work, string? images = null)
    {
        const string extensions = "MP4 mkv MOV avi WebM wmv flv m4v mpg mpeg m2v ts mts m2ts 3gp 3g2 rm rmvb asf vob ogv f4v mxf divx";
        const string audioExtensions = "MP3 wav FLAC aac m4a ogg wma opus ape aiff aif alac ac3 dts amr mid midi mka oga m4b wv au mp2 caf dsf dff aifc m4r tta weba";
        const string archiveExtensions = "ZIP 7z RaR tar gz tgz bz2 tbz tbz2 xz txz zst tzst lz lzma lz4 cab arj ace zipx z lzh lha cpio bz tlz";
        string root = Directory.CreateDirectory(Path.Combine(work, "文件筛选")).FullName;
        string child = Directory.CreateDirectory(Path.Combine(root, "演示素材")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "目录.mp4"));
        Directory.CreateDirectory(Path.Combine(root, "目录.mp3"));
        Directory.CreateDirectory(Path.Combine(root, "目录.zip"));
        var videos = extensions.Split(' ').Select((ext, i) => Path.Combine(i == 1 ? child : root,
            $"{(i == 0 ? "演示" : "录屏")}.{i:D2}.{ext}")).ToArray();
        var audio = audioExtensions.Split(' ').Select((ext, i) => Path.Combine(i == 1 ? child : root,
            $"{(i == 0 ? "演示" : "录音")}.{i:D2}.{ext}")).ToArray();
        var archives = archiveExtensions.Split(' ').Select((ext, i) => Path.Combine(i == 1 ? child : root,
            $"{(i == 0 ? "演示" : "资料")}.{i:D2}.{ext}")).Concat(new[] { "备份.tar.gz", "分卷.7Z.001", "分卷.zip.012", "分卷.RAR.003", "资料.part01.rar" }
                .Select(name => Path.Combine(root, name))).ToArray();
        var others = new[] { "演示.mp4.bak", "演示.jpg", "演示.pdf", "mp4", "录音.mp3.txt", "说明.txt", "临时.zip.bak",
            "资料.001", "7z.001", "文件.7z.1a1", "数据.zip.001.tmp" };
        var files = videos.Concat(audio).Concat(archives).Concat(others.Select(name => Path.Combine(root, name))).ToArray();
        foreach (var file in files) { File.WriteAllText(file, ""); }
        SearchFolder Folder(string path) => new(path, Directory.EnumerateFileSystemEntries(path)
            .Select(file => new IndexedName(Path.GetFileName(file), Directory.Exists(file), 0)).ToArray());
        var snapshot = new[] { Folder(root), Folder(child) };
        var storage = new SearchStorage(Path.Combine(work, "video-index"));
        string[] fixedRules = [@"**\node_modules", @"C:\Windows", @"C:\Program Files", @"C:\Program Files (x86)",
            @"C:\ProgramData", @"C:\Users\Public\缓存", @"C:\Users\Public\Downloads\临时文件"];
        var rules = fixedRules.Concat(Enumerable.Range(1, 70).Select(i => $@"C:\Projects\示例项目{i:00}\中间文件")).ToArray();
        storage.Save(new SearchOptions { Fast = true, UpdateIntervalSeconds = 300, PortableIds = ["offline"] }.WithExclusions(rules));
        var volume = new SearchVolume(root, "video", false, false);
        using var session = new SearchSession(storage, () => [volume]);
        session.Start();
        Until(() => !session.Scanning && session.Count == files.Length + 4, "等待多类型样本建库");
        using (var all = Query(session, "演示.00.MP4")) { Check(all.Count == 1, "全部标签保留原有视频文件名检索"); }
        void Verify(SearchKind kind, string[] expectedFiles, string text, int expected)
        {
            using var live = Query(session, text, kind);
            using var managed = new FileQuery(text, kind).Run(snapshot, default);
            var paths = Enumerable.Range(0, live.Count).Select(i => live[i].FullPath).ToHashSet();
            Check((live is NativeRows) == NativeCatalog.Available && paths.Count == expected && live.Count == expected &&
                managed.Count == live.Count && live.NameCount == managed.NameCount &&
                paths.SetEquals(Enumerable.Range(0, managed.Count).Select(i => managed[i].FullPath)) &&
                paths.IsSubsetOf(expectedFiles), $"{kind} 过滤两套引擎一致，关键词「{text}」命中 {expected} 个文件");
        }
        foreach (var (kind, values) in new[] { (SearchKind.Video, videos), (SearchKind.Audio, audio), (SearchKind.Archive, archives) })
        {
            Verify(kind, values, "", values.Length);
            Verify(kind, values, "演示", 2);
            Verify(kind, values, "*.jpg", 0);
        }
        Verify(SearchKind.Video, videos, "*.MP4", 1);
        Verify(SearchKind.Video, videos, "演示 *.mkv", 1);
        Verify(SearchKind.Audio, audio, "演示 *.WAV", 1);
        Verify(SearchKind.Archive, archives, "演示 *.7Z", 1);
        Verify(SearchKind.Archive, archives, "*.tar.gz", 1);
        Verify(SearchKind.Archive, archives, "分卷", 3);
        using var window = new SearchForm(session, UiFontSize.Standard) { Opacity = 0, ShowInTaskbar = false };
        window.Reveal();
        var tabs = window.Controls.OfType<RadioButton>().OrderBy(c => c.Left).ToArray();
        var list = Field<SearchList>(window, "list");
        var input = Field<TextBox>(window, "input");
        Check(tabs.Select(c => c.Text).SequenceEqual(["全部", "文件夹", "文档", "PDF", "图片", "视频", "音频", "压缩包"]), "八个类型的顺序正确");
        tabs[(int)SearchKind.Video].Checked = true;
        Until(() => !Field<bool>(window, "waiting") && list.ResultCount == videos.Length, "等待视频列表");
        SaveImage(window, images, "video-filter");
        input.Text = "演示";
        Until(() => !Field<bool>(window, "waiting") && list.ResultCount == 2 && list.NameCount == 1, "视频中按名称和路径检索");
        Check(list.Selected?.Entry.Name == "演示.00.MP4", "视频先列出名称匹配，再列出路径匹配");
        tabs[(int)SearchKind.Image].Checked = true;
        Until(() => list.ResultCount == 1 && list.Selected?.Entry.Name == "演示.jpg", "切换回图片");
        Check(input.Text == "演示", "切换类型保留输入");
        foreach (var (kind, values) in new[] { (SearchKind.Audio, audio), (SearchKind.Archive, archives) })
        {
            input.Text = "演示";
            tabs[(int)kind].Checked = true;
            Until(() => !Field<bool>(window, "waiting") && list.ResultCount == 2 && list.NameCount == 1, "等待名称和路径匹配");
            Check(input.Text == "演示" && list.Selected?.FullPath == values[0], $"{kind} 保留关键词并优先按名称匹配");
            input.Clear();
            Until(() => !Field<bool>(window, "waiting") && list.ResultCount == values.Length, "等待完整类型列表");
            SaveImage(window, images, kind == SearchKind.Audio ? "audio-filter" : "archive-filter");
        }
        window.Size = window.MinimumSize;
        using (var narrow = new SearchForm(session, UiFontSize.ExtraLarge) { Opacity = 0, ShowInTaskbar = false })
        {
            narrow.Size = narrow.MinimumSize;
            narrow.Reveal();
            var buttons = narrow.Controls.OfType<RadioButton>().OrderBy(t => t.Left).ToArray();
            buttons[^1].Checked = true;
            Until(() => !Field<bool>(narrow, "waiting"), "等待特大字号筛选");
            Check(buttons.Length == 8 && buttons.All(t => t.Visible && t.Right <= narrow.ClientSize.Width &&
                t.Width >= TextRenderer.MeasureText(t.Text, t.Font, Size.Empty, LauncherStyle.Line).Width), "特大字号窄窗口八个类型全部可见");
            SaveImage(narrow, images, "filters-xl-narrow");
        }

        foreach (var size in new[] { UiFontSize.Standard, UiFontSize.ExtraLarge })
        {
            string suffix = size == UiFontSize.Standard ? "" : "-xl";
            using var dialog = new SearchPreferences(session, UiFonts.For(size)) { Opacity = 0, ShowInTaskbar = false };
            dialog.Show(window);
            Application.DoEvents();
            var excluded = Field<ListBox>(dialog, "excluded");
            var filter = Field<TextBox>(dialog, "filter");
            Check(excluded.Items.Count == 77 && excluded.Visible && Field<Button>(dialog, "save").Visible, "默认进入排除路径并显示 77 条规则 " + size);
            SaveImage(dialog, images, "index-paths" + suffix);
            filter.Text = "program";
            excluded.SetSelected(0, true);
            excluded.SetSelected(1, true);
            Field<Button>(dialog, "remove").PerformClick();
            SaveImage(dialog, images, "index-selected" + suffix);
            Field<Button>(dialog, "disksTab").PerformClick();
            Application.DoEvents();
            SaveImage(dialog, images, "index-disks" + suffix);
            Field<Button>(dialog, "updateTab").PerformClick();
            Application.DoEvents();
            var interval = Field<NumericUpDown>(dialog, "interval");
            Check(Field<LauncherSwitch>(dialog, "fast").Checked && interval.Visible && interval.Value == 5 &&
                Field<Button>(dialog, "unit").Text == "分钟", "原有五分钟周期和 NTFS 开关正确回显 " + size);
            SaveImage(dialog, images, "index-update" + suffix);
            Field<Button>(dialog, "plus").PerformClick();
            Field<Button>(dialog, "pathsTab").PerformClick();
            Check(interval.Value == 6 && filter.Text == "program" && excluded.Items.Count == 1, "分组切换保留数值和筛选草稿 " + size);
            Field<Button>(dialog, "cancel").PerformClick();
            dialog.Close();
        }
        Check(storage.Load().ExclusionPaths().Count() == 77 && storage.Load().UpdateIntervalSeconds == 300 &&
            storage.Load().PortableIds.SequenceEqual(["offline"]), "取消后保留原规则、周期和离线移动设备");
    }
}
