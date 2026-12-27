using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using NTLauncher;
using NTLauncher.Search;
using Moying.IndexService;

internal static partial class Program
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostTestMessage(nint handle, int message, nint wParam, nint lParam);

    private static void PressTestKey(Control target, Keys key)
    {
        PostTestMessage(target.Handle, 0x100, (int)key, 1);
        PostTestMessage(target.Handle, 0x101, (int)key, 1);
        Application.DoEvents();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string path, string existing, nint attributes);
    private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, Hidden)!.GetValue(owner)!;
    private static void Check(bool value, string detail)
    {
        if (!value) { throw new InvalidOperationException(detail); }
        Console.WriteLine("PASS " + detail);
    }
    private static void Until(Func<bool> ok, string reason, int ms = 8000)
    {
        var sw = Stopwatch.StartNew();
        do
        {
            Application.DoEvents();
            if (ok()) { return; }
            Thread.Sleep(8);
        } while (sw.ElapsedMilliseconds < ms);
        throw new TimeoutException(reason);
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (Console.IsOutputRedirected && args.FirstOrDefault() is "--window-visibility" or "--first-search")
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
        }
        Application.SetHighDpiMode(args.Contains("--dpi96") ? HighDpiMode.DpiUnaware : HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        if (args.FirstOrDefault() == "--long-source") { RunLongSource(args); return 0; }
        string work = Directory.CreateTempSubdirectory("MoyingSearchTest-").FullName;
        string before = AppContext.BaseDirectory;
        try
        {
            if (args.Contains("--benchmark")) { Bench(work, args); return 0; }
            if (args.FirstOrDefault() == "--everything") { Compare(work, args); return 0; }
            if (args.Contains("--record-test-window")) { RecordTestWindow(work); return 0; }
            if (args.FirstOrDefault() == "--result-menu") { ResultMenu(work, args.ElementAtOrDefault(1)); return 0; }
            AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", work + "\\");
            File.WriteAllText(Path.Combine(work, "config.ini"),
                "[General]\r\nEnableHotKey=true\r\nHotKey=\r\n[Recording]\r\nHotKey=\r\nPauseHotKey=\r\n[FileSearch]\r\nHotKey=Ctrl+Alt+F18\r\n");
            if (args.FirstOrDefault() == "--window-visibility") { CheckWindowVisibility(work, args); return 0; }
            if (args.FirstOrDefault() == "--long-capture") { CheckLongImages(work, args); return 0; }
            if (args.FirstOrDefault() == "--history") { HistoryTests(work, args.ElementAtOrDefault(1)); return 0; }
            if (args.FirstOrDefault() == "--archive-presets") { ArchivePresets(work, args); return 0; }
            if (args.FirstOrDefault() == "--history-presets") { HistoryPresets(work, args.Skip(1).FirstOrDefault(s => !s.StartsWith("--"))); return 0; }
            if (args.FirstOrDefault() == "--history-memory") { HistoryMemory(work, args.Contains("--press")); return 0; }
            if (args.FirstOrDefault() == "--annotation") { AnnotationMenus(args.ElementAtOrDefault(1)); return 0; }
            if (args.FirstOrDefault() == "--window-snap") { WindowSnapTests(); WindowDetailTests(work); return 0; }
            if (args.FirstOrDefault() == "--capture-share") { CaptureShareTests(work, args.ElementAtOrDefault(1)); return 0; }
            if (args.FirstOrDefault() == "--redaction") { TestRedaction(work, args); return 0; }
            if (args.FirstOrDefault() == "--capture-dialogs") { TestCaptureDialogs(); return 0; }
            if (args.FirstOrDefault() == "--history-preview") { HistoryPreviewTests(work, args.ElementAtOrDefault(1)); return 0; }
            if (args.FirstOrDefault() == "--pin-zoom") { PinZoomTests(work, args.ElementAtOrDefault(1)); return 0; }
            if (args.FirstOrDefault() == "--zoom-motion") { ZoomMotion(); return 0; }
            if (args.FirstOrDefault() == "--history-scroll") { HistoryScroll(work, args.ElementAtOrDefault(1)); return 0; }
            if (args.FirstOrDefault() == "--date-rail") { TestDateRail(work, args.ElementAtOrDefault(1)); return 0; }
            if (args.FirstOrDefault() == "--video-filter") { VideoFilter(work, args.ElementAtOrDefault(1)); return 0; }
            if (args.Contains("--first-search")) { VerifyFirstSearch(work, args.Contains("--settings")); return 0; }
            if (args.Contains("--key-conflict")) { VerifyConflicts(work, args.Contains("--press-conflict")); return 0; }
            if (args.FirstOrDefault() == "--search-switch") { SearchSwitch(work, args.ElementAtOrDefault(1)); return 0; }
            if (args.FirstOrDefault() == "--native-index") { NativeIndex(work); return 0; }
            if (args.FirstOrDefault() == "--exclusions") { SearchExclusionTests(work, args.ElementAtOrDefault(1)); return 0; }
            if (args.FirstOrDefault() == "--real-search") { RealSearch(work, args[1]); return 0; }
            if (args.FirstOrDefault() == "--index-updates") { IndexUpdates(work, args.ElementAtOrDefault(1)); return 0; }
            if (!args.Contains("--managed")) { NativeIndex(work); }
            SearchSwitch(work, null);
            VideoFilter(work);
            SearchExclusionTests(work);
            IndexUpdates(work);
            CheckHiddenSearchStartup();
            VerifyConflicts(work);
            ProtocolChecks();
            PipeChecks();
            ResultPages();
            ResultMenu(work);
            Integration(work, args.FirstOrDefault(arg => !arg.StartsWith("--", StringComparison.Ordinal)));
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
            AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", before);
            if (Directory.GetParent(work)!.FullName == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
                Path.GetFileName(work).StartsWith("MoyingSearchTest-", StringComparison.Ordinal))
            {
                Directory.Delete(work, true);
            }
        }
    }

    private static void ResultPages()
    {
        var folders = Enumerable.Range(0, 625).Select(i => new SearchFolder(
            @"Q:\合同\" + i, Enumerable.Range(0, 131).Select(j => new IndexedName((j % 3 == 0 ? "合同" : "附件") + j + ".txt", false, 1)).ToArray())).ToArray();
        var matches = new FileQuery("合同", SearchKind.All).Run(folders, default);
        Check(matches.Count == 625 * 131 && matches.NameCount == 625 * 44, "跨目录分区和 64 位结果块的去重");
        foreach (int i in new[] { 0, 1, 43, 44, 63, 64, 255, 256, matches.NameCount - 1, matches.NameCount, matches.Count - 1 })
        {
            var item = matches[i];
            if (matches.Locate(item.FullPath, -1) != i || item.Entry.Name.StartsWith("合同") != (i < matches.NameCount))
            {
                throw new Exception("位图映射错误 " + i);
            }
        }
        var list = new SearchList(UiFonts.For(UiFontSize.Standard)) { Size = new Size(600, 360) };
        using (list)
        {
            var final = new FileQuery("合同", SearchKind.All).Run(folders, default, first =>
            {
                list.SetItems(first, "合同", "", false);
                list.MoveBy(280);
            });
            string path = list.Selected!.Value.FullPath;
            int top = Field<VScrollBar>(list, "scroll").Value;
            list.SetItems(final, "合同", "", true);
            Check(path == list.Selected!.Value.FullPath && top == Field<VScrollBar>(list, "scroll").Value, "补齐结果不改变已选路径和滚动位置");
        }
    }

    private static void PipeChecks()
    {
        string name = "Moying.Tests." + Guid.NewGuid().ToString("N");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var server = IndexBroker.Serve(IndexBroker.Create(name), cancel.Token);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Impersonation);
            client.Connect(3000);
            if (attempt == 0) { client.WriteByte(1); continue; }
            var request = new byte[37];
            BitConverter.TryWriteBytes(request.AsSpan(), IndexProtocol.Magic);
            client.Write(request);
            var reply = new byte[4];
            client.ReadExactly(reply);
            Check(BitConverter.ToInt32(reply) == IndexProtocol.Magic, "中断连接后管道继续响应 " + attempt);
            client.WriteByte(1);
        }
        cancel.Cancel();
        Check(server.Wait(3000), "关闭索引管道");
        using var responder = IndexBroker.Create(name);
        var respond = Task.Run(async () =>
        {
            await responder.WaitForConnectionAsync();
            await responder.ReadExactlyAsync(new byte[37]);
            using var reply = new BinaryWriter(responder, Encoding.UTF8, true);
            IndexProtocol.Write(reply, new DirectoryUpdate(true, new(1, 2), [@"C:\"]));
            if (responder.ReadByte() != 1) { throw new Exception("管道回执错误"); }
        });
        using var caller = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        caller.Connect(3000);
        var update = IndexClient.Exchange(caller, new SearchVolume(@"C:\", Guid.NewGuid().ToString("N"), false, true), default);
        Check(update.Full && update.Point.Next == 2 && respond.Wait(3000), "客户端完整接收回复后管道正常关闭");
    }

    private static void ProtocolChecks()
    {
        byte[] buf = new byte[80];
        BitConverter.TryWriteBytes(buf.AsSpan(8), 72);
        BitConverter.TryWriteBytes(buf.AsSpan(12), (ushort)2);
        BitConverter.TryWriteBytes(buf.AsSpan(16), 123UL);
        BitConverter.TryWriteBytes(buf.AsSpan(24), 5UL);
        BitConverter.TryWriteBytes(buf.AsSpan(60), 16);
        BitConverter.TryWriteBytes(buf.AsSpan(64), (ushort)4);
        BitConverter.TryWriteBytes(buf.AsSpan(66), (ushort)60);
        Encoding.Unicode.GetBytes("资料", buf.AsSpan(68));
        string? got = null;
        NtfsDirectories.ParsePage(buf, 80, (id, parent, _, name) => got = $"{parent}/{id}/{name}", true);
        Check(got == "5/123/资料", "解析 NTFS V2 目录记录");
        try { NtfsDirectories.ParsePage(buf, 77, (_, _, _, _) => { }, true); throw new Exception("截断未拒绝"); }
        catch (InvalidDataException) { Console.WriteLine("PASS 截断日志不能推进游标"); }
        using var pipe = new MemoryStream();
        using var w = new BinaryWriter(pipe, Encoding.UTF8, true);
        var update = new DirectoryUpdate(true, new(42, 100), [@"D:\资料", @"D:\"]);
        IndexProtocol.Write(w, update);
        pipe.Position = 0;
        var result = IndexProtocol.Read(new BinaryReader(pipe), @"D:\");
        Check(result.Folders.SequenceEqual(update.Folders) && result.Point == update.Point, "服务回复的目录和游标往返");
        pipe.Position = 0;
        try { IndexProtocol.Read(new BinaryReader(pipe), @"C:\"); throw new Exception("跨卷响应未拒绝"); }
        catch (InvalidDataException) { Console.WriteLine("PASS 拒绝错误卷"); }
        var local = SearchVolume.Connected();
        Check(local.Any(v => v.Root == Path.GetPathRoot(Environment.SystemDirectory) && !v.Portable), "识别本机系统盘和卷标识");
    }

    private static ISearchRows Query(SearchSession session, string word, SearchKind kind = SearchKind.All) =>
        session.PrepareQuery(word, kind, CancellationToken.None)();

    private static void Integration(string work, string? imageDir)
    {
        string root = Path.Combine(work, "demo");
        string Make(string path) => Path.Combine(root, path);
        void Touch(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Make(path))!);
            File.WriteAllText(Make(path), "正文专用词");
        }
        Touch(@"项目\麒麟云合同.docx");
        Touch(@"麒麟云\合同.pdf");
        Touch(@"归档\合同.pdf");
        Touch(@"合同附件\签字页.png");
        Touch(@"排除\报价单.xlsx");
        Touch("Report.TXT");
        File.SetAttributes(Make("Report.TXT"), FileAttributes.Hidden);
        var sample = new SearchVolume(root, "test", false, true);
        var storage = new SearchStorage(Path.Combine(work, "cache"));
        bool connected = true;
        SearchVolume[] Devices() => connected ? [sample] : [];
        var session = new SearchSession(storage, Devices);
        using (var launcher = new Form1(true, session))
        {
            var handle = launcher.Handle;
            launcher.Show();
            Application.DoEvents();
            Check(!storage.Started && session.Count == 0, "托盘启动不创建索引");
            var registry = Field<ShortcutRegistry>(launcher, "shortcuts");
            int id = Enumerable.Range(0x3100, 0x7000).First(i => registry.Resolve(i, out var hit) && hit.Action == CaptureAction.Search);
            // 走真实热键注册和消息入口，仅投递给本测试进程，不向其他桌面窗口发键。
            var ready = Stopwatch.StartNew();
            SendMessageTimeout(handle, HotKey.WM_HOTKEY, id, null, 2, 3000, out _);
            var window = Field<SearchForm>(launcher, "searchWindow");
            Console.WriteLine($"first WM_HOTKEY to visible={ready.Elapsed.TotalMilliseconds:F2} ms");
            Check(registry.Active(CaptureAction.Search) && window.Visible && IsWindowVisible(window.Handle), "注册文件搜索键并通过 WM_HOTKEY 唤起");
            var input = Field<TextBox>(window, "input");
            var list = Field<SearchList>(window, "list");
            Until(() => !session.Scanning && session.Count >= 10, "首次建库超时：" + session.Status);
            Check(storage.Started && window.Visible, "托盘首次唤起搜索并完成索引");
            input.Text = "合同";
            try { Until(() => list.ResultCount == 5 && list.NameCount == 4, "两阶段搜索"); }
            catch
            {
                var probe = Query(session, "合同");
                Console.WriteLine($"query={input.Text}, ui={list.NameCount}/{list.ResultCount}, source={probe.NameCount}/{probe.Count}, progress={Field<Label>(window, "status").Text}");
                throw;
            }
            Check(Query(session, "合同")[4].Entry.Name == "签字页.png", "先名称再路径且不同目录的同名文件均保留");
            Check(Query(session, "合同 .PDF").Count == 2 && Query(session, "*.pdf").Count == 2 &&
                Query(session, @"麒麟云\合同").Count == 1 && Query(session, @"\合同附件").Count == 2, "中英文路径、扩展名和组合词");
            Check(Query(session, "report").Count == 1 && Query(session, "正文专用词").Count == 0 &&
                Query(session, "合同", SearchKind.Image).Count == 1 && Query(session, "合同", SearchKind.Folder).Count == 1, "隐藏文件、类型筛选、正文不匹配");
            Check(Query(session, "合同")[0].Entry.Ticks > 0, "修改时间真实可用");
            Check(SearchAccess.CanList(Make("项目"), root), "普通用户有权列举测试目录");
            SaveImage(window, imageDir, "search");
            for (int pass = 0; pass < 35; pass++)
            {
                input.Text = "合同 .pdf";
                input.Text = "合同";
                Until(() => !Field<bool>(window, "waiting"), "等待完整批次");
                CheckBatch(list);
            }
            Console.WriteLine("PASS 35 次急速改词，路径补齐不回退");
            using (var options = new SearchPreferences(session, UiFonts.For(UiFontSize.Standard)))
            {
                options.Opacity = 0;
                options.Show(window);
                Application.DoEvents();
                SaveImage(options, imageDir, "options");
                options.Close();
            }
            Field<ToolStripMenuItem>(launcher, "traySearch").PerformClick();
            Check(ReferenceEquals(window, Field<SearchForm>(launcher, "searchWindow")), "重复唤起复用窗口");
            input.Text = "麒麟云"; input.Text = "无结果"; input.Text = "签字页";
            Until(() => list.ResultCount == 1 && list.Selected?.Entry.Name == "签字页.png", "迟到查询覆盖");
            var elapsed = Stopwatch.StartNew();
            File.WriteAllText(Make(@"归档\新文件.txt"), "1");
            Until(() => Query(session, "新文件").Count == 1, "新建文件更新");
            Console.WriteLine($"create={elapsed.Elapsed.TotalMilliseconds:F1} ms");
            elapsed.Restart();
            Directory.Move(Make("归档"), Make("已归档"));
            Until(() => Query(session, "已归档").Count == 3, "父目录改名");
            Console.WriteLine($"rename={elapsed.Elapsed.TotalMilliseconds:F1} ms");
            Check(Query(session, @"\归档\").Count == 0, "旧目录路径撤销");
            elapsed.Restart();
            File.Delete(Make(@"已归档\新文件.txt"));
            Until(() => Query(session, "新文件").Count == 0, "删除更新");
            Console.WriteLine($"delete={elapsed.Elapsed.TotalMilliseconds:F1} ms");
            Check(CreateHardLink(Make("硬链接.txt"), Make("Report.TXT"), 0), "建立测试硬链接别名");
            Until(() => Query(session, "硬链接").Count == 1 && Query(session, "report").Count == 1, "硬链接保留两个路径");
            File.Delete(Make("硬链接.txt"));
            Until(() => Query(session, "硬链接").Count == 0 && Query(session, "report").Count == 1, "删除一个链接后保留另一条");
            var privateDir = new DirectoryInfo(Make("项目"));
            var restricted = privateDir.GetAccessControl();
            var originalAcl = restricted.GetSecurityDescriptorBinaryForm();
            using var user = WindowsIdentity.GetCurrent();
            restricted.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
            // 普通变更延后一小时，撤权和恢复仍须在本轮测试超时前处理。
            session.Configure(session.Options with { UpdateIntervalSeconds = 3600 }, false);
            try
            {
                privateDir.SetAccessControl(restricted);
                Until(() => Query(session, "麒麟云合同").Count == 0, "撤销列举权限后必须移除不可见条目");
                Check(!SearchAccess.CanList(privateDir.FullName, root), "撤销目录权限后不允许旧结果打开");
            }
            finally
            {
                // 传入未修改过的 DirectorySecurity 不会写回 DACL，必须显式恢复访问规则。
                restricted.SetSecurityDescriptorBinaryForm(originalAcl, AccessControlSections.Access);
                privateDir.SetAccessControl(restricted);
            }
            Until(() => Query(session, "麒麟云合同").Count == 1, "权限恢复后重新收录");
            Check(session.Options.UpdateIntervalSeconds == 3600, "一小时周期内权限撤销和恢复仍优先处理");
            window.Close();
            Check(!window.Visible && session.Count > 0, "关闭窗口保留托盘索引");
            session.Configure(new SearchOptions { Excluded = [Make("排除")], Fast = true }, true);
            Until(() => !session.Scanning && session.Count == 9, "排除目录与服务回退 " + session.Status);
            Check(Query(session, "报价单").Count == 0 && Query(session, "排除").Count == 0, "排除目录及其子项");
            Check(session.Status.Contains("加速不可用"), "无服务时普通搜索仍可用");
            connected = false;
            Until(() => session.Count == 0, "断开卷应撤销结果");
            connected = true;
            Until(() => session.Count == 9 && !session.Scanning, "重挂卷应恢复索引");
        }

        Touch(@"离线\新增.txt");
        using var again = new SearchSession(storage, Devices);
        again.Start();
        Until(() => !again.Scanning && Query(again, "新增").Count == 1, "重开补齐变动");
        Check(again.Options.Excluded.Length == 1 && Query(again, "报价单").Count == 0, "重开保留排除项");
        using var bitmap = new Bitmap(520, 960);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.White);
        const string text = "快速查找文件\r\n\r\n打开文件搜索后，输入文件名或路径。按回车打开文件，也可以按 Ctrl + Enter 定位文件。\r\n\r\n文件名直接命中的项目会排在前面。即使你只记得所在的文件夹，也可以找到需要的文件。";
        g.DrawString(text, UiFonts.For(UiFontSize.Standard).Reading, Brushes.Black, new RectangleF(15, 15, 490, 905));
        foreach (bool translation in new[] { true, false })
        {
            using var view = new CaptureTextForm(bitmap, translation);
            // 在隔离测试窗中只绘制本地样例，不请求在线翻译。
            view.ShowInTaskbar = false;
            view.Opacity = 0;
            view.Show();
            Application.DoEvents();
            var original = Field<RichTextBox>(view, "original");
            original.Text = text;
            Field<RichTextBox>(view, "result").Text = "Find files quickly\r\n\r\nOpen file search and enter a name or path. Press Enter to open the file, or Ctrl + Enter to show its location.\r\n\r\nFile names that match appear first. Even if you only remember the folder, you can still find your file.";
            typeof(CaptureTextForm).GetMethod("RefreshActions", Hidden)!.Invoke(view, null);
            SaveImage(view, imageDir, translation ? "translation" : "ocr");
        }
    }

    private static void CheckBatch(SearchList list)
    {
        if (list.ResultCount != 5 || list.NameCount != 4) { throw new InvalidOperationException("旧批次覆盖最终结果"); }
    }

    private static void SaveImage(Form form, string? imageDir, string name)
    {
        if (string.IsNullOrEmpty(imageDir)) { return; }
        using var image = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size));
        image.Save(Path.Combine(imageDir, name + ".png"));
    }
}
