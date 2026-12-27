namespace NTLauncher;

internal sealed partial class GeneralSettingsPage : UserControl
{
    private LauncherSettings original = new();
    private readonly FontSizePicker fontSize = new();
    public UiFontSize PreviewFontSize => fontSize.Value;
    private readonly StartupRegistration startup = new(AppIdentity.ExecutablePath);
    private readonly Label startupHint = Caption("");
    private readonly LauncherSwitch autoCopyVideo = new("录制完成后自动复制视频"), hideToolbarAfterCopy = new("复制成功后自动收起工具条");
    private readonly ShortcutEditor shot = new(), record = new(), pause = new(), search = new();
    private readonly ShortcutEditor copyColor = new() { ForSelection = true };
    private readonly LauncherSwitch autoAdminShot = new("自动启用管理员窗口截图快捷键") { Name = "autoAdminShot" };
    private readonly LauncherSwitch searchEnabled = new("启用文件搜索") { Name = "searchEnabled" };
    private readonly Label adminShotHint = Caption("");
    private readonly LauncherButton grantShot = new("立即授权"), revokeShot = new("撤销授权");
    private HotKeyGrant grant;
    private bool grantBusy, grantFailed, alreadyAdministrator;
    internal event Action? AuthorizeRequested, RevokeRequested;
    private readonly LauncherSwitch enable = new("启用全局快捷键"), speaker = new("系统声音"), mic = new("麦克风"),
        pointer = new("录入光标"), clicks = new("突出鼠标点击"), auto = new("开机时在托盘启动"),
        trayShot = new("单击托盘直接截图"), tip = new("启动时提示"), captureEnabled = new("启用截图");
    private readonly FolderField folderField = new();
    private TextBox folder => folderField.Editor;
    private readonly SettingsChoice<int> fps = new("默认帧率", [15, 30, 60], n => n + " 帧/秒");
    private readonly SettingsChoice<WindowFrameRateMode> windowFrameRate = new("窗口帧率模式",
        [WindowFrameRateMode.Auto, WindowFrameRateMode.Fixed, WindowFrameRateMode.Variable], mode => mode switch
        {
            WindowFrameRateMode.Fixed => "固定帧率",
            WindowFrameRateMode.Variable => "可变帧率",
            _ => "自动（有声优先同步）"
        });
    private readonly SettingsSection keysHeader = new("快捷键", LauncherStyle.Glyph.Keyboard);
    private readonly SettingsSection recordHeader = new("录制默认值", LauncherStyle.Glyph.Video);
    private readonly SettingsSection trayHeader = new("启动与托盘", LauncherStyle.Glyph.Power);
    private readonly Panel scrolling = new() { AutoScroll = true }, page = new();
    private readonly Panel keyboard = new(), recording = new(), tray = new();
    private readonly AboutButton aboutButton = new();
    private readonly Label feedback = Caption(""), pathLabel = Caption("保存目录"),
        fpsLabel = Caption("帧率"), modeLabel = Caption("窗口帧率模式");
    private readonly LauncherButton browse = new("浏览…"), commit = new("保存设置") { Primary = true }, cancelButton = new("取消");
    private readonly (Label Label, ShortcutEditor Editor)[] shortcuts;
    private readonly ToolTip tips = new();
    private readonly HashSet<(ShortcutEditor Editor, string Key)> editedKeys = new();
    private string shortcutWarning = "";
    internal Func<Shortcut, string?>? CheckAvailability { get; set; }
    public ShortcutEditor? ActiveEditor => shortcuts.FirstOrDefault(row => row.Editor.Focused).Editor;
    public event Action? SectionChanged;
    public event Action? AboutRequested;

    // 分组之间切换不改变窗口尺寸，保留其它分组的草稿。小屏时只滚动中间区域。
    private const int BodyHeight = 388;
    private const int ContentHeight = FontSizePicker.LogicalHeight + 32 + BodyHeight;
    public int LogicalHeight => ContentHeight + 82;
    private (SettingsSection Header, Panel Page)[] Sections =>
        [(keysHeader, keyboard), (archiveHeader, archive), (recordHeader, recording), (trayHeader, tray), (cacheHeader, cache)];

    public GeneralSettingsPage(Action<LauncherSettings, LauncherSettings, StartupRegistration> persist, Action cancel)
    {
        BackColor = LauncherStyle.Paper;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        ResizeRedraw = true;
        shortcuts = [(Caption("截图"), shot), (Caption("录屏 / 停止"), record),
            (Caption("暂停 / 继续"), pause), (Caption("文件搜索"), search), (Caption("选区复制色值"), copyColor),
            (Caption("截图并保存"), autoSave), (Caption("历史图片组（可选）"), history)];
        keyboard.Controls.AddRange([enable, autoAdminShot, adminShotHint, grantShot, revokeShot]);
        grantShot.Click += (_, _) => AuthorizeRequested?.Invoke();
        revokeShot.Click += (_, _) => RevokeRequested?.Invoke();
        autoAdminShot.CheckedChanged += (_, _) => UpdateAdminShotHint();
        tips.SetToolTip(autoAdminShot, "开启并保存时，为当前 Windows 用户创建仅运行截图快捷键助手的计划任务。关闭开关只暂停自动启用。");
        adminShotHint.ForeColor = LauncherStyle.Muted;
        enable.CheckedChanged += (_, _) => UpdateAdminShotHint();
        captureEnabled.CheckedChanged += (_, _) => UpdateAdminShotHint();
        shot.TextChanged += (_, _) => UpdateAdminShotHint();
        foreach (var (label, editor) in shortcuts)
        {
            editor.AccessibleName = label.Text + "快捷键";
            editor.CheckAvailability = key => CheckAvailability?.Invoke(key);
            editor.TextChanged += (_, _) => tips.SetToolTip(editor, editor.Text + "\n" + editor.AccessibleDescription);
            editor.Captured += edited =>
            {
                editedKeys.Add((edited, edited.Text));
                ValidateShortcuts(edited);
            };
            tips.SetToolTip(editor, editor.AccessibleDescription);
            (editor == autoSave || editor == history ? archive : keyboard).Controls.AddRange([label, editor]);
        }
        BuildStorage();
        history.AccessibleName = "历史图片组快捷键";

        recording.Controls.AddRange([pathLabel, folderField, browse, fpsLabel, fps, modeLabel, windowFrameRate,
            speaker, mic, pointer, clicks, autoCopyVideo, hideToolbarAfterCopy]);
        browse.Click += (_, _) => ChooseFolder(folder, "选择默认保存目录");
        tray.Controls.AddRange([auto, startupHint, trayShot, tip, captureEnabled, searchEnabled]);
        tips.SetToolTip(searchEnabled, "关闭后停止索引和搜索并释放内存，保留磁盘缓存、搜索范围和快捷键设置。");
        searchEnabled.CheckedChanged += (_, _) =>
        {
            search.Enabled = searchEnabled.Checked;
            ValidateShortcuts(search);
        };
        startupHint.ForeColor = LauncherStyle.Muted;

        fontSize.ValueChanged += () =>
        {
            if (feedback.Text == "设置已保存")
            {
                feedback.Text = "";
            }
            SectionChanged?.Invoke();
        };
        page.Controls.Add(fontSize);
        foreach (var (header, body) in Sections)
        {
            header.Click += (_, _) => Expand(header);
            page.Controls.AddRange([header, body]);
        }
        scrolling.Controls.Add(page);
        page.Paint += (_, e) =>
        {
            using var line = new Pen(LauncherStyle.Divider);
            e.Graphics.DrawLine(line, fontSize.Left, fontSize.Bottom, fontSize.Right, fontSize.Bottom);
            int x = keysHeader.Right + LogicalToDeviceUnits(16);
            e.Graphics.DrawLine(line, x, keysHeader.Top, x, page.Height - LogicalToDeviceUnits(16));
        };
        aboutButton.Click += (_, _) => AboutRequested?.Invoke();
        feedback.AccessibleName = "保存反馈";
        feedback.TextChanged += (_, _) =>
        {
            tips.SetToolTip(feedback, feedback.Text);
            ArrangeFooterText();
        };
        cancelButton.Click += (_, _) => cancel();
        commit.Click += (_, _) =>
        {
            try
            {
                // 折叠的分组也要参加校验及原子保存。只有持久化成功后才能用新设置覆盖原始快照。
                var draft = Draft();
                persist(original, draft, startup);
                original = draft;
                if (presets.Count != draft.AdditionalPresets.Length + 1)
                {
                    // 新增后未填写的空白组不占用快捷键，也不写入配置。
                    LoadPresets(draft, presets.Take(presetIndex).Count(p => !p.Empty));
                }
                UpdateAdminShotHint();
                editedKeys.Clear();
                ShowStartup();
                if (trayHeader.Expanded)
                {
                    UpdateMetrics();
                }
                feedback.ForeColor = CaptureStyle.Teal;
                feedback.Text = "设置已保存";
            }
            catch (Exception ex)
            {
                feedback.ForeColor = LauncherStyle.Red;
                feedback.Text = ex.GetBaseException().Message;
            }
        };
        Controls.AddRange([scrolling, aboutButton, feedback, cancelButton, commit]);
        Expand(keysHeader);
    }

    private static Label Caption(string title) => new()
    {
        Text = title, TextAlign = ContentAlignment.MiddleLeft,
        AutoEllipsis = true, ForeColor = LauncherStyle.Ink, UseMnemonic = false
    };

    private void Expand(SettingsSection current)
    {
        scrolling.AutoScrollPosition = Point.Empty;
        foreach (var (header, body) in Sections)
        {
            header.Expanded = header == current;
            header.AccessibleDescription = header.Expanded ? "当前分组" : "切换分组";
            body.Visible = header.Expanded;
            header.Invalidate();
        }
        SectionChanged?.Invoke();
        if (current == cacheHeader) { _ = ShowCacheSizeAsync(); }
        if (current.Bottom > scrolling.Height) { scrolling.ScrollControlIntoView(current); }
    }

    public void UpdateMetrics()
    {
        int P(int value) => LogicalToDeviceUnits(value);
        var fonts = UiFonts.For(PreviewFontSize);
        adminShotHint.Font = startupHint.Font = feedback.Font = fonts.Compact;
        folder.Font = fps.Font = windowFrameRate.Font = fonts.Secondary;
        int footer = P(82), margin = P(20), gap = P(10);
        scrolling.SetBounds(0, 0, Width, Math.Max(1, Height - footer));
        int bar = scrolling.Height < P(ContentHeight) ? SystemInformation.VerticalScrollBarWidth : 0;
        int w = Math.Max(P(562), Width - bar - margin * 2);
        int top = FontSizePicker.LogicalHeight;
        page.SetBounds(scrolling.AutoScrollPosition.X, scrolling.AutoScrollPosition.Y, w + margin * 2, P(ContentHeight));
        fontSize.SetBounds(margin, 0, w, P(top));
        int bodyLeft = P(208), index = 0;
        foreach (var (header, body) in Sections)
        {
            header.SetBounds(P(16), P(top + 16 + index++ * 50), P(148), P(44));
            if (header.Expanded)
            {
                body.SetBounds(bodyLeft, P(top + 16), w + margin - bodyLeft, P(BodyHeight));
            }
        }
        w += margin - bodyLeft;
        int x = Math.Min(P(165), w - P(148));
        int row = 0;
        foreach (var (label, editor) in shortcuts)
        {
            int y = P(editor == autoSave ? 70 : editor == history ? 214 : 118 + row++ * 38);
            int height = P(editor == autoSave || editor == history ? 34 : 36);
            if (editor == history) { label.Font = PreviewFontSize == UiFontSize.ExtraLarge ? fonts.Secondary : fonts.Body; }
            label.SetBounds(0, y, x, height);
            editor.SetBounds(x, y, w - x, height);
        }
        ArrangeStorage(w, fonts);
        if (keysHeader.Expanded)
        {
            enable.SetBounds(0, P(3), w, P(39));
            autoAdminShot.SetBounds(0, P(42), w, P(38));
            grantShot.Font = revokeShot.Font = fonts.Compact;
            ArrangeGrant(w);
        }
        if (recordHeader.Expanded)
        {
            int label = P(120), half = (w - P(32)) / 2;
            int pathWidth = Math.Max(P(78), pathLabel.PreferredWidth + P(4));
            pathLabel.SetBounds(0, 0, pathWidth, P(34));
            folderField.SetBounds(pathWidth, 0, w - pathWidth - P(78), P(34));
            browse.SetBounds(w - P(71), 0, P(71), P(34));
            fpsLabel.SetBounds(0, P(40), label, P(34));
            fps.SetBounds(w - P(120), P(40), P(120), P(34));
            modeLabel.SetBounds(0, P(80), label, P(34));
            int modeWidth = Math.Min(w - label, P(218));
            windowFrameRate.SetBounds(w - modeWidth, P(80), modeWidth, P(34));
            speaker.SetBounds(0, P(120), half, P(38));
            mic.SetBounds(w - half, P(120), half, P(38));
            pointer.SetBounds(0, P(158), half, P(38));
            clicks.SetBounds(w - half, P(158), half, P(38));
            autoCopyVideo.SetBounds(0, P(196), w, P(38));
            hideToolbarAfterCopy.SetBounds(0, P(234), w, P(38));
        }
        if (trayHeader.Expanded)
        {
            auto.SetBounds(0, 0, w, P(39));
            startupHint.SetBounds(0, P(39), w, P(36));
            int y = startupHint.Text.Length > 0 ? 75 : 44;
            trayShot.SetBounds(0, P(y), w, P(39));
            tip.SetBounds(0, P(y + 39), w, P(39));
            captureEnabled.SetBounds(0, P(y + 78), w, P(39));
            searchEnabled.SetBounds(0, P(y + 117), w, P(39));
        }
        int mid = Height - footer / 2;
        commit.SetBounds(Width - margin - P(112), mid - P(18), P(112), P(36));
        cancelButton.SetBounds(commit.Left - gap - P(75), commit.Top, P(75), commit.Height);
        ArrangeFooterText();
        Invalidate();
    }

    private void ArrangeFooterText()
    {
        int P(int value) => LogicalToDeviceUnits(value);
        int left = P(20), width = Math.Max(1, cancelButton.Left - left - P(10));
        // 提示按实际行数紧随关于入口，避免遮挡可点击区域或保存按钮。
        int message = feedback.Text.Length == 0 ? 0 : Math.Min(P(50), feedback.GetPreferredSize(new Size(width, 0)).Height);
        int top = commit.Top + (commit.Height - P(30) - message) / 2;
        aboutButton.SetBounds(left, top, Math.Min(P(100), width), P(30));
        feedback.SetBounds(left, aboutButton.Bottom, width, message);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        int left = LogicalToDeviceUnits(20);
        using var line = new Pen(LauncherStyle.Divider);
        e.Graphics.DrawLine(line, left, scrolling.Bottom, Width - left, scrolling.Bottom);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            tips.Dispose();
        }
        base.Dispose(disposing);
    }

    public void LoadSettings(LauncherSettings p)
    {
        editedKeys.Clear();
        shortcutWarning = "";
        foreach (var row in shortcuts) { row.Editor.Conflict = false; }
        original = p;
        fontSize.Value = p.UiFontSize;
        shot.Text = p.ScreenshotKey;
        record.Text = p.RecordKey;
        pause.Text = p.PauseKey;
        search.Text = p.SearchKey;
        copyColor.Text = p.Screenshot.CopyColorKey.ToString();
        enable.Checked = p.HotkeysEnabled;
        autoAdminShot.Checked = p.AutoElevateScreenshotHotKey;
        autoCopyVideo.Checked = p.AutoCopyVideo;
        hideToolbarAfterCopy.Checked = p.HideToolbarAfterCopy;
        folder.Text = p.Folder;
        fps.Value = p.Fps;
        LoadPresets(p);
        showPixelLoupe.Checked = p.Screenshot.ShowPixelLoupe;
        copyColor.Enabled = showPixelLoupe.Checked;
        hideMoying.Checked = p.Screenshot.HideMoying;
        historyLayout.Value = p.HistoryLayout;
        historyTime.Value = p.HistoryTime;
        doubleClickToFinish.Checked = p.Screenshot.DoubleClickToFinish;
        pinnedZoom.Checked = p.PinnedZoomEnabled;
        zoomStep.Value = p.ZoomStepPercent;
        UpdateArchiveHint();
        windowFrameRate.Value = p.WindowFrameRate;
        speaker.Checked = p.Speaker;
        mic.Checked = p.Mic;
        pointer.Checked = p.Pointer;
        clicks.Checked = p.Clicks;
        startup.Refresh();
        ShowStartup();
        tip.Checked = p.RunTip;
        trayShot.Checked = p.TrayClickScreenshot;
        captureEnabled.Checked = p.ScreenshotEnabled;
        searchEnabled.Checked = p.FileSearchEnabled;
        search.Enabled = p.FileSearchEnabled;
        UpdateAdminShotHint();
        feedback.Text = "";
        Expand(keysHeader);
    }
    internal void ShowGrant(HotKeyGrant value, bool busy, bool failed, bool administrator)
    {
        grant = value;
        grantBusy = busy;
        grantFailed = failed;
        alreadyAdministrator = administrator;
        UpdateAdminShotHint();
    }

    private bool ShowRevoke => grant is HotKeyGrant.Ready or HotKeyGrant.Repair;
    private bool ShowAuthorize => original.AutoElevateScreenshotHotKey && autoAdminShot.Checked &&
        !alreadyAdministrator && (grant != HotKeyGrant.Ready || grantFailed);

    private void ArrangeGrant(int width)
    {
        int P(int value) => LogicalToDeviceUnits(value);
        int right = width;
        foreach (var (button, show) in new[] { (revokeShot, ShowRevoke), (grantShot, ShowAuthorize) })
        {
            button.Visible = show;
            if (!show) { continue; }
            right -= P(88);
            button.SetBounds(right, P(81), P(88), P(31));
            right -= P(6);
        }
        adminShotHint.SetBounds(0, P(80), Math.Max(1, right), P(33));
    }

    private void UpdateAdminShotHint()
    {
        // 暂停全局快捷键或清空截图键时保留偏好，只有实际注册成功的截图键才会请求授权。
        string reason = !enable.Checked ? "请先启用全局快捷键。" :
            !captureEnabled.Checked ? "请先在「启动与托盘」中启用截图。" :
            string.IsNullOrWhiteSpace(shot.Text) ? "请先设置截图快捷键。" : "";
        autoAdminShot.Enabled = reason.Length == 0;
        grantShot.AccessibleName = grantShot.Text = grant == HotKeyGrant.Ready ? "重试启用" : grant == HotKeyGrant.Repair ? "重新授权" : "立即授权";
        grantShot.Enabled = !grantBusy && autoAdminShot.Enabled && shot.Text == original.ScreenshotKey;
        revokeShot.Enabled = !grantBusy;
        adminShotHint.Text = grantBusy ? "正在处理授权…" :
            reason.Length > 0 ? reason :
            alreadyAdministrator ? "当前已以管理员身份运行。" :
            ShowAuthorize ? (grantFailed ? "未启用，普通截图可用。" : "等待授权，普通截图可用。") :
            grant == HotKeyGrant.Ready ? (autoAdminShot.Checked ? "已授权，启动时自动启用。" : "已保留授权，自动启用已关闭。") :
            "首次开启并保存需授权，以后启动不再询问。";
        ArrangeGrant(keyboard.Width);
        autoAdminShot.AccessibleDescription = adminShotHint.Text;
        tips.SetToolTip(adminShotHint, adminShotHint.Text);
    }
    private void ShowStartup()
    {
        auto.Enabled = startup.CanEdit;
        auto.CheckState = startup.ReadFailed ? CheckState.Indeterminate :
            startup.IsCurrent ? CheckState.Checked : CheckState.Unchecked;
        startupHint.Text = startup switch
        {
            { ReadFailed: true } => "无法读取开机启动项，本次保存不会修改它。",
            { IsBuildOutput: true, IsCurrent: true } => "当前从开发目录自启，请取消后在安装目录开启。",
            { IsBuildOutput: true } => "请从安装目录开启自启动，避免编译影响日常使用。",
            { IsCurrent: false, HasLegacyEntry: true } => "已检测到旧版启动项，勾选并保存可切换到墨影。",
            { IsCurrent: false, HasEntry: true } => "启动项与当前程序不符，勾选并保存可改用当前程序。",
            { IsCurrent: false } when original.AutoRun => "启动项已缺失，勾选并保存可恢复。",
            _ => ""
        };
        startupHint.Visible = startupHint.Text.Length > 0;
    }
    private ArgumentException ValidationError(Control field, string message)
    {
        // 校验覆盖所有分组，要把被折叠的错误项带回视野，不能重新读盘丢掉其它草稿。
        var header = field == folder ? recordHeader : archive.Contains(field) ? archiveHeader : keysHeader;
        if (!header.Expanded)
        {
            Expand(header);
        }
        field.Focus();
        scrolling.ScrollControlIntoView(field);
        return new ArgumentException(message);
    }

    private readonly record struct KeyField(string Label, ShortcutEditor Editor, string Text, int Preset = -1);

    private IEnumerable<KeyField> KeyFields()
    {
        foreach (var (label, editor) in shortcuts)
        {
            if (editor == autoSave || editor == history || editor == search && !searchEnabled.Checked ||
                editor == copyColor && !showPixelLoupe.Checked) { continue; }
            yield return new(label.Text, editor, editor.Text);
        }
        for (int i = 0; i < presets.Count; i++)
        {
            string prefix = presets.Count > 1 ? (presets[i].Name.Length > 0 ? presets[i].Name : $"预设 {i + 1}") + " · " : "";
            yield return new(prefix + "截图并保存", autoSave, presets[i].AutoSaveKey, i);
            yield return new(prefix + "历史图片组", history, presets[i].HistoryKey, i);
        }
    }

    private void ValidateShortcuts(ShortcutEditor? current)
    {
        // 优先标出正在编辑的键。冲突只存在于草稿，保留可编辑状态以便互换两个动作。
        foreach (var (_, editor) in shortcuts)
        {
            if (editor.Conflict) { editor.Conflict = false; editor.Invalidate(); }
        }
        string? error = null;
        var fields = KeyFields().ToArray();
        KeyField field = default;
        foreach (var item in fields.OrderByDescending(f => f.Editor == current && (f.Preset < 0 || f.Preset == presetIndex))
                     .ThenByDescending(f => f.Preset == presetIndex))
        {
            field = item;
            var box = item.Editor;
            if (!Shortcut.TryParse(item.Text, out var parsed, box.ForSelection))
            {
                error = "请输入有效组合键或使用 Backspace 清除。";
                break;
            }
            if (parsed.Empty) { continue; }
            foreach (var peerField in fields)
            {
                if (item == peerField) { continue; }
                var other = peerField.Editor;
                if (box == shot && other == autoSave || box == autoSave && other == shot) { continue; }
                // 选区取色是局部键，只和实际启用的全局动作互斥。
                if ((box.ForSelection || other.ForSelection) &&
                    (!enable.Checked || (box == shot || other == shot || box == autoSave || other == autoSave) && !captureEnabled.Checked)) { continue; }
                if (Shortcut.TryParse(peerField.Text, out var peer, other.ForSelection) && peer == parsed)
                {
                    error = $"{parsed} 与「{peerField.Label}」相同，请换键。";
                    break;
                }
            }
            if (error != null) { break; }
            // 未启用的旧配置不能阻止修改无关选项。新录入的全局键即使总开关关闭也要验证。
            if (editedKeys.Contains((box, item.Text)) && Shortcut.Valid(parsed))
            {
                error = CheckAvailability?.Invoke(parsed);
                if (error != null) { break; }
            }
        }
        if (error != null)
        {
            // 保存时定位到发生冲突的预设。实时录入时不能因为其它组有误而跳走。
            if (field.Preset >= 0 && field.Preset != presetIndex)
            {
                if (current == null) { SelectPreset(field.Preset); }
                else { error = field.Label + "：" + error; }
            }
            if (field.Preset < 0 || field.Preset == presetIndex)
            {
                field.Editor.Conflict = true;
                field.Editor.Invalidate();
            }
            shortcutWarning = error;
            feedback.ForeColor = LauncherStyle.Red;
            feedback.Text = error;
            if (current == null) { throw ValidationError(field.Editor, error); }
        }
        else
        {
            if (feedback.Text == shortcutWarning || feedback.Text == "设置已保存") { feedback.Text = ""; }
            shortcutWarning = "";
        }
    }

    private LauncherSettings Draft()
    {
        ValidateShortcuts(null);
        Shortcut.TryParse(copyColor.Text, out var colorKey, forSelection: true);
        if (!Path.IsPathFullyQualified(folder.Text.Trim()))
        {
            throw ValidationError(folder, "请选择完整的保存目录。");
        }
        for (int i = 0; i < presets.Count; i++)
        {
            var preset = presets[i];
            if (preset.ConfigurationError() is not string error) { continue; }
            SelectPreset(i);
            throw ValidationError(preset.AutoSaveKey.Length == 0 ? autoSave : screenshotFolder, error);
        }
        var groups = presets.Where(p => !p.Empty).ToArray();
        var first = groups.FirstOrDefault() ?? presets[0];
        return original with
        {
            UiFontSize = fontSize.Value,
            Screenshot = original.Screenshot with
            {
                CopyColorKey = colorKey, DoubleClickToFinish = doubleClickToFinish.Checked,
                ShowPixelLoupe = showPixelLoupe.Checked, HideMoying = hideMoying.Checked
            },
            ScreenshotKey = shot.Text,
            AutoSaveKey = first.AutoSaveKey,
            PresetName = first.Name,
            HistoryKey = first.HistoryKey,
            FolderGrouping = first.Grouping,
            AdditionalPresets = groups.Skip(1).ToArray(),
            HistoryLayout = historyLayout.Value,
            HistoryTime = historyTime.Value,
            PinnedZoomEnabled = pinnedZoom.Checked,
            ZoomStepPercent = zoomStep.Value,
            ScreenshotFolder = first.Folder,
            RecordKey = record.Text,
            PauseKey = pause.Text,
            SearchKey = search.Text,
            FileSearchEnabled = searchEnabled.Checked,
            HotkeysEnabled = enable.Checked,
            AutoElevateScreenshotHotKey = autoAdminShot.Checked,
            AutoCopyVideo = autoCopyVideo.Checked,
            HideToolbarAfterCopy = hideToolbarAfterCopy.Checked,
            Folder = folder.Text.Trim(),
            Fps = fps.Value,
            WindowFrameRate = windowFrameRate.Value,
            Speaker = speaker.Checked,
            Mic = mic.Checked,
            Pointer = pointer.Checked,
            Clicks = clicks.Checked,
            AutoRun = startup.CanEdit ? auto.Checked : original.AutoRun,
            RunTip = tip.Checked,
            TrayClickScreenshot = trayShot.Checked,
            ScreenshotEnabled = captureEnabled.Checked
        };
    }
}
