namespace NTLauncher;

internal sealed partial class GeneralSettingsPage
{
    private readonly SettingsSection archiveHeader = new("截图与历史", LauncherStyle.Glyph.Picture);
    private readonly SettingsSection cacheHeader = new("缓存清理", LauncherStyle.Glyph.Storage);
    private readonly Panel archive = new(), cache = new();
    private readonly ShortcutEditor autoSave = new(), history = new();
    private readonly LauncherButton presetChoice = new("图片组预设") { DropDown = true, UseMnemonic = false, AccessibleRole = AccessibleRole.ButtonDropDown };
    private readonly LauncherButton addPreset = new("新增预设");
    private readonly Label presetNameLabel = Caption("预设名称");
    private readonly FolderField presetNameField = new();
    private TextBox presetName => presetNameField.Editor;
    private readonly List<ArchivePreset> presets = [new()];
    private int presetIndex;
    private bool switchingPreset;
    private readonly Label groupingLabel = Caption("文件分类"), layoutLabel = Caption("图片排版"), timeLabel = Caption("截图时间");
    private readonly SettingsChoice<ArchiveGrouping> folderGrouping = new("文件分类", Enum.GetValues<ArchiveGrouping>(),
        mode => mode == ArchiveGrouping.Direct ? "直接保存到截图目录" :
            (mode switch { ArchiveGrouping.Month => "按月", ArchiveGrouping.Year => "按年", _ => "按天" })
            + "  ·  " + ScreenshotArchive.Subfolder(mode, DateTime.Today));
    private readonly SettingsChoice<HistoryTimeDisplay> historyTime = new("截图时间", Enum.GetValues<HistoryTimeDisplay>(),
        mode => mode switch
        {
            HistoryTimeDisplay.Always => "全部常驻",
            HistoryTimeDisplay.OnHover => "仅悬停显示",
            _ => "仅往日常驻"
        });
    private readonly LauncherSwitch doubleClickToFinish = new("双击选区完成") { Name = "doubleClickToFinish" };
    private readonly LauncherSwitch showPixelLoupe = new("选区取色放大镜") { Name = "showPixelLoupe" };
    private readonly LauncherSwitch hideMoying = new("截图时隐藏墨影") { Name = "hideMoying" };
    private readonly LauncherSwitch pinnedZoom = new("贴图滚轮缩放") { Name = "pinnedZoom" };
    private readonly CaptureValueSlider zoomStep = new(ImageZoom.MinStep, ImageZoom.MaxStep)
    {
        Name = "zoomStep", AccessibleName = "每格缩放百分比", Value = ImageZoom.DefaultStep,
        SettingsStyle = true, BackColor = LauncherStyle.Paper
    };
    private readonly Label zoomLabel = Caption("缩放速度"), zoomValue = Caption("");
    private readonly LauncherButton resetZoomStep = new($"默认 {ImageZoom.DefaultStep}%") { AccessibleName = "恢复默认缩放速度" };
    private readonly SettingsChoice<HistoryLayout> historyLayout = new("历史图片排版", Enum.GetValues<HistoryLayout>(),
        layout => layout == HistoryLayout.Vertical ? "纵向" : "横向");
    private readonly FolderField screenshotField = new();
    private TextBox screenshotFolder => screenshotField.Editor;
    private readonly LauncherButton browseScreenshots = new("浏览…"), clearArchive = new("清空存储设置");
    private readonly Label archiveHint = Caption(""), screenshotLabel = Caption("截图目录"), sample = Caption("");
    private readonly LauncherButton clean = new("清理缓存");
    private readonly Label cacheTitle = Caption("文件搜索索引"), cacheSize = Caption(""),
        cacheHint = Caption("清理将关闭搜索窗口并释放索引。下次打开搜索或启动墨影时重新建库。"),
        previewTitle = Caption("历史图片缩略图"),
        previewHint = Caption("缩略图只保存在内存中，关闭历史图片组后自动释放。"),
        keepHint = Caption("保留截图、录屏、个人设置、搜索范围和离线模型。");
    internal Func<Task<long>>? ReadCacheSize, ClearCache;

    internal void ShowArchiveSettings()
    {
        Expand(archiveHeader);
        if (autoSave.Text.Length == 0) { autoSave.Focus(); }
        else if (screenshotFolder.TextLength == 0) { screenshotFolder.Focus(); }
        else { history.Focus(); }
    }

    private void ChooseFolder(TextBox target, string title)
    {
        using var dialog = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true };
        if (Directory.Exists(target.Text)) { dialog.SelectedPath = target.Text; }
        if (dialog.ShowDialog(FindForm()) == DialogResult.OK) { target.Text = dialog.SelectedPath; }
    }

    private void LoadPresets(LauncherSettings settings, int selected = 0)
    {
        presets.Clear();
        presets.AddRange(settings.ArchivePresets);
        SelectPreset(Math.Clamp(selected, 0, presets.Count - 1));
    }

    private void SelectPreset(int index)
    {
        // 回填时屏蔽逐项触发的事件，避免把上一组的名称或目录写入下一组。
        switchingPreset = true;
        try
        {
            presetIndex = index;
            var preset = presets[index];
            presetName.Text = preset.Name;
            autoSave.Text = preset.AutoSaveKey;
            history.Text = preset.HistoryKey;
            screenshotFolder.Text = preset.Folder;
            folderGrouping.Value = preset.Grouping;
            clearArchive.Text = clearArchive.AccessibleName = presets.Count == 1 ? "清空存储设置" : "移除预设";
            tips.SetToolTip(clearArchive, presets.Count == 1
                ? "清空预设名称、快捷键和截图目录，恢复默认分类、排版和时间显示。已保存的图片不会删除。"
                : "仅移除当前预设，保存设置后生效。保留文件夹和图片。");
        }
        finally { switchingPreset = false; }
        UpdateArchiveHint();
    }

    private void ShowPresets()
    {
        var menu = new ToolbarPopup(presetChoice, presetChoice.Width * 96 / presetChoice.DeviceDpi);
        for (int i = 0; i < presets.Count; i++)
        {
            int index = i;
            menu.AddChoice(presets[i].Caption(i, includeKey: true).Replace("&", "&&"), () =>
            {
                SelectPreset(index);
                ValidateShortcuts(autoSave);
            }, i == presetIndex);
        }
        menu.Open(preferBelow: true);
    }

    private void BuildStorage()
    {
        presetName.AccessibleName = "预设名称";
        presetName.PlaceholderText = "选填，留空时使用文件夹名";
        presetChoice.Click += (_, _) => ShowPresets();
        addPreset.Click += (_, _) =>
        {
            presets.Add(new());
            SelectPreset(presets.Count - 1);
            autoSave.Focus();
            ValidateShortcuts(autoSave);
        };
        screenshotFolder.AccessibleName = "截图目录";
        screenshotFolder.PlaceholderText = "选择截图保存位置";
        browseScreenshots.AccessibleName = "浏览截图目录";
        browseScreenshots.Click += (_, _) => ChooseFolder(screenshotFolder, "选择截图保存目录");
        clearArchive.Click += (_, _) =>
        {
            if (presets.Count > 1)
            {
                presets.RemoveAt(presetIndex);
                SelectPreset(Math.Min(presetIndex, presets.Count - 1));
            }
            else
            {
                presets[0] = new();
                SelectPreset(0);
                historyLayout.Value = HistoryLayout.Vertical;
                historyTime.Value = HistoryTimeDisplay.PastDays;
            }
            ValidateShortcuts(autoSave);
        };
        tips.SetToolTip(folderGrouping, "仅影响新截图，历史图片组仍可浏览之前的分类。");
        tips.SetToolTip(historyTime, "设置缩略图左下角的时间。默认今天悬停显示，往日常驻。");
        foreach (var control in new Control[] { presetName, autoSave, shot, history, screenshotFolder, folderGrouping, historyLayout, historyTime })
        {
            control.TextChanged += (_, _) => UpdateArchiveHint();
        }
        enable.CheckedChanged += (_, _) => UpdateArchiveHint();
        captureEnabled.CheckedChanged += (_, _) => UpdateArchiveHint();
        doubleClickToFinish.AccessibleDescription = "自动贴合时可直接双击完成。选区内未使用标注工具时，双击左键也可完成。使用「截图并保存」时会同时保存。";
        showPixelLoupe.AccessibleDescription = "显示鼠标附近的放大网格、坐标和色值。关闭后暂停选区复制色值快捷键，保留原键位。";
        hideMoying.AccessibleDescription = "关闭后可截取墨影主窗口、通用设置和历史图片组。录屏不受影响。";
        pinnedZoom.AccessibleDescription = "保存后对所有桌面贴图生效。双击左键恢复初始大小，关闭后保留普通拖动。";
        foreach (var toggle in new[] { doubleClickToFinish, showPixelLoupe, hideMoying, pinnedZoom })
        {
            tips.SetToolTip(toggle, toggle.AccessibleDescription);
            toggle.CheckedChanged += (_, _) => { if (feedback.Text == "设置已保存") { feedback.Text = ""; } };
        }
        showPixelLoupe.CheckedChanged += (_, _) =>
        {
            copyColor.Enabled = showPixelLoupe.Checked;
            ValidateShortcuts(copyColor);
        };
        copyColor.AccessibleDescription = "在「截图与历史」中开启选区取色放大镜后生效。" + copyColor.AccessibleDescription;
        history.AccessibleDescription = "可选。历史窗口内可切换全部预设，无需为每组设键。" + history.AccessibleDescription;
        zoomValue.ForeColor = LauncherStyle.Red;
        zoomValue.TextAlign = ContentAlignment.MiddleCenter;
        tips.SetToolTip(zoomStep, $"预览和贴图每格缩放 {ImageZoom.MinStep}%～{ImageZoom.MaxStep}%，可用左右方向键微调。");
        resetZoomStep.Click += (_, _) => zoomStep.Value = ImageZoom.DefaultStep;
        void RefreshZoomValue()
        {
            zoomValue.Text = zoomStep.Value + "%";
            zoomStep.AccessibleDescription = "滚轮每格缩放 " + zoomValue.Text;
        }
        zoomStep.ValueChanged += (_, _) =>
        {
            RefreshZoomValue();
            if (feedback.Text == "设置已保存") { feedback.Text = ""; }
        };
        RefreshZoomValue();
        archive.Controls.AddRange([presetChoice, addPreset, presetNameLabel, presetNameField, archiveHint, screenshotLabel, screenshotField, browseScreenshots, groupingLabel, folderGrouping,
            sample, layoutLabel, historyLayout, timeLabel, historyTime, zoomLabel, zoomStep, zoomValue, resetZoomStep,
            pinnedZoom, doubleClickToFinish, showPixelLoupe, hideMoying, clearArchive]);
        Control[] order = [presetChoice, addPreset, clearArchive, presetNameField, autoSave, screenshotField, browseScreenshots, folderGrouping,
            history, historyLayout, historyTime, showPixelLoupe, hideMoying, doubleClickToFinish, pinnedZoom, zoomStep, resetZoomStep];
        for (int i = 0; i < order.Length; i++) { order[i].TabIndex = i; }
        archive.Paint += (_, e) =>
        {
            using var pen = new Pen(LauncherStyle.Divider);
            foreach (int y in new[] { LogicalToDeviceUnits(249), LogicalToDeviceUnits(290) })
            {
                e.Graphics.DrawLine(pen, 0, y, archive.Width, y);
            }
        };
        cache.Controls.AddRange([cacheTitle, cacheSize, cacheHint, previewTitle, previewHint, keepHint, clean]);
        clean.Click += async (_, _) => await CleanAsync();
        cacheSize.TextAlign = ContentAlignment.MiddleRight;
        foreach (var hint in new[] { sample, cacheHint, previewHint, keepHint }) { hint.ForeColor = LauncherStyle.Muted; }
    }

    private void UpdateArchiveHint()
    {
        if (switchingPreset) { return; }
        var preset = new ArchivePreset(autoSave.Text, screenshotFolder.Text.Trim(), folderGrouping.Value, history.Text, presetName.Text.Trim());
        presets[presetIndex] = preset;
        presetChoice.Text = presetChoice.AccessibleDescription = preset.Caption(presetIndex);
        tips.SetToolTip(presetChoice, presetChoice.Text + Environment.NewLine + preset.Folder);
        bool key = autoSave.Text.Length > 0, path = !string.IsNullOrWhiteSpace(screenshotFolder.Text);
        bool incomplete = key != path || !key && !preset.Empty;
        archiveHint.ForeColor = incomplete ? LauncherStyle.Red : LauncherStyle.Muted;
        archiveHint.Text = incomplete ? key ? "还需选择截图目录，保存后才能生效。" : "还需设置「截图并保存」快捷键。"
            : !key ? "快捷键与目录需同时设置，可与普通截图使用同一个键。"
            : !enable.Checked ? "全局快捷键已关闭，请在「快捷键」中启用。"
            : !captureEnabled.Checked ? "请先在「启动与托盘」中启用截图。"
            : autoSave.Text == shot.Text ? "与普通截图同键，按键完成截图时会同时保存。"
            : "用此快捷键完成截图后，自动保存到下方目录。";
        clearArchive.Enabled = presets.Count > 1 || !preset.Empty || historyLayout.Value != HistoryLayout.Vertical ||
            historyTime.Value != HistoryTimeDisplay.PastDays || folderGrouping.Value != ArchiveGrouping.Day;
        sample.Text = "示例  " + ScreenshotArchive.RelativePath(folderGrouping.Value, DateTime.Now);
        tips.SetToolTip(sample, sample.Text);
        tips.SetToolTip(screenshotFolder, screenshotFolder.Text);
        if (feedback.Text == "设置已保存" || feedback.Text.StartsWith("请选择可访问的截图目录") ||
            feedback.Text.StartsWith("请同时设置「截图并保存」")) { feedback.Text = ""; }
    }

    private void ArrangeStorage(int w, UiFonts fonts)
    {
        int P(int n) => LogicalToDeviceUnits(n);
        foreach (var hint in new[] { archiveHint, sample, cacheHint, previewHint, keepHint }) { hint.Font = fonts.Compact; }
        presetName.Font = screenshotFolder.Font = presetChoice.Font = addPreset.Font = clearArchive.Font = resetZoomStep.Font = folderGrouping.Font =
            historyLayout.Font = historyTime.Font = fonts.Secondary;
        presetChoice.SetBounds(0, 0, w - P(218), P(33));
        addPreset.SetBounds(w - P(210), 0, P(86), P(33));
        clearArchive.SetBounds(w - P(116), 0, P(116), P(33));
        presetNameLabel.SetBounds(0, P(38), P(90), P(31));
        presetNameField.SetBounds(P(92), P(38), w - P(92), P(31));
        archiveHint.SetBounds(0, P(104), w, P(20));
        screenshotLabel.SetBounds(0, P(126), P(90), P(31));
        screenshotField.SetBounds(P(92), P(126), w - P(179), P(31));
        browseScreenshots.SetBounds(w - P(79), P(126), P(79), P(31));
        groupingLabel.SetBounds(0, P(162), P(90), P(31));
        folderGrouping.SetBounds(P(92), P(162), w - P(92), P(31));
        sample.SetBounds(0, P(193), w, P(21));
        int switchWidth = (w - P(28)) / 2;
        layoutLabel.SetBounds(0, P(254), P(90), P(31));
        bool narrow = w < P(402);
        int timeWidth = Math.Clamp(w - P(300), P(130), P(148));
        int timeLeft = w - timeWidth - P(narrow ? 53 : 92);
        historyLayout.SetBounds(P(92), P(254), Math.Min(P(105), timeLeft - P(103)), P(31));
        timeLabel.Text = narrow ? "时间" : "截图时间";
        timeLabel.SetBounds(timeLeft, P(254), w - timeWidth - timeLeft, P(31));
        historyTime.SetBounds(w - timeWidth, P(254), timeWidth, P(31));
        showPixelLoupe.SetBounds(0, P(294), switchWidth, P(30));
        hideMoying.SetBounds(w - switchWidth, P(294), switchWidth, P(30));
        doubleClickToFinish.SetBounds(0, P(324), switchWidth, P(30));
        pinnedZoom.SetBounds(w - switchWidth, P(324), switchWidth, P(30));
        zoomLabel.SetBounds(0, P(356), P(90), P(32));
        zoomStep.SetBounds(P(92), P(356), w - P(248), P(32));
        zoomValue.SetBounds(w - P(153), P(356), P(55), P(32));
        resetZoomStep.SetBounds(w - P(93), P(356), P(93), P(32));
        cacheTitle.Font = previewTitle.Font = fonts.Heading;
        cacheSize.Font = fonts.Body;
        cacheTitle.SetBounds(0, 0, w / 2, P(38));
        cacheSize.SetBounds(w / 2, 0, w / 2, P(38));
        cacheHint.SetBounds(0, P(40), w, P(52));
        previewTitle.SetBounds(0, P(108), w, P(38));
        previewHint.SetBounds(0, P(146), w, P(46));
        keepHint.SetBounds(0, P(218), w, P(44));
        clean.SetBounds(0, P(270), P(124), P(38));
    }

    internal void SyncHistoryLayout(HistoryLayout layout)
    {
        // 弹窗改方向后，只同步还没有编辑过的选项，不覆盖设置页中其它未保存的草稿。
        if (historyLayout.Value == original.HistoryLayout)
        {
            historyLayout.Value = layout;
            original = original with { HistoryLayout = layout };
        }
    }

    private static string SizeCaption(long bytes) => bytes >= 1024 * 1024 ?
        $"{bytes / 1048576d:N1} MB" : bytes >= 1024 ? $"{bytes / 1024d:N1} KB" : $"{bytes:N0} B";

    private int cacheRequest;
    private async Task ShowCacheSizeAsync()
    {
        if (ReadCacheSize == null || !clean.Enabled) { return; }
        int version = ++cacheRequest;
        cacheSize.Text = "正在计算…";
        string size;
        try { size = SizeCaption(await ReadCacheSize()); }
        catch (Exception) { size = "无法读取大小"; }
        if (version == cacheRequest && !IsDisposed) { cacheSize.Text = size; }
    }

    private async Task CleanAsync()
    {
        if (ClearCache == null || !clean.Enabled) { return; }
        if (MessageBox.Show(FindForm(), "立即清理此副本的搜索索引和缩略图缓存？\n搜索和历史图片组会关闭，截图与录屏会保留。",
            "清理缓存", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) { return; }
        cacheRequest++;
        clean.Enabled = false;
        clean.Text = "清理中…";
        try
        {
            long bytes = await ClearCache();
            if (IsDisposed) { return; }
            cacheSize.Text = "0 B";
            feedback.ForeColor = CaptureStyle.Teal;
            feedback.Text = "缓存已清理，释放 " + SizeCaption(bytes);
        }
        catch (Exception ex)
        {
            if (IsDisposed) { return; }
            feedback.ForeColor = LauncherStyle.Red;
            feedback.Text = "清理未完成，" + ex.GetBaseException().Message;
            cacheSize.Text = "清理未完成";
        }
        finally
        {
            if (!IsDisposed) { clean.Text = "清理缓存"; clean.Enabled = true; }
        }
    }
}
