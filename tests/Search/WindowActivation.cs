using System.Diagnostics;
using System.Runtime.InteropServices;
using NTLauncher;
using NTLauncher.History;
using NTLauncher.Search;

internal static partial class Program
{
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint handle);

    private static bool ShownOnScreen(Form window) =>
        !window.IsDisposed && window.IsHandleCreated && window.Visible && IsWindowVisible(window.Handle) &&
        window.WindowState != FormWindowState.Minimized && Screen.AllScreens.Any(s => s.Bounds.IntersectsWith(window.Bounds));

    private static bool HiddenStart(params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        }
        foreach (var argument in arguments) { start.ArgumentList.Add(argument); }
        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        if (child.WaitForExit(15000))
        {
            Console.Write(output.GetAwaiter().GetResult());
            Console.Error.Write(error.GetAwaiter().GetResult());
            return child.ExitCode == 0;
        }
        child.Kill();
        child.WaitForExit();
        throw new TimeoutException($"隐藏启动测试超时 {string.Join(' ', arguments)}");
    }

    private static void CheckHiddenSearchStartup()
    {
        // 系统的首次显示指令仅消费一次，两种实际入口必须各启一个新进程。
        foreach (bool settings in new[] { false, true })
        {
            Check(settings ? HiddenStart("--first-search", "--settings") : HiddenStart("--first-search"),
                settings ? "从设置页首次唤起搜索" : "从隐藏托盘首次唤起搜索");
        }
    }

    private static void CheckWindowVisibility(string work, string[] args)
    {
        if (args.Length == 1)
        {
            // 每种窗口必须在新进程里首次显示，否则先打开的普通窗口会消耗隐藏启动指令。
            var failures = new List<string>();
            foreach (string scenario in new[] { "editor", "home", "settings", "pin", "share", "record", "ink", "history", "extract", "translate" })
            {
                if (!HiddenStart("--window-visibility", scenario)) { failures.Add(scenario); }
            }
            CheckHiddenSearchStartup();
            if (failures.Count != 0) { throw new InvalidOperationException("隐藏启动异常入口 " + string.Join(", ", failures)); }
            return;
        }
        const UiFontSize size = UiFontSize.Standard;
        var screen = Screen.PrimaryScreen!;
        var rect = new Rectangle(screen.WorkingArea.Left + 64, screen.WorkingArea.Top + 116, 340, 230);
        using var image = new Bitmap(rect.Width, rect.Height);
        using (var graphics = Graphics.FromImage(image)) { graphics.Clear(Color.CornflowerBlue); }
        void AssertShown(Form form, string label)
        {
            Application.DoEvents();
            Check(ShownOnScreen(form), $"{label} managed={form.Visible} native={form.IsHandleCreated && IsWindowVisible(form.Handle)} state={form.WindowState}");
        }
        string name = args[1];
        switch (name)
        {
            case "editor":
            case "home":
            case "settings":
            {
                using var launcher = new Form1(true, new SearchSession(new SearchStorage(Path.Combine(work, "cache")), () => []));
                _ = launcher.Handle;
                launcher.Show();
                Application.DoEvents();
                Check(!launcher.Visible && !IsWindowVisible(launcher.Handle), "托盘启动不显示主窗口");
                if (name != "editor")
                {
                    launcher.ShowPage(name == "settings");
                    AssertShown(launcher, name);
                    break;
                }
                using var editor = (RecordingAreaForm)typeof(Form1).GetMethod("EditLongScreenshot", Hidden)!
                    .Invoke(launcher, [new Bitmap(520, 1850), null])!;
                AssertShown(editor, "首次打开长图编辑器");
                var canvas = Field<ScreenshotCanvas>(editor, "editing");
                canvas.Redact([new Rectangle(40, 40, 60, 30)], canvas.ContentVersion);
                editor.WindowState = FormWindowState.Minimized;
                Application.DoEvents();
                Field<ContextMenuStrip>(launcher, "menu").Items.OfType<ToolStripMenuItem>()
                    .Single(item => item.Text == "长截图…").PerformClick();
                AssertShown(editor, "从托盘重新打开最小化的长图");
                Check(ReferenceEquals(Field<RecordingAreaForm>(launcher, "longEditor"), editor) &&
                    canvas.HasRedaction && !launcher.Visible, "复用编辑器和遮盖记录，主窗口仍留在托盘");
                editor.WindowState = FormWindowState.Minimized;
                Application.DoEvents();
                bool ownerRestored = false;
                using var closeNotice = new System.Windows.Forms.Timer { Interval = 50 };
                closeNotice.Tick += (_, _) => EnumThreadWindows(GetCurrentThreadId(), (handle, _) =>
                {
                    // 仅确认当前测试线程里属于这个编辑器的退出提示，不接触用户实例。
                    if (GetWindow(handle, 4) != editor.Handle || !IsWindowVisible(handle) || IsWindowEnabled(editor.Handle)) { return true; }
                    ownerRestored = ShownOnScreen(editor);
                    PostTestMessage(handle, 0x10, 0, 0);
                    return false;
                }, 0);
                closeNotice.Start();
                typeof(Form1).GetMethod("ExitLauncher", Hidden)!.Invoke(launcher, null);
                closeNotice.Stop();
                Check(ownerRestored && ShownOnScreen(editor) && canvas.HasRedaction && !launcher.IsDisposed,
                    "退出提示前已恢复长图，确认后仍能继续编辑");
                break;
            }
            case "pin":
                using (var pin = new PinnedCaptureForm(image, rect)) { pin.Show(); AssertShown(pin, name); }
                break;
            case "share":
                using (var share = new ShareCard("测试会话", UiFonts.For(size).Compact, image, ReadOnlyMemory<byte>.Empty, 0))
                {
                    share.Show();
                    AssertShown(share, name);
                    Check(!share.ContainsFocus, "分享提示不抢焦点");
                }
                break;
            case "record":
                var target = CaptureTarget.Area(screen, rect);
                using (var bar = new RecordingForm(target, () => new LauncherSettings(), (_, _) => { }, () => { }, () => { }))
                {
                    bar.ShowTarget(target);
                    AssertShown(bar, name);
                    AssertShown(Field<Form>(bar, "frame"), "录屏选区边框");
                    bar.SuspendSelection();
                    Check(!IsWindowVisible(bar.Handle), "重选时保留主动隐藏状态");
                    bar.RestoreSelection();
                    AssertShown(bar, "重选返回录屏工具条");
                }
                break;
            case "ink":
                using (var ink = new RecordingInk(rect))
                {
                    ink.BeginDrawing(InkTool.Pen);
                    AssertShown(ink, name);
                    AssertShown(Field<Form>(ink, "input"), "录屏标注输入层");
                }
                break;
            case "history":
                using (var history = new HistoryForm(work, size))
                {
                    history.Show();
                    WindowVisibility.EnsureShown(history);
                    AssertShown(history, name);
                }
                break;
            case "extract":
            case "translate":
                using (var text = new CaptureTextForm(image, name == "translate"))
                {
                    text.Show();
                    AssertShown(text, name);
                }
                break;
            default: throw new ArgumentException(name);
        }
    }

    private static void VerifyFirstSearch(string work, bool settings)
    {
        var storage = new SearchStorage(Path.Combine(work, "cache"));
        using var launcher = new Form1(true, new SearchSession(storage, () => []));
        var handle = launcher.Handle;
        launcher.Show();
        Application.DoEvents();
        if (settings) { launcher.ShowPage(true); Application.DoEvents(); }
        var registry = Field<ShortcutRegistry>(launcher, "shortcuts");
        int id = Enumerable.Range(0x3100, 0x7000).First(i => registry.Resolve(i, out var hit) && hit.Action == CaptureAction.Search);
        void Press() => SendMessageTimeout(handle, HotKey.WM_HOTKEY, id, null, 2, 3000, out _);
        Press();
        Application.DoEvents();
        var form = Field<SearchForm>(launcher, "searchWindow");
        Check(storage.Started && registry.Active(CaptureAction.Search), "收到搜索快捷键并初始化搜索");
        for (int n = 0; n < 3; n++)
        {
            if (n == 1) { form.WindowState = FormWindowState.Minimized; Press(); }
            if (n == 2) { form.Close(); Field<ToolStripMenuItem>(launcher, "traySearch").PerformClick(); }
            Application.DoEvents();
            var input = Field<TextBox>(form, "input");
            Console.WriteLine($"settings={settings} step={n} managed={form.Visible} native={IsWindowVisible(form.Handle)} focus={input.Focused}");
            Check(form.Visible && IsWindowVisible(form.Handle) && input.Focused &&
                form.WindowState != FormWindowState.Minimized && Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(form.Bounds)),
                "搜索窗口在屏幕上可见且输入框获得焦点");
        }
    }
}
