using System.Runtime.InteropServices;

namespace NTLauncher;

internal sealed partial class CaptureTextForm : Form
{
    private readonly Bitmap selection;
    private readonly CapturePreview preview;
    private readonly TextPane imagePane, originalPane, resultPane;
    private readonly Panel header = new() { BackColor = Color.White };
    private readonly TextAction extract = new("提取文字") { TabIcon = CaptureIcon.TextScan };
    private readonly TextAction translate = new("截图翻译") { TabIcon = CaptureIcon.Translate };
    private readonly TextAction recognize = new("重新识别", "\uE72C");
    private readonly TextAction primary = new("") { Primary = true };
    private readonly TextAction zoom = new("") { AccessibleName = "预览缩放" };
    private readonly TextAction from = new("") { AccessibleName = "原文语言" };
    private readonly TextAction to = new("") { AccessibleName = "译文语言" };
    private readonly TextAction copy = new("复制", "\uE8C8") { AccessibleName = "复制原文" };
    private readonly TextAction export = new("导出", "\uE896") { AccessibleName = "导出原文 TXT" };
    private readonly TextAction exportResult = new("导出", "\uE896") { AccessibleName = "导出译文 TXT" };
    private readonly TextEditor original = new("识别文字", false), result = new("译文", true);
    private readonly Label hint = new() { TextAlign = ContentAlignment.MiddleCenter, ForeColor = CaptureStyle.Muted, BackColor = Color.White };
    private readonly Label status = new() { AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    private readonly Label ocrLabel = new() { Text = "Windows OCR  ·  本地识别", ForeColor = CaptureStyle.Teal, TextAlign = ContentAlignment.MiddleRight };
    private readonly TextAction engine = new("") { AccessibleName = "切换翻译引擎", Selected = true };
    private readonly TextAction settings = new("设置", "\uE713") { AccessibleName = "翻译引擎设置" };
    private static TranslationEngine lastEngine = TranslationEngine.Local;
    private TranslationEngine selected = TranslationEngine.Local;
    private TranslationProfile? profile;
    private bool Offline => selected == TranslationEngine.Local;
    private bool NeedsSetup => !Offline && profile == null;
    private CancellationTokenSource? work;
    private bool translationView, reading, filling, manualDirection;
    private string source = "en", target = "zh-Hans";
    private LocalTranslation? route;
    private long missing;

    public CaptureTextForm(Bitmap image, bool translateOnOpen, UiFontSize uiFontSize = UiFontSize.Standard)
    {
        selection = (Bitmap)image.Clone();
        translationView = translateOnOpen;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(244, 247, 251);
        var fonts = UiFonts.For(uiFontSize);
        Font = fonts.Secondary;
        hint.Font = fonts.Body;
        original.Font = result.Font = fonts.Reading;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        StartPosition = FormStartPosition.CenterScreen;
        var area = Screen.FromPoint(MousePosition).WorkingArea;
        // 大字号下给双栏标题、语言选择和复制/导出按钮留出空间。
        int minWidth = 690 + Math.Max(0, (int)uiFontSize - (int)UiFontSize.Standard) * 16;
        MinimumSize = new Size(Math.Min(area.Width, LogicalToDeviceUnits(minWidth)), Math.Min(area.Height, LogicalToDeviceUnits(445)));
        // 两个入口只决定首个页签，切换视图时保留用户调整后的窗口大小。
        Size = MinimumSize;

        preview = new CapturePreview(selection) { AccessibleName = "选区预览" };
        imagePane = new TextPane(fonts, "选区预览", preview, zoom);
        imagePane.Detail.Text = $"{selection.Width} × {selection.Height}";
        originalPane = new TextPane(fonts, "识别结果", original, from, copy, export);
        resultPane = new TextPane(fonts, "译文", result, to, exportResult, hint);
        header.Controls.AddRange([extract, translate, recognize, primary]);
        Controls.AddRange([header, imagePane, originalPane, resultPane, status, ocrLabel, engine, settings]);

        preview.ZoomChanged += (_, _) => UpdateZoom();
        UpdateZoom();
        zoom.Click += (_, _) => ShowZoom();
        extract.Click += (_, _) => SwitchView(false);
        translate.Click += (_, _) => SwitchView(true);
        from.Click += (_, _) => ChooseLanguage(from);
        to.Click += (_, _) => ChooseLanguage(to);
        engine.Click += (_, _) => ChooseEngine();
        settings.Click += (_, _) => ConfigureEngine();
        recognize.Click += async (_, _) => await RecognizeAsync();
        copy.Click += (_, _) => CopyText(original);
        export.Click += (_, _) => ExportText(original);
        exportResult.Click += (_, _) => ExportText(result);
        primary.Click += async (_, _) =>
        {
            if (!translationView) { CopyText(original); }
            else if (work != null)
            {
                CancelWork();
                Feedback(Offline ? "已取消翻译" : "已停止等待，服务端可能已经处理。");
                RefreshActions();
            }
            else if (NeedsSetup) { ConfigureEngine(); }
            else if (result.TextLength > 0) { CopyText(result); }
            else { await TranslateAsync(missing > 0); }
        };
        original.TextChanged += (_, _) =>
        {
            if (filling) { return; }
            // 校对期间即使先前的 OCR 或翻译已经算完，也不能覆盖用户刚编辑的内容。
            CancelWork();
            InvalidateResult();
            Feedback(translationView ? "原文已修改，可重新翻译。" : "原文已修改");
            RefreshActions();
        };
        Resize += (_, _) => Arrange();
        DpiChanged += (_, _) => BeginInvoke(new Action(Arrange));
        LoadEngine(lastEngine);
        ShowView();
        Shown += async (_, _) => await RecognizeAsync();
    }

    protected override void SetVisibleCore(bool value)
    {
        base.SetVisibleCore(value);
        // 隐藏启动时，Windows 可能隐藏首次打开的取字或翻译窗口，但 WinForms 仍会触发 Shown。
        // 只补显同一个窗口，避免重新建窗或再次启动识别。
        if (value && Visible && IsHandleCreated && !IsWindowVisible(Handle))
        {
            const int SW_SHOW = 5;
            ShowWindow(Handle, SW_SHOW);
        }
    }

    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr handle, int command);

    private void Arrange()
    {
        if (WindowState == FormWindowState.Minimized) { return; }
        int Px(int value) => LogicalToDeviceUnits(value);
        int width = ClientSize.Width, height = ClientSize.Height, pad = Px(18);
        header.SetBounds(0, 0, width, Px(64));
        extract.SetBounds(pad, Px(11), Px(119), Px(42));
        translate.SetBounds(extract.Right + Px(4), extract.Top, extract.Width, extract.Height);
        primary.SetBounds(width - pad - Px(124), Px(12), Px(124), Px(40));
        recognize.SetBounds(primary.Left - Px(126), primary.Top, Px(115), primary.Height);
        int top = header.Bottom + pad, bottom = height - Px(56);
        int half = (width - pad * 3) / 2;
        var left = new Rectangle(pad, top, half, bottom - top);
        var right = new Rectangle(left.Right + pad, top, width - left.Right - 2 * pad, bottom - top);
        imagePane.Bounds = left;
        originalPane.Bounds = translationView ? left : right;
        resultPane.Bounds = right;
        imagePane.Arrange("选区预览", null, zoom);
        originalPane.Arrange(translationView ? "原文" : "识别结果", translationView ? from : null, export, translationView ? copy : null);
        resultPane.Arrange("译文", to, exportResult);
        hint.Bounds = result.Bounds;
        int ocrWidth = Math.Max(Px(205), ocrLabel.PreferredWidth);
        ocrLabel.SetBounds(width - pad - ocrWidth, bottom, ocrWidth, height - bottom);
        settings.SetBounds(width - pad - Px(82), bottom + Px(9), Px(82), Px(38));
        int engineWidth = Math.Max(Px(182), TextRenderer.MeasureText(engine.Text, engine.Font).Width + Px(12));
        engine.SetBounds((Offline ? width - pad : settings.Left - Px(6)) - engineWidth, settings.Top, engineWidth, settings.Height);
        status.SetBounds(pad + Px(2), bottom, (translationView ? engine.Left : ocrLabel.Left) - 2 * pad, height - bottom);
    }

    private void UpdateZoom()
    {
        zoom.Text = preview.Zoom switch
        {
            DocumentZoom.FitWidth => "适合宽度  ▾",
            DocumentZoom.Actual => "实际像素  ▾",
            _ => "显示整图  ▾"
        };
    }

    private void ShowZoom()
    {
        var menu = new ToolbarPopup(zoom);
        foreach (var (mode, name) in new[] { (DocumentZoom.FitAll, "显示整图"), (DocumentZoom.FitWidth, "适合宽度"), (DocumentZoom.Actual, "实际像素 100%") })
        {
            menu.AddChoice(name, () => preview.SetZoom(mode), preview.Zoom == mode);
        }
        menu.Open(preferBelow: true);
    }

    private void ShowView()
    {
        Text = AppIdentity.Caption(translationView ? "截图翻译" : "提取文字");
        ocrLabel.Visible = !translationView;
        engine.Visible = translationView;
        engine.Text = "引擎   " + TranslationProfile.Name(selected) + "  ▾";
        settings.Visible = translationView && !Offline;
        extract.Selected = imagePane.Visible = !translationView;
        translate.Selected = resultPane.Visible = from.Visible = copy.Visible = translationView;
        extract.Invalidate();
        translate.Invalidate();
        Arrange();
        RefreshActions();
    }

    private void SwitchView(bool translation)
    {
        if (translation == translationView) { return; }
        if (!reading) { CancelWork(); }
        translationView = translation;
        ShowView();
        if (!reading)
        {
            Feedback("");
            TranslateIfReady();
        }
    }

    private void LoadEngine(TranslationEngine value)
    {
        selected = value;
        profile = null;
        if (Offline) { return; }
        try { profile = TranslationProfile.Load(selected); }
        catch (Exception) { Feedback("无法读取此引擎的配置，请重新设置。", true); }
    }

    private void ChooseEngine()
    {
        var menu = new ToolbarPopup(engine, 182);
        foreach (var value in Enum.GetValues<TranslationEngine>())
        {
            if (value is TranslationEngine.Youdao or TranslationEngine.Chat) { menu.AddDivider(); }
            menu.AddChoice(TranslationProfile.Name(value), () =>
            {
                if (value == selected) { return; }
                CancelWork();
                result.Clear();
                Feedback("");
                LoadEngine(value);
                lastEngine = value;
                ShowView();
                TranslateIfReady();
            }, selected == value);
        }
        menu.Open();
    }

    private void ConfigureEngine()
    {
        using var dialog = new TranslationSettingsForm(selected, profile, Font);
        if (dialog.ShowDialog(this) != DialogResult.OK) { return; }
        profile = dialog.Saved;
        result.Clear();
        Feedback("已保存设置，尚未发送原文。");
        RefreshActions();
    }

    private void ChooseLanguage(TextAction button)
    {
        bool isSource = button == from;
        var menu = new ToolbarPopup(button, 125);
        foreach (var (code, name) in LocalTranslation.Languages)
        {
            menu.AddChoice(name, () =>
            {
                if (code == (isSource ? source : target)) { return; }
                CancelWork();
                manualDirection = true;
                if (code == (isSource ? target : source))
                {
                    (source, target) = (target, source);
                }
                else if (isSource) { source = code; }
                else { target = code; }
                InvalidateResult();
                RefreshActions();
                Feedback("");
                TranslateIfReady();
            }, code == (isSource ? source : target));
        }
        menu.Open(preferBelow: true);
    }

    private void InvalidateResult()
    {
        result.Clear();
        if (!manualDirection)
        {
            source = LocalTranslation.SuggestSource(original.Text);
            target = source == "zh-Hans" ? "en" : "zh-Hans";
        }
        route = null;
    }

    private void RefreshActions()
    {
        bool hasText = !string.IsNullOrWhiteSpace(original.Text), hasResult = result.TextLength > 0;
        bool translating = !reading && work != null;
        recognize.Enabled = !reading;
        from.Enabled = to.Enabled = !reading;
        engine.Enabled = !reading;
        settings.Enabled = work == null;
        copy.Enabled = export.Enabled = hasText && !reading;
        exportResult.Enabled = hasResult && !reading;
        originalPane.Detail.Text = $"{original.TextLength:N0} 字符";
        if (translationView)
        {
            from.Text = LocalTranslation.Languages[source] + "  ▾";
            to.Text = LocalTranslation.Languages[target] + "  ▾";
            if (Offline) { route ??= new LocalTranslation(source, target); }
            missing = Offline ? route!.MissingBytes : 0;
            result.Visible = hasResult;
            hint.Visible = !hasResult;
            hint.Text = TranslationHint(hasText, translating);
        }
        primary.Enabled = (hasText || (translationView && NeedsSetup)) && !reading;
        primary.Text = !translationView ? "复制文字" : translating ? "取消翻译" : hasResult ? "复制译文" :
            NeedsSetup ? "配置引擎" : !Offline ? "发送并翻译" : missing > 0 ? "下载并翻译" : "开始翻译";
        primary.Symbol = !translationView || hasResult ? "\uE8C8" : translating ? "\uE711" :
            NeedsSetup ? "\uE713" : missing > 0 ? "\uE896" : "\uE72A";
        primary.Invalidate();
    }

    private string TranslationHint(bool hasText, bool translating)
    {
        if (reading) { return "正在识别选区…"; }
        if (NeedsSetup) { return $"请先配置{TranslationProfile.Name(selected)}\r\n\r\n仅点击「发送并翻译」后发送原文"; }
        if (!hasText) { return "请在左侧输入原文"; }
        if (translating) { return "正在准备译文…"; }
        if (!Offline)
        {
            string destination = selected is TranslationEngine.Chat or TranslationEngine.LibreTranslate
                ? profile!.CustomEndpoint().Authority : TranslationProfile.Name(selected);
            return $"原文将发送至 {destination}\r\n\r\n不上传截图，可能消耗服务额度";
        }
        return missing > 0 ? $"需下载 {missing / 1048576d:0.#} MB 离线语言包\r\n\r\n截图和原文均留在本机" :
            "校对原文后点击「开始翻译」";
    }

    private void Feedback(string message, bool error = false)
    {
        status.ForeColor = error ? CaptureStyle.Red : CaptureStyle.Muted;
        status.Text = message;
    }

    private void CancelWork()
    {
        var job = work;
        work = null;
        reading = false;
        job?.Cancel();
    }

    private bool Current(CancellationTokenSource job) =>
        !IsDisposed && !Disposing && ReferenceEquals(work, job) && !job.IsCancellationRequested;

    private async Task RecognizeAsync()
    {
        CancelWork();
        using var job = new CancellationTokenSource();
        work = job;
        reading = true;
        RefreshActions();
        Feedback("正在用 Windows 识别选区…");
        try
        {
            // 识别和预览不能并发读同一个 GDI+ 句柄。只读克隆也能在关窗后独立完成取消。
            using var snapshot = (Bitmap)selection.Clone();
            string text = await LocalOcr.RecognizeAsync(snapshot, job.Token);
            if (!Current(job)) { return; }
            filling = true;
            try { original.Text = text; }
            finally { filling = false; }
            InvalidateResult();
            Feedback("已提取文字，可直接校对。");
        }
        catch (Exception ex)
        {
            if (Current(job)) { Feedback(ex.GetBaseException().Message, true); }
            return;
        }
        finally
        {
            if (Current(job))
            {
                work = null;
                reading = false;
                RefreshActions();
            }
        }
        TranslateIfReady();
    }

    private void TranslateIfReady()
    {
        // 自动翻译只使用本地已有语言包，首次联网下载必须由用户主动点击。
        if (translationView && Offline && primary.Enabled && result.TextLength == 0 && missing == 0)
        {
            _ = TranslateAsync(false);
        }
    }

    private async Task TranslateAsync(bool allowDownload)
    {
        if (work != null || NeedsSetup) { return; }
        var currentRoute = route;
        var currentProfile = profile;
        var currentEngine = selected;
        string text = original.Text;
        using var job = new CancellationTokenSource();
        work = job;
        RefreshActions();
        Feedback(!Offline ? $"正在使用{TranslationProfile.Name(selected)}…" : allowDownload ? "正在准备离线语言包…" : "正在本机翻译…");
        var progress = new Progress<int>(percent =>
        {
            if (Current(job))
            {
                Feedback(percent < 0 ? "正在本机翻译…" : $"正在下载离线语言包  {percent}%");
            }
        });
        try
        {
            string translated = Offline
                ? await Task.Run(() => currentRoute!.TranslateAsync(text, allowDownload, progress, job.Token), job.Token)
                : await OnlineTranslation.TranslateAsync(currentProfile!, source, target, text, job.Token);
            // 语言、视图、原文任一变化都会撤销本次任务，迟到的结果不能再用于复制和导出。
            if (!Current(job) || currentEngine != selected || profile != currentProfile || route != currentRoute || text != original.Text) { return; }
            result.Text = translated.ReplaceLineEndings();
            Feedback($"翻译完成，译文共 {result.TextLength:N0} 个字符。");
        }
        catch (Exception ex)
        {
            if (Current(job)) { Feedback(ex.Message, true); }
        }
        finally
        {
            if (Current(job))
            {
                work = null;
                RefreshActions();
            }
        }
    }

    private void CopyText(TextEditor editor)
    {
        if (string.IsNullOrWhiteSpace(editor.Text)) { return; }
        try
        {
            Clipboard.SetDataObject(editor.Text.ReplaceLineEndings(), true, 6, 80);
            Feedback(editor == original ? "已复制原文" : "已复制译文");
        }
        catch (Exception ex) { Feedback("复制失败：" + ex.GetBaseException().Message, true); }
    }

    private void ExportText(TextEditor editor)
    {
        string text = editor.Text.ReplaceLineEndings();
        if (string.IsNullOrWhiteSpace(text)) { return; }
        using var dialog = new SaveFileDialog { Filter = "文本文件 (*.txt)|*.txt", FileName = editor == original ? "截图文字.txt" : "截图译文.txt", AddExtension = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) { return; }
        try
        {
            File.WriteAllText(dialog.FileName, text);
            Feedback("已导出文本");
        }
        catch (Exception ex) { Feedback(ex.Message, true); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancelWork();
            selection.Dispose();
        }
        base.Dispose(disposing);
    }
}
