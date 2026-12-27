using System.Diagnostics;
using System.Runtime.InteropServices;
using NTLauncher.History;
using NTLauncher.Search;

namespace NTLauncher;

internal sealed partial class Form1 : Form
{
    private readonly SettingsFile settingsFile = new(Path.Combine(AppContext.BaseDirectory, "config.ini"));
    private LauncherSettings prefs;
    private readonly bool startInTray;
    private readonly NotifyIcon tray = new();
    private readonly ToolStripMenuItem traySearch = new("文件搜索");
    private readonly SearchSession searchSession;
    private SearchForm? searchWindow;
    private HistoryForm? historyWindow;
    private string historyEntryKey = "";
    private HistorySelection? pendingHistory;
    private readonly ContextMenuStrip menu = new();
    private readonly ToolStripMenuItem trayShot = new("截图"), trayRecord = new("屏幕录制"), trayPause = new("暂停 / 继续");
    private readonly ToolStripMenuItem trayAdminShot = new("管理员窗口截图快捷键")
    {
        ToolTipText = "只切换本次运行的授权。自动启用请在「通用设置 → 快捷键」中保存。"
    };
    private readonly Func<Shortcut, HotKeyRequest, Task<ElevatedScreenshotHotKey>> startAdminShot = ElevatedScreenshotHotKey.StartAsync;
    private readonly bool alreadyAdministrator = ElevatedScreenshotHotKey.IsAdministrator();
    private bool requestingAdminShot, revokingAdminShot, grantFailed;
    private HotKeyRequest requestedMode;
    private HotKeyGrant grant = HotKeyGrant.Missing;
    private int grantVersion;
    private Shortcut requestedAdminKey;
    private readonly LauncherHeader header;
    private readonly Panel home = new() { AccessibleName = "快捷操作" };
    private readonly LaunchTile shotTile = new("屏幕截图", LaunchAction.Screenshot);
    private readonly LaunchTile recordTile = new("屏幕录制", LaunchAction.Record);
    private readonly LaunchTile historyTile = new("历史图片组", LaunchAction.History);
    private readonly LaunchTile searchTile = new("文件搜索", LaunchAction.Search);
    private readonly LaunchTile files = new("录屏目录", LaunchAction.Folder) { AccessibleName = "打开录屏目录" };
    private readonly LaunchTile settingsTab = new("通用设置", LaunchAction.Settings);
    private readonly Label notice = new() { TextAlign = ContentAlignment.MiddleCenter, AutoEllipsis = true, ForeColor = LauncherStyle.Red };
    private readonly GeneralSettingsPage settings;
    private readonly AboutPage about;
    private readonly ToolTip tips = new();
    private ShortcutRegistry? shortcuts;
    private RecordingAreaForm? picker;
    private RecordingForm? toolbar;
    private bool exiting, loaded, resourcesDisposed;
    private LauncherPage currentPage;
    private string hotkeyError = "";
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    internal Form1(bool silent) : this(silent, SearchSession.ForLauncher()) { }

    internal Form1(bool silent, SearchSession session)
    {
        searchSession = session;
        prefs = settingsFile.Read();
        startInTray = silent;
        Text = AppIdentity.Title;
        AccessibleName = Text;
        Font = menu.Font = UiFonts.For(prefs.UiFontSize).Body;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = LauncherStyle.Paper;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        DoubleBuffered = true;
        ClientSize = new Size(428, 450);
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        header = new LauncherHeader(() => ShowPage(currentPage == LauncherPage.About)) { TabIndex = 2 };
        settings = new GeneralSettingsPage(Apply, () => ShowPage(false)) { Visible = false };
        settings.CheckAvailability = key => shortcuts?.CheckAvailability(key);
        settings.ReadCacheSize = searchSession.CacheSizeAsync;
        settings.ClearCache = ClearCacheAsync;
        settings.AuthorizeRequested += () =>
        {
            if (prefs.AutoElevateScreenshotHotKey) { SetAdminShot(true, HotKeyRequest.Authorize); }
        };
        settings.RevokeRequested += RevokeGrant;
        about = new AboutPage(header.Logo) { Visible = false };
        settings.AboutRequested += () => LayoutPage(LauncherPage.About);
        settings.SectionChanged += () =>
        {
            if (currentPage == LauncherPage.Settings)
            {
                LayoutPage(LauncherPage.Settings);
            }
        };
        home.Controls.AddRange([shotTile, recordTile, historyTile, searchTile, files, settingsTab, notice]);
        Controls.AddRange([home, settings, about, header]);
        shotTile.Click += (_, _) => TakeScreenshot();
        recordTile.Click += (_, _) => BeginSelection();
        historyTile.Click += (_, _) => ChooseHistory();
        searchTile.Click += (_, _) => OpenSearch();
        files.Click += (_, _) => OpenFolder();
        settingsTab.Click += (_, _) => ShowPage(true);
        BuildTray();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // 只改变非客户区的表现，仍用同一窗口句柄接收已注册的全局快捷键。
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
            int round = 2;
            DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        }
    }

    private void BuildTray()
    {
        tray.Icon = Icon;
        tray.Text = AppIdentity.Title;
        tray.ContextMenuStrip = menu;
        tray.Visible = true;
        trayShot.Click += (_, _) => TakeScreenshot();
        trayRecord.Click += (_, _) => { if (toolbar?.Busy == true) { toolbar.RecordShortcut(); } else { BeginSelection(); } };
        trayPause.Click += (_, _) => toolbar?.PauseOrResume();
        menu.Items.AddRange(new ToolStripItem[] { trayShot, trayRecord, trayPause, new ToolStripSeparator() });
        menu.Items.Add("长截图…", null, (_, _) => OpenWorkspace(CaptureMode.Long));
        traySearch.Click += (_, _) => OpenSearch();
        menu.Items.Add(traySearch);
        menu.Items.Add("打开" + AppIdentity.Name, null, (_, _) => ShowPage(false));
        menu.Items.Add("通用设置…", null, (_, _) => ShowPage(true));
        trayAdminShot.Click += (_, _) => SetAdminShot(shortcuts?.Elevated == null,
            grant == HotKeyGrant.Ready ? HotKeyRequest.Restore : HotKeyRequest.Session);
        menu.Items.Add(trayAdminShot);
        menu.Items.Add("打开录屏目录", null, (_, _) => OpenFolder());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出" + AppIdentity.Name, null, (_, _) => ExitLauncher());
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) { if (prefs.TrayClickScreenshot) { TakeScreenshot(); } else { ShowPage(false); } } };
    }
    protected override void SetVisibleCore(bool value)
    {
        // Application.Run 会尝试显示主窗体。托盘启动只创建接收热键的句柄，避免显示后再隐藏造成闪窗。
        if (value && startInTray && !loaded)
        {
            InitializeLauncher();
            return;
        }
        base.SetVisibleCore(value);
    }
    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        InitializeLauncher();
    }
    private void InitializeLauncher()
    {
        // 从托盘首次打开窗口仍会触发 Load，不能重复注册热键或再次申请授权。
        if (loaded)
        {
            return;
        }
        loaded = true;
        shortcuts = new ShortcutRegistry(Handle);
        hotkeyError = string.Join("；", shortcuts.Apply(prefs, () => { }, true));
        RefreshHome();
        LayoutPage(LauncherPage.Home);
        BeginInvoke(CompleteStartup);
    }
    private void CompleteStartup()
    {
        if (exiting)
        {
            return;
        }
        ResumeSearch();
        if (startInTray && prefs.RunTip)
        {
            tray.ShowBalloonTip(1800, AppIdentity.Title, hotkeyError.Length == 0 ? "已在系统托盘就绪" : hotkeyError, hotkeyError.Length == 0 ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }
        // 手动启动和开机启动都只尝试恢复。旧配置只代表偏好，绝不代表同意创建计划任务。
        if (prefs.AutoElevateScreenshotHotKey && shortcuts is { ScreenshotKey.Empty: false, Elevated: null })
        {
            SetAdminShot(true, HotKeyRequest.Restore);
        }
    }

    private void ResumeSearch()
    {
        // 从未打开过文件搜索时，静默启动不得触发扫描或服务授权。
        if (prefs.FileSearchEnabled && searchSession.HasHistory)
        {
            try { searchSession.Start(); }
            catch (Exception e) { tray.ShowBalloonTip(2500, "文件搜索", e.GetBaseException().Message, ToolTipIcon.Warning); }
        }
    }
    private void OpenSearch()
    {
        if (!prefs.FileSearchEnabled || exiting || picker != null || Form.ActiveForm?.Modal == true) { return; }
        try
        {
            searchSession.Start();
            if (searchWindow == null || searchWindow.IsDisposed) { searchWindow = new SearchForm(searchSession, prefs.UiFontSize); }
            searchWindow.Reveal();
        }
        catch (Exception e) { MessageBox.Show(e.GetBaseException().Message, "文件搜索"); }
    }

    private void ChooseHistory()
    {
        var presets = shortcuts?.HistoryPresets ?? [];
        if (presets.Length == 0) { ShowPage(true); settings.ShowArchiveSettings(); return; }
        if (presets.Length == 1) { OpenHistory(presets[0]); return; }
        HistoryForm.CreatePresetMenu(historyTile, presets, p => OpenHistory(p),
            (pendingHistory ?? prefs.LastHistoryPreset)?.Find(presets)).Open(preferBelow: true);
    }

    private void OpenHistory(ArchivePreset preset, string entryKey = "")
    {
        var presets = shortcuts?.HistoryPresets ?? [];
        if (exiting || picker != null || CapturingLong || Form.ActiveForm?.Modal == true || !presets.Contains(preset)) { return; }
        if (historyWindow is { IsDisposed: false } current)
        {
            // 窗内切组不改变唤起键。用同一个键收起时应保留正在浏览的组。
            if (current.Preset == preset || entryKey.Length > 0 && entryKey == historyEntryKey) { current.Close(); }
            else
            {
                current.SelectPreset(preset);
                if (current.Preset == preset) { historyEntryKey = entryKey; }
            }
            return;
        }
        // 首页明确选组优先。再次用原键打开时恢复上次选择，换用另一个独立历史键仍直达其绑定组。
        if (entryKey.Length > 0 && (pendingHistory ?? prefs.LastHistoryPreset) is { } last &&
            (last.EntryKey == entryKey || last.EntryKey.Length == 0 || !presets.Any(p => p.HistoryKey == last.EntryKey)) &&
            last.Find(presets) is { } remembered && remembered != preset && Directory.Exists(remembered.Folder))
        {
            preset = remembered;
        }
        var popup = new HistoryForm(presets, preset, prefs.UiFontSize, prefs.HistoryLayout)
        {
            ShowPin = ShowPin, ReadZoomStep = CurrentZoomStep, TimeDisplay = prefs.HistoryTime
        };
        popup.LayoutSelected += layout =>
        {
            Apply(prefs, prefs with { HistoryLayout = layout });
            settings.SyncHistoryLayout(prefs.HistoryLayout);
        };
        historyEntryKey = entryKey;
        historyWindow = popup;
        popup.Disposed += (_, _) =>
        {
            historyWindow = null;
            // Esc、失焦、复制、贴图和退出都会释放浮窗。只记录最终选择，快速切组不反复改写配置。
            if (presets.Length > 1) { RememberHistory(popup.Preset); }
        };
        popup.Show();
        WindowVisibility.EnsureShown(popup);
        popup.Activate();
    }

    private void RememberHistory(ArchivePreset preset)
    {
        var selection = new HistorySelection(preset.Folder, preset.AutoSaveKey, historyEntryKey);
        pendingHistory = null;
        if (prefs.LastHistoryPreset == selection || selection.Find(prefs.ArchivePresets) == null) { return; }
        try
        {
            // 浏览偏好单独提交，不重注册热键，也不影响通用设置页中尚未保存的草稿。
            var edited = prefs with { LastHistoryPreset = selection };
            settingsFile.Prepare(prefs, edited).Commit();
            prefs = edited;
        }
        catch (Exception ex)
        {
            pendingHistory = selection;
            if (!exiting)
            {
                tray.ShowBalloonTip(3000, "历史图片组", "本次选择仅在当前运行期间保留。" + ex.GetBaseException().Message, ToolTipIcon.Warning);
            }
        }
    }

    private Task<long> ClearCacheAsync()
    {
        // 先让界面解除对搜索快照、原生结果页和图片的引用，再停止写入并清理本副本的缓存。
        historyWindow?.Close();
        searchWindow?.Dispose();
        searchWindow = null;
        return searchSession.ClearCacheAsync();
    }
    internal void ShowPage(bool general)
    {
        if (IsDisposed)
        {
            return;
        }
        // 在同一设置会话内查看关于页不重新读盘，返回时保留展开分组、输入草稿和校验反馈。
        if (general && (currentPage == LauncherPage.Home || !Visible))
        {
            settings.LoadSettings(prefs);
            RefreshGrant();
        }
        if (general && toolbar is { Busy: false, Visible: true })
        {
            toolbar.TopMost = false;
        }
        if (!Visible)
        {
            Show();
        }
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }
        LayoutPage(general ? LauncherPage.Settings : LauncherPage.Home);
        Activate();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (currentPage == LauncherPage.About && keyData == Keys.Escape)
        {
            ShowPage(true);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void LayoutPage(LauncherPage page)
    {
        bool switching = currentPage != page;
        currentPage = page;
        bool general = page != LauncherPage.Home;
        var work = Screen.FromControl(this).WorkingArea;
        int P(int value) => LogicalToDeviceUnits(value);
        int warning = string.IsNullOrEmpty(hotkeyError) ? 0 : P(32);
        int width = Math.Min(P(page == LauncherPage.Settings ? 672 : general ? 504 : 428), Math.Max(1, work.Width - P(16)));
        int height = Math.Min(page switch
        {
            LauncherPage.About => P(AboutPage.LogicalHeight + 62),
            LauncherPage.Settings => P(settings.LogicalHeight + 62),
            _ => P(450) + warning
        }, Math.Max(1, work.Height - P(16)));
        int x = Left + (switching ? (Width - width) / 2 : 0);
        int y = Top + (switching ? (Height - height) / 2 : 0);
        SuspendLayout();
        // 预览只作用于当前设置会话（含关于页），返回首页或取消时一律恢复已提交的字号。
        Font = UiFonts.For(general ? settings.PreviewFontSize : prefs.UiFontSize).Body;
        Bounds = new Rectangle(Math.Clamp(x, work.Left, work.Right - width), Math.Clamp(y, work.Top, work.Bottom - height), width, height);
        int top = general ? P(62) : Math.Clamp(height - P(316) - warning, P(60), P(134));
        header.SetBounds(0, 0, width, top);
        header.Arrange(page);
        if (general)
        {
            home.Hide();
            settings.Visible = page == LauncherPage.Settings;
            about.Visible = page == LauncherPage.About;
            Control content = page == LauncherPage.Settings ? settings : about;
            content.SetBounds(0, top, width, Math.Max(1, height - top));
            if (page == LauncherPage.Settings)
            {
                settings.UpdateMetrics();
            }
        }
        else
        {
            settings.Hide();
            about.Hide();
            home.SetBounds(0, top, width, Math.Max(1, height - top));
            int footer = Math.Min(P(48), home.Height / 5);
            int folder = Math.Min(P(52), home.Height / 5);
            int tools = Math.Min(P(80), home.Height / 4);
            int rows = Math.Max(2, home.Height - footer - folder - tools - warning);
            shotTile.SetBounds(0, 0, width, rows / 2);
            recordTile.SetBounds(0, rows / 2, width, rows - rows / 2);
            historyTile.SetBounds(0, rows, width / 2, tools);
            searchTile.SetBounds(width / 2, rows, width - width / 2, tools);
            notice.SetBounds(P(12), rows + tools, width - P(24), warning);
            files.SetBounds(0, rows + tools + warning, width, folder);
            settingsTab.SetBounds(0, home.Height - footer, width, footer);
            home.Show();
        }
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            using var outline = CaptureStyle.Rounded(ClientRectangle, P(12));
            var previous = Region;
            Region = new Region(outline);
            previous?.Dispose();
        }
        ResumeLayout();
    }
    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (loaded)
        {
            BeginInvoke(new Action(() => LayoutPage(currentPage)));
        }
    }
    private void RefreshHome()
    {
        var fonts = UiFonts.For(prefs.UiFontSize);
        menu.Font = fonts.Body;
        notice.Font = fonts.Compact;
        if (currentPage == LauncherPage.Home)
        {
            Font = fonts.Body;
        }
        string key(CaptureAction a, string configured) => shortcuts?.Active(a) == true ? configured : string.IsNullOrEmpty(configured) || !prefs.HotkeysEnabled ? "未设快捷键" : "快捷键未启用";
        shotTile.Detail = key(CaptureAction.Screenshot, prefs.ScreenshotKey);
        var saves = shortcuts?.Presets(CaptureAction.AutoSave) ?? [];
        shotTile.Subtitle = saves.Length switch
        {
            0 => "",
            1 => "截图并保存   " + saves[0].AutoSaveKey,
            _ => $"截图并保存   {saves.Length} 组预设"
        };
        recordTile.Detail = key(CaptureAction.Record, prefs.RecordKey);
        var histories = shortcuts?.HistoryPresets ?? [];
        historyTile.Detail = histories.Length switch
        {
            0 => "设置图片组",
            1 => histories[0].HistoryKey.Length > 0 ? histories[0].HistoryKey : histories[0].DisplayName,
            _ => $"选择图片组（{histories.Length}）"
        };
        searchTile.Enabled = prefs.FileSearchEnabled;
        searchTile.Detail = prefs.FileSearchEnabled ? key(CaptureAction.Search, prefs.SearchKey) : "已停用";
        historyTile.Invalidate();
        searchTile.Invalidate();
        tips.SetToolTip(historyTile, histories.Length == 0 ? "在「截图与历史」中设置截图并保存快捷键和目录" :
            string.Join(Environment.NewLine, histories.Select(p => $"{p.DisplayName}  ·  {p.Folder}")));
        tips.SetToolTip(searchTile, prefs.FileSearchEnabled ? searchTile.Detail : "请在「启动与托盘」中启用文件搜索");
        shotTile.Enabled = trayShot.Enabled = prefs.ScreenshotEnabled;
        shotTile.Invalidate();
        recordTile.Invalidate();
        trayShot.ShortcutKeyDisplayString = shortcuts?.Active(CaptureAction.Screenshot) == true ? prefs.ScreenshotKey : "";
        bool activeShot = shortcuts?.Active(CaptureAction.Screenshot) == true;
        // 主程序本身已提升时，原注册已经适用于管理员窗口，无需再启动同权限的助手。
        bool alreadyAdmin = alreadyAdministrator;
        trayAdminShot.Checked = shortcuts?.Elevated != null || (alreadyAdmin && activeShot);
        trayAdminShot.Enabled = !alreadyAdmin && !requestingAdminShot && !revokingAdminShot && activeShot;
        settings.ShowGrant(grant, requestingAdminShot || revokingAdminShot, grantFailed, alreadyAdmin);
        trayRecord.ShortcutKeyDisplayString = shortcuts?.Active(CaptureAction.Record) == true ? prefs.RecordKey : "";
        trayPause.ShortcutKeyDisplayString = shortcuts?.Active(CaptureAction.Pause) == true ? prefs.PauseKey : "";
        traySearch.ShortcutKeyDisplayString = shortcuts?.Active(CaptureAction.Search) == true ? prefs.SearchKey : "";
        traySearch.Enabled = prefs.FileSearchEnabled;
        traySearch.ToolTipText = prefs.FileSearchEnabled ? "" : "在通用设置的「启动与托盘」中启用文件搜索";
        trayPause.Visible = toolbar?.Busy == true;
        files.Detail = prefs.Folder;
        files.AccessibleDescription = prefs.Folder;
        files.Invalidate();
        tips.SetToolTip(files, prefs.Folder);
        tips.SetToolTip(shotTile, saves.Length == 0 ? shotTile.Detail : "点击仅截图，按快捷键截图并保存" + Environment.NewLine +
            string.Join(Environment.NewLine, saves.Select(p =>
                p.Name.Length == 0 ? $"{p.AutoSaveKey}  ·  {p.Folder}" : $"{p.AutoSaveKey}  ·  {p.Name}  ·  {p.Folder}")));
        tips.SetToolTip(recordTile, recordTile.Detail);
        notice.Text = hotkeyError;
        notice.Visible = notice.Text.Length > 0;
        tips.SetToolTip(notice, notice.Text);
    }

    private void Apply(LauncherSettings before, LauncherSettings edited, StartupRegistration? startup = null)
    {
        var (next, write) = settingsFile.Prepare(before, edited);
        var previousShot = shortcuts?.ScreenshotKey;
        bool autoChanged = next.AutoElevateScreenshotHotKey != prefs.AutoElevateScreenshotHotKey;
        bool changedKeys = next.HotkeysEnabled != prefs.HotkeysEnabled || next.ScreenshotEnabled != prefs.ScreenshotEnabled ||
            next.ScreenshotKey != prefs.ScreenshotKey || next.RecordKey != prefs.RecordKey || next.PauseKey != prefs.PauseKey ||
            !next.ArchivePresets.SequenceEqual(prefs.ArchivePresets) ||
            next.SearchKey != prefs.SearchKey || next.FileSearchEnabled != prefs.FileSearchEnabled;
        void Commit()
        {
            // 截图和录屏工具条只保存自身参数，只有通用设置允许修改 Windows 启动项。
            if (startup == null)
            {
                write();
                return;
            }
            if (startup.CanEdit && startup.IsCurrent != edited.AutoRun && next.AutoRun != edited.AutoRun)
            {
                // 仅修复登记路径时，INI 值可能和原快照相同。磁盘偏好若已被改写，不能提交相反的启动项。
                throw new IOException("开机启动设置已变化，请重新打开通用设置。");
            }
            startup.Commit(edited.AutoRun, write);
        }
        if ((changedKeys || startup != null) && shortcuts != null)
        {
            hotkeyError = string.Join("；", shortcuts.Apply(next, Commit));
        }
        else
        {
            Commit();
        }
        bool searchChanged = prefs.FileSearchEnabled != next.FileSearchEnabled;
        bool closeHistory = changedKeys || prefs.UiFontSize != next.UiFontSize;
        if ((prefs.UiFontSize != next.UiFontSize || !next.FileSearchEnabled) && searchWindow != null)
        {
            searchWindow.Dispose();
            searchWindow = null;
        }
        bool pinZoomChanged = prefs.PinnedZoomEnabled != next.PinnedZoomEnabled;
        prefs = next;
        if (closeHistory) { historyWindow?.Close(); }
        if (pinZoomChanged)
        {
            foreach (var pin in pinned.ToArray()) { pin.SetZoomEnabled(next.PinnedZoomEnabled); }
        }
        // 写盘和快捷键事务都成功后再切换生命周期。关闭时先取消查询、释放窗口持有的原生页。
        if (searchChanged)
        {
            if (next.FileSearchEnabled) { ResumeSearch(); }
            else { searchSession.Disable(); }
        }
        RefreshHome();
        toolbar?.RefreshTools();
        // 仅在设置保存成功且偏好或实际截图键变化时更新授权。保存字号、截图参数等不重复弹窗。
        if (startup != null && (autoChanged || (next.AutoElevateScreenshotHotKey && previousShot != shortcuts?.ScreenshotKey)))
        {
            // 改键和恢复全局快捷键不重新申请管理员权限，必须主动开启并成功保存才可发起首次授权。
            SetAdminShot(next.AutoElevateScreenshotHotKey, autoChanged && edited.AutoElevateScreenshotHotKey &&
                !before.AutoElevateScreenshotHotKey ? HotKeyRequest.Authorize : HotKeyRequest.Restore);
        }
    }
    private void TakeScreenshot() => OpenWorkspace(CaptureMode.Screenshot);
    private void BeginSelection() => OpenWorkspace(CaptureMode.Recording);
    private void OpenWorkspace(CaptureMode mode, ScreenshotArchive? archive = null)
    {
        if (longEditor is { IsDisposed: false, Visible: true } && mode == CaptureMode.Long)
        {
            longEditor.ReactivateLongEditor();
            return;
        }
        if (mode != CaptureMode.Recording && !prefs.ScreenshotEnabled)
        {
            return;
        }
        if (CapturingLong)
        {
            MessageBox.Show("请先完成或取消当前长截图。", "截图");
            return;
        }
        if (picker != null)
        {
            picker.Activate();
            return;
        }
        if (mode == CaptureMode.Recording && toolbar?.Busy == true)
        {
            toolbar.BringForward();
            return;
        }
        bool hideLauncher = mode != CaptureMode.Screenshot || prefs.Screenshot.HideMoying;
        bool fromHome = hideLauncher && Visible, fromBar = hideLauncher && toolbar is { Visible: true, Busy: false };
        var foreground = WindowHideLease.GetForegroundWindow();
        // 冻结桌面与窗口层级前保留可见的墨影窗体，让单击贴合和手动框选得到同一幅画面。
        void HideLauncher()
        {
            ShareCard.Dismiss();
            historyWindow?.Close();
            Hide();
            toolbar?.SuspendSelection();
        }
        if (hideLauncher) { HideLauncher(); }
        DwmFlush();
        try
        {
            var before = prefs;
            var surface = new RecordingAreaForm(mode, foreground, before.ScreenshotEnabled, toolbar?.Busy != true,
                before.Screenshot, before.UiFontSize) { Archive = archive };
            picker = surface;
            surface.FormClosed += (_, _) =>
            {
                RememberScreenshotSettings(before, surface);
                var selected = surface.Choice;
                var action = surface.ActionTaken;
                var bounds = surface.OutputBounds;
                var result = surface.TakeOutput();
                var lease = surface.TakeWindowLease();
                var selectedMode = surface.Mode;
                picker = null;
                if (exiting || Disposing || IsDisposed || !IsHandleCreated)
                {
                    result?.Dispose();
                    lease?.Dispose();
                    return;
                }
                BeginInvoke(new Action(() =>
                {
                    if (exiting)
                    {
                        result?.Dispose();
                        lease?.Dispose();
                        return;
                    }
                    // 从截图切换到实时采集后，沿用录屏、长截图原来的避让和工具条恢复逻辑。
                    if (!hideLauncher && (action == ImageAction.Long || selected != null && selectedMode == CaptureMode.Recording))
                    {
                        fromBar = toolbar is { Visible: true, Busy: false };
                        HideLauncher();
                        DwmFlush();
                    }
                    if (action != ImageAction.None)
                    {
                        void RestorePending()
                        {
                            if (fromBar && !exiting && toolbar is { IsDisposed: false, Busy: false })
                            {
                                toolbar.RestoreSelection();
                            }
                        }
                        if (action != ImageAction.Long)
                        {
                            lease?.Dispose();
                            RestorePending();
                        }
                        try
                        {
                            CompleteScreenshotAction(action, bounds, result, lease, RestorePending, archive);
                        }
                        finally { result?.Dispose(); }
                        return;
                    }
                    if (selected != null && selectedMode == CaptureMode.Recording)
                    {
                        recordingHidden?.Dispose();
                        recordingHidden = lease;
                        if (toolbar == null || toolbar.IsDisposed)
                        {
                            toolbar = new RecordingForm(selected, () => prefs, (b, n) => Apply(b, n), () => ShowPage(true), BeginSelection);
                            toolbar.RecordingStatusChanged += status =>
                            {
                                if (toolbar.Busy) { recordingStarted = true; }
                                else if (recordingStarted) { ReleaseRecordingWindow(); }
                                tray.Text = status.Length == 0 ? AppIdentity.Title : AppIdentity.Caption(status);
                                trayRecord.Text = toolbar.Busy ? "停止录屏" : "屏幕录制";
                                RefreshHome();
                            };
                            toolbar.FormClosed += (_, _) => { ReleaseRecordingWindow(); toolbar = null; RefreshHome(); };
                        }
                        toolbar.ShowTarget(selected);
                    }
                    else
                    {
                        lease?.Dispose();
                        if (fromBar)
                        {
                            toolbar?.RestoreSelection();
                        }
                        else if (fromHome)
                        {
                            Show();
                            Activate();
                        }
                    }
                }));
            };
            surface.Show();
            surface.Activate();
        }
        catch (Exception ex) { picker = null; if (fromBar) { toolbar?.RestoreSelection(); } else if (fromHome) { Show(); Activate(); } MessageBox.Show(ex.GetBaseException().Message, "选择录制范围"); }
    }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == HotKey.WM_HOTKEY && shortcuts != null && shortcuts.Resolve(m.WParam.ToInt32(), out var command))
        {
            HandleShortcut(command);
            return;
        }
        base.WndProc(ref m);
    }
    private void HandleShortcut(ShortcutRegistry.Binding command)
    {
        var (action, key, preset) = command;
        if (currentPage == LauncherPage.Settings && Visible && settings.ActiveEditor is { } editor)
        {
            editor.CaptureShortcut(key);
            return;
        }
        if (Form.ActiveForm?.Modal == true)
        {
            return;
        }
        switch (action)
        {
            case CaptureAction.Search:
                OpenSearch();
                break;
            case CaptureAction.Screenshot:
            case CaptureAction.AutoSave:
                OpenWorkspace(CaptureMode.Screenshot, preset == null ? null : new ScreenshotArchive(preset.Folder, preset.Grouping));
                break;
            case CaptureAction.History:
                if (preset != null) { OpenHistory(preset, key.ToString()); }
                break;
            case CaptureAction.Record:
                if (toolbar?.Busy == true)
                {
                    toolbar.RecordShortcut();
                }
                else if (picker != null)
                {
                    picker.Activate();
                }
                else if (toolbar is { Visible: true })
                {
                    toolbar.RecordShortcut();
                }
                else
                {
                    BeginSelection();
                }
                break;
            case CaptureAction.Pause:
                toolbar?.PauseOrResume();
                break;
        }
    }
    private async void RefreshGrant()
    {
        int version = ++grantVersion;
        var state = await Task.Run(HotKeyTask.Inspect).ConfigureAwait(false);
        // 托盘入口没有稳定的同步上下文。异步查询不能在后台线程更新提示，也不能覆盖新一轮授权。
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (exiting || version != grantVersion || requestingAdminShot || revokingAdminShot) { return; }
                grant = state;
                settings.ShowGrant(grant, false, grantFailed, alreadyAdministrator);
            }));
        }
        catch (InvalidOperationException) { } // 窗口已经退出。
    }

    private async void RevokeGrant()
    {
        if (exiting || requestingAdminShot || revokingAdminShot || shortcuts == null) { return; }
        if (MessageBox.Show(this, "将停止当前助手，删除此 Windows 用户的截图快捷键任务和助手副本。普通截图仍可用。确定撤销授权吗？",
            AppIdentity.Caption("撤销授权"), MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) != DialogResult.Yes) { return; }
        revokingAdminShot = true;
        requestedAdminKey = default;
        RefreshHome();
        bool wasActive = shortcuts.Elevated?.IsScheduled == true;
        Exception? failure = null;
        try
        {
            if (wasActive) { shortcuts.DisableElevated(); }
            await Task.Run(() => HotKeyTask.Change(false)).ConfigureAwait(false);
        }
        catch (Exception ex) { failure = ex; }
        try { BeginInvoke(new Action(() => CompleteRevocation(wasActive, failure))); }
        catch (InvalidOperationException) { }
    }

    private void CompleteRevocation(bool wasActive, Exception? failure)
    {
        revokingAdminShot = false;
        if (exiting || shortcuts == null) { return; }
        if (failure == null)
        {
            grant = HotKeyGrant.Missing;
            grantFailed = false;
        }
        else
        {
            ShowAdminShotError(failure is System.ComponentModel.Win32Exception { NativeErrorCode: 1223 }
                ? "已取消撤销，仍保留原授权。" : failure.Message);
            if (wasActive && prefs.AutoElevateScreenshotHotKey) { SetAdminShot(true, HotKeyRequest.Restore); }
        }
        RefreshHome();
        RefreshGrant();
    }

    private void SetAdminShot(bool enable, HotKeyRequest mode)
    {
        if (shortcuts == null || exiting || alreadyAdministrator) { return; }
        // 设置页和托盘共用一个请求。用户在等待期间改键、关闭，只按最后一次选择接手。
        requestedAdminKey = enable ? shortcuts.ScreenshotKey : default;
        requestedMode = mode;
        if (requestingAdminShot || revokingAdminShot) { return; }
        if (requestedAdminKey.Empty || (mode == HotKeyRequest.Authorize && shortcuts.Elevated?.IsScheduled == false))
        {
            try { shortcuts.DisableElevated(); }
            catch (InvalidOperationException ex) { ShowAdminShotError(ex.Message); }
            RefreshHome();
        }
        if (requestedAdminKey.Empty || requestedAdminKey == shortcuts.Elevated?.Key) { return; }
        requestingAdminShot = true;
        grantVersion++;
        RefreshHome();
        _ = RequestAdminShotAsync(requestedAdminKey, mode);
    }

    private async Task RequestAdminShotAsync(Shortcut key, HotKeyRequest mode)
    {
        ElevatedScreenshotHotKey? worker = null;
        Exception? failure = null;
        try { worker = await startAdminShot(key, mode).ConfigureAwait(false); }
        catch (Exception ex) { failure = ex; }
        // 启动和托盘入口的同步上下文可能不同，注册与控件变更统一交还窗口线程。
        try { BeginInvoke(new Action(() => CompleteAdminShotRequest(key, mode, worker, failure))); }
        catch (InvalidOperationException) { worker?.Dispose(); }
    }
    private void CompleteAdminShotRequest(Shortcut key, HotKeyRequest mode, ElevatedScreenshotHotKey? worker, Exception? failure)
    {
        requestingAdminShot = false;
        if (exiting || shortcuts == null || requestedAdminKey != key || shortcuts.ScreenshotKey != key)
        {
            worker?.Dispose();
            if (!exiting)
            {
                RefreshHome();
                if (!requestedAdminKey.Empty && requestedAdminKey == shortcuts?.ScreenshotKey)
                {
                    SetAdminShot(true, requestedMode);
                }
            }
            return;
        }
        try
        {
            if (worker == null)
            {
                // 恢复失败只更新设置状态。开机不弹窗、不通知、不转为临时提权。
                if (mode != HotKeyRequest.Session)
                {
                    grantFailed = true;
                    RefreshGrant();
                }
                if (mode == HotKeyRequest.Restore) { return; }
                ShowAdminShotError(failure switch
                {
                    System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } => "已取消授权，仍可在普通窗口使用截图快捷键。",
                    OperationCanceledException => "等待截图快捷键辅助进程超时。",
                    _ => failure?.Message ?? "无法启动截图快捷键辅助进程。"
                });
                return;
            }
            shortcuts.EnableElevated(worker);
            _ = ListenForAdminShotAsync(worker);
            if (mode != HotKeyRequest.Session)
            {
                grant = HotKeyGrant.Ready;
                grantFailed = false;
            }
            if (mode != HotKeyRequest.Restore)
            {
                tray.ShowBalloonTip(1800, AppIdentity.Name, $"本次运行可在管理员窗口按 {key} 截图。", ToolTipIcon.Info);
            }
        }
        catch (Exception ex)
        {
            grantFailed = mode != HotKeyRequest.Session;
            if (mode != HotKeyRequest.Restore || !shortcuts.Active(CaptureAction.Screenshot))
            {
                ShowAdminShotError(ex is OperationCanceledException ? "等待截图快捷键辅助进程超时。" : ex.Message);
            }
        }
        finally { RefreshHome(); }
    }
    private async Task ListenForAdminShotAsync(ElevatedScreenshotHotKey worker)
    {
        bool pressed;
        do
        {
            pressed = await worker.WaitForPressAsync().ConfigureAwait(false);
            try
            {
                // 管道回调可能在线程池中运行。注册必须回到创建窗口的线程，否则 Windows 返回 1408。
                bool received = pressed;
                BeginInvoke(new Action(() => OnAdminShotSignal(worker, received)));
            }
            catch (InvalidOperationException) { return; } // 退出时窗口句柄可能已经释放。
        } while (pressed);
    }
    private void OnAdminShotSignal(ElevatedScreenshotHotKey worker, bool pressed)
    {
        // 设置页录键、模态窗口和已有选区沿用普通热键的判断，忽略上一轮授权已排队的通知。
        if (exiting || shortcuts?.Elevated != worker)
        {
            return;
        }
        if (pressed)
        {
            HandleShortcut(shortcuts.Screenshot);
            return;
        }
        try
        {
            shortcuts.DisableElevated();
            grantFailed = worker.IsScheduled;
            ShowAdminShotError("辅助进程已退出，已恢复普通窗口截图快捷键。");
        }
        catch (InvalidOperationException ex) { ShowAdminShotError(ex.Message); }
        RefreshHome();
    }
    private void ShowAdminShotError(string message)
    {
        if (!exiting)
        {
            if (shortcuts?.Active(CaptureAction.Screenshot) != true)
            {
                hotkeyError = string.IsNullOrEmpty(hotkeyError) ? message : hotkeyError + "；" + message;
                if (Visible && currentPage == LauncherPage.Home)
                {
                    LayoutPage(currentPage);
                }
            }
            tray.ShowBalloonTip(3000, trayAdminShot.Text ?? AppIdentity.Name, message, ToolTipIcon.Warning);
        }
    }
    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(prefs.Folder);
            Process.Start(new ProcessStartInfo(prefs.Folder) { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show(this, ex.GetBaseException().Message, "打开录屏目录"); }
    }
    private void ExitLauncher()
    {
        // 按用户确认的路径落盘或交给剪贴板后再允许退出，避免后台编码被进程退出打断。
        if (searchSession.Clearing)
        {
            MessageBox.Show("请等待索引清理完成。", "退出" + AppIdentity.Name);
            return;
        }
        if (ImageFinish.HasPendingOutput)
        {
            MessageBox.Show("请等待图片复制或保存完成。", "退出" + AppIdentity.Name);
            return;
        }
        if (longEditor is { IsDisposed: false, Visible: true })
        {
            longEditor.ReactivateLongEditor();
            MessageBox.Show(longEditor, "请先保存或关闭正在编辑的长截图。", "退出" + AppIdentity.Name);
            return;
        }
        if (longActive)
        {
            MessageBox.Show("请先完成或取消当前长截图。", "退出" + AppIdentity.Name);
            return;
        }
        if (toolbar?.Busy == true)
        {
            toolbar.BringForward();
            MessageBox.Show(toolbar, "请先停止录制或等待保存完成。", "退出" + AppIdentity.Name);
            return;
        }
        exiting = true;
        Close();
    }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !resourcesDisposed)
        {
            resourcesDisposed = true;
            exiting = true;
            ReleaseRecordingWindow();
            longEditor?.Dispose();
            longHidden?.Dispose();
            picker?.Dispose();
            toolbar?.Dispose();
            shortcuts?.Dispose();
            historyWindow?.Dispose();
            foreach (var pin in pinned.ToArray()) { pin.Dispose(); }
            searchWindow?.Dispose();
            searchSession.Dispose();
            tray.Visible = false;
            tray.Dispose();
            menu.Dispose();
            tips.Dispose();
        }
        base.Dispose(disposing);
    }
}
