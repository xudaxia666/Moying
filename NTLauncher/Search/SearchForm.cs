using System.Diagnostics;

namespace NTLauncher.Search;

internal sealed class SearchForm : Form
{
    private sealed class SearchBox : TextBox
    {
        internal bool Composing { get; private set; }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x10D) { Composing = true; }
            if (m.Msg == 0x10E) { Composing = false; }
            base.WndProc(ref m);
        }
    }

    private readonly SearchSession session;
    private readonly UiFonts fonts;
    private readonly SearchBox input = new() { BorderStyle = BorderStyle.None, PlaceholderText = "搜索文件名、文件夹或路径", AccessibleName = "文件搜索" };
    private readonly ComboBox kind = new() { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, AccessibleName = "搜索类型" };
    private readonly Button clear = ActionButton("×"), configure = ActionButton("索引设置"), locate = ActionButton("定位"),
        copy = ActionButton("复制路径"), open = ActionButton("打开", true);
    private readonly Label status = new() { TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, UseMnemonic = false };
    private readonly SearchList list;
    private readonly ContextMenuStrip resultMenu = new() { ShowImageMargin = false };
    private readonly ToolStripMenuItem copyAddress = new("复制文件地址") { ShortcutKeyDisplayString = "Ctrl+Shift+C" };
    private readonly ToolStripMenuItem copyFile = new("复制文件");
    private FileHit? menuTarget;
    internal Action<object> WriteClipboard { get; init; } = ClipboardTransfer.Write;
    internal Action<ProcessStartInfo> Launch { get; init; } = info => Process.Start(info)?.Dispose();
    private readonly ToolTip tips = new();
    private readonly System.Windows.Forms.Timer updates = new() { Interval = 250 };
    private CancellationTokenSource? pending;
    private long revision = -1;
    private string notification = "";
    private long notificationUntil;
    private bool waiting;
    private long showWaitingAt;

    internal static Button ActionButton(string title, bool main = false)
    {
        var b = new Button
        {
            Text = title,
            AccessibleName = title,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand,
            BackColor = main ? Color.FromArgb(29, 102, 220) : Color.Transparent,
            ForeColor = main ? Color.White : CaptureStyle.Muted,
            UseVisualStyleBackColor = false
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = main ? Color.FromArgb(22, 85, 190) : Color.FromArgb(231, 240, 254);
        return b;
    }

    public SearchForm(SearchSession session, UiFontSize size)
    {
        this.session = session;
        fonts = UiFonts.For(size);
        Text = AppIdentity.Caption("文件搜索");
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        BackColor = Color.White;
        Font = fonts.Secondary;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = ResizeRedraw = true;
        StartPosition = FormStartPosition.Manual;
        list = new SearchList(fonts);
        input.Font = fonts.Reading;
        clear.Font = fonts.Reading;
        clear.AccessibleName = "清空搜索";
        status.Font = fonts.Compact;
        status.ForeColor = CaptureStyle.Muted;
        status.BackColor = Color.Transparent;
        kind.Items.AddRange(["全部类型", "文件夹", "文档", "PDF", "图片"]);
        kind.SelectedIndex = 0;
        Controls.AddRange([input, clear, kind, configure, list, status, locate, copy, open]);
        tips.SetToolTip(locate, "在文件资源管理器中选中（Ctrl + Enter）");
        tips.SetToolTip(open, "打开（Enter）");
        tips.SetToolTip(copy, "复制完整路径（Ctrl + Shift + C）");
        list.SelectionChanged += () => open.Enabled = copy.Enabled = locate.Enabled = list.Selected.HasValue;
        resultMenu.Font = fonts.Secondary;
        var showLocation = new ToolStripMenuItem("打开所在位置") { ShortcutKeyDisplayString = "Ctrl+Enter" };
        showLocation.Click += (_, _) => UseSelection(true, menuTarget);
        copyAddress.Click += (_, _) => CopySelection(menuTarget, false);
        copyFile.Click += (_, _) => CopySelection(menuTarget, true);
        resultMenu.Items.AddRange(new ToolStripItem[] { showLocation, copyAddress, copyFile });
        list.MenuRequested += (hit, location) =>
        {
            menuTarget = hit;
            copyAddress.Text = hit.Entry.IsDirectory ? "复制文件夹地址" : "复制文件地址";
            copyFile.Text = hit.Entry.IsDirectory ? "复制文件夹" : "复制文件";
            resultMenu.Show(list, location);
        };
        list.OpenRequested += () => UseSelection(false);
        open.Click += (_, _) => UseSelection(false);
        locate.Click += (_, _) => UseSelection(true);
        clear.Click += (_, _) => { input.Clear(); input.Focus(); };
        copy.Click += (_, _) => CopySelection(list.Selected, false);
        configure.Click += (_, _) =>
        {
            using var dialog = new SearchPreferences(session, fonts);
            if (dialog.ShowDialog(this) == DialogResult.OK && dialog.ScopeChanged) { Query(false); }
            input.Focus();
        };
        input.TextChanged += (_, _) => Query(false);
        kind.SelectedIndexChanged += (_, _) => { Query(false); input.Focus(); };
        updates.Tick += (_, _) =>
        {
            if (pending == null && revision != session.Revision) { Query(true); }
            ShowStatus();
        };
        VisibleChanged += (_, _) =>
        {
            updates.Enabled = Visible;
            if (!Visible)
            {
                // 关闭只释放结果快照；后台索引由托盘维护。
                resultMenu.Close();
                menuTarget = null;
                CancelQuery();
                list.SetItems(null, "", "", false);
            }
        };
        Resize += (_, _) => Arrange();
        DpiChanged += (_, _) => BeginInvoke(new Action(Arrange));
        var area = Screen.FromPoint(MousePosition).WorkingArea;
        MinimumSize = new(Math.Min(area.Width, LogicalToDeviceUnits(405)), Math.Min(area.Height, LogicalToDeviceUnits(280)));
        Size = new(Math.Min(area.Width, LogicalToDeviceUnits(660)), Math.Min(area.Height, LogicalToDeviceUnits(494)));
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 3);
        Arrange();
    }

    public void Reveal()
    {
        if (WindowState == FormWindowState.Minimized) { WindowState = FormWindowState.Normal; }
        bool opening = !Visible;
        if (opening) { Show(); }
        // 无论首次还是重复唤起都核对原生可见性，重复按键时保留已有查询和选中项。
        WindowVisibility.EnsureShown(this);
        Activate();
        input.Focus();
        input.SelectAll();
        if (opening) { Query(false); }
    }

    private void Arrange()
    {
        if (WindowState == FormWindowState.Minimized) { return; }
        int P(int n) => LogicalToDeviceUnits(n);
        int w = ClientSize.Width, h = ClientSize.Height, top = P(52), bottom = h - P(44);
        int actionWidth = Math.Max(P(76), TextRenderer.MeasureText("复制路径", Font).Width + P(12));
        configure.SetBounds(w - actionWidth - P(6), P(10), actionWidth, P(32));
        kind.SetBounds(configure.Left - P(104), (top - kind.PreferredHeight) / 2, P(99), kind.PreferredHeight);
        clear.SetBounds(kind.Left - P(34), P(9), P(31), P(34));
        input.SetBounds(P(41), (top - input.PreferredHeight) / 2, Math.Max(P(60), clear.Left - P(43)), input.PreferredHeight);
        list.SetBounds(0, top, w, Math.Max(1, bottom - top));
        open.SetBounds(w - P(77), bottom + P(6), P(67), P(32));
        copy.SetBounds(open.Left - actionWidth - P(5), open.Top, actionWidth, open.Height);
        locate.SetBounds(copy.Left - P(55), open.Top, P(55), open.Height);
        status.SetBounds(P(12), bottom, Math.Max(1, locate.Left - P(12)), h - bottom);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        int P(int n) => LogicalToDeviceUnits(n);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var pen = new Pen(Color.FromArgb(29, 102, 220), P(2));
        g.DrawEllipse(pen, P(13), P(17), P(14), P(14));
        g.DrawLine(pen, P(25), P(29), P(31), P(35));
        g.DrawLine(Pens.Gainsboro, 0, list.Top - 1, ClientSize.Width, list.Top - 1);
        g.DrawLine(Pens.Gainsboro, 0, list.Bottom, ClientSize.Width, list.Bottom);
    }

    private void ShowStatus()
    {
        string prefix = input.TextLength > 0 ? $"{list.ResultCount:N0} 项  ·  " : "";
        string value = Environment.TickCount64 < notificationUntil ? notification :
            prefix + (waiting && Environment.TickCount64 >= showWaitingAt ? "正在匹配路径…" : session.Status);
        if (status.Text != value)
        {
            status.Text = value;
            tips.SetToolTip(status, value + Environment.NewLine + session.Details);
        }
    }
    private void Note(string text)
    {
        notification = text;
        notificationUntil = Environment.TickCount64 + 4000;
        ShowStatus();
    }
    private void CancelQuery()
    {
        var previous = pending;
        pending = null;
        previous?.Cancel();
        previous?.Dispose();
    }

    private void Query(bool preserve)
    {
        if (!Visible || IsDisposed) { return; }
        long startedAt = SearchEvents.Log.IsEnabled() ? Stopwatch.GetTimestamp() : 0;
        CancelQuery();
        if (!preserve)
        {
            notificationUntil = 0;
            list.SetItems(null, "", "正在检索…", false);
        }
        clear.Visible = input.TextLength > 0;
        string text = input.Text;
        long generation = session.Generation;
        revision = session.Revision;
        var job = new CancellationTokenSource();
        var token = job.Token;
        pending = job;
        waiting = true;
        // 后台重算不改变状态提示。空白查询没有路径匹配阶段，用户输入后仅慢查询显示进度。
        showWaitingAt = preserve || string.IsNullOrWhiteSpace(text) ? long.MaxValue : Environment.TickCount64 + 200;
        // 两阶段都经同一窗体的消息队列提交。不能混用异步续体和 BeginInvoke，
        // 否则短查询完成很快时可能先显示完整结果，随后又被首批覆盖。
        void Deliver(ISearchRows? rows, bool complete, string? error = null)
        {
            if (job.IsCancellationRequested) { rows?.Dispose(); return; }
            // 消息排队后窗体可能直接销毁。交给列表前仍由本轮取消信号负责释放原生快照。
            var release = rows is NativeRows data ? token.Register(data.Dispose) : default;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    release.Dispose();
                    if (pending != job || IsDisposed || !Visible) { rows?.Dispose(); return; }
                    if (complete)
                    {
                        pending = null;
                        waiting = false;
                        job.Dispose();
                    }
                    if (generation != session.Generation) { rows?.Dispose(); return; }
                    if (error != null) { Note(error); return; }
                    string message = !complete ? "正在补充路径…" : session.Scanning ? "正在建立索引，结果可能不完整" :
                        session.Count == 0 ? session.Status : "没有匹配的文件或文件夹";
                    if (!complete || preserve || rows == null || list.ResultCount == 0 || list.ResultCount != rows.Count)
                    {
                        list.SetItems(rows, text, message, complete);
                    }
                    else { rows.Dispose(); }
                    if (complete)
                    {
                        ShowStatus();
                        if (startedAt != 0)
                        {
                            SearchEvents.Log.Completed(Stopwatch.GetElapsedTime(startedAt).Ticks / 10,
                                list.ResultCount, preserve ? 1 : 0, rows is NativeRows ? 1 : 0);
                        }
                    }
                }));
            }
            catch (InvalidOperationException) when (job.IsCancellationRequested || IsDisposed) { release.Dispose(); rows?.Dispose(); }
        }
        Func<ISearchRows> run;
        try
        {
            run = session.PrepareQuery(text, (SearchKind)kind.SelectedIndex, token,
                first => { if (!preserve) { Deliver(first, false); } });
        }
        catch (Exception e) { Deliver(null, true, "搜索失败：" + e.GetBaseException().Message); return; }
        _ = Task.Run(() =>
        {
            try
            {
                Deliver(run(), true);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception e) { Deliver(null, true, "搜索失败：" + e.GetBaseException().Message); }
        });
    }

    private string? SelectedPath(FileHit? target)
    {
        if (target is not FileHit item) { return null; }
        var path = item.FullPath;
        // 右键菜单打开期间可能发生改名、删除或索引重排。只允许操作原来点中的路径。
        if (list.Selected is not FileHit selected || selected.FullPath != path || selected.Entry.IsDirectory != item.Entry.IsDirectory)
        {
            Note("搜索结果已更新，请重新选择");
            return null;
        }
        if (!session.IsOnline(path) || !SearchAccess.CanList(item.Folder, Path.GetPathRoot(path)!) ||
            !(item.Entry.IsDirectory ? Directory.Exists(path) : File.Exists(path)))
        {
            Note("文件已移动、删除或无法访问");
            return null;
        }
        return path;
    }

    private void UseSelection(bool reveal) => UseSelection(reveal, list.Selected);

    private void UseSelection(bool reveal, FileHit? target)
    {
        try
        {
            string? path = SelectedPath(target);
            if (path == null) { return; }
            // 使用桌面用户身份，索引服务永远不代用户打开文件或执行命令。
            if (reveal)
            {
                Launch(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                    "/select,\"" + path + "\"")
                { UseShellExecute = false });
            }
            else { Launch(new ProcessStartInfo(path) { UseShellExecute = true }); }
            Hide();
        }
        catch (Exception e) { Note("打开失败：" + e.GetBaseException().Message); }
    }

    private void CopySelection(FileHit? target, bool asFile)
    {
        try
        {
            if (target is not FileHit item || SelectedPath(item) is not string path) { return; }
            if (asFile)
            {
                ClipboardTransfer.CopyFile(path, WriteClipboard);
                Note(item.Entry.IsDirectory ? "已复制文件夹" : "已复制文件");
            }
            else
            {
                WriteClipboard(path);
                Note("已复制完整路径");
            }
        }
        catch (Exception e) { Note("复制失败：" + e.GetBaseException().Message); }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (!input.Composing && !kind.DroppedDown)
        {
            if (keyData == Keys.Escape) { Hide(); return true; }
            if (keyData == (Keys.Control | Keys.Shift | Keys.C)) { CopySelection(list.Selected, false); return true; }
            if (keyData == (Keys.Control | Keys.Enter)) { UseSelection(true); return true; }
            if (input.Focused || list.Focused)
            {
                switch (keyData)
                {
                    case Keys.Up: list.MoveBy(-1); return true;
                    case Keys.Down: list.MoveBy(1); return true;
                    case Keys.PageUp: list.MoveBy(-list.PageSize); return true;
                    case Keys.PageDown: list.MoveBy(list.PageSize); return true;
                    case Keys.Enter: UseSelection(false); return true;
                }
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        base.OnFormClosing(e);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { CancelQuery(); updates.Dispose(); tips.Dispose(); resultMenu.Dispose(); }
        base.Dispose(disposing);
    }
}
