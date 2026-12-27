using System.Runtime.InteropServices;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace NTLauncher;

// 界面基准字号，按 96 DPI 逻辑像素保存，与原图中的标注和水印字号独立。
internal enum UiFontSize
{
    Small = 13, Standard = 14, Large = 16, ExtraLarge = 18
}

internal enum WindowFrameRateMode
{
    Auto = 0, Fixed = 1, Variable = 2
}

internal enum HistoryLayout
{
    Vertical = 0, Horizontal = 1
}

internal enum HistoryTimeDisplay
{
    PastDays = 0, Always = 1, OnHover = 2
}

internal enum ArchiveGrouping
{
    Day = 0, CompactDay = 1, ChineseDay = 2, Month = 3, Year = 4, Direct = 5
}

internal enum MosaicMode
{
    Brush = 0, Rectangle = 1
}

internal enum NumberStyle
{
    Decimal = 0, Alphabetic = 1
}

internal enum WatermarkDensity
{
    Sparse = 1, Loose = 2, Normal = 3, Compact = 4, Dense = 5
}

// 字号为原图像素，0 表示沿用按选区宽度自动计算的字号。角度以水平向右为 0°，顺时针为正。
// 透明度取 0–100%，数值越大越淡。默认 68% 对应原有文字的 Alpha 82。
internal sealed record WatermarkStyle(int FontSize = 0, WatermarkDensity Density = WatermarkDensity.Normal,
    int Angle = -23, int Transparency = 68)
{
    public const int MinFontSize = 12, MaxFontSize = 96;
    public const int MinAngle = -90, MaxAngle = 90;
}

internal sealed record ScreenshotSettings
{
    public const int MaxMosaicBrushSize = 128;
    public Shortcut CopyColorKey { get; init; } = new(KeyModifiers.None, Keys.C);
    public bool ShowPixelLoupe { get; init; } = true;
    public bool HideMoying { get; init; } = true;
    public bool DoubleClickToFinish { get; init; } = true;
    public int ShapeWidth { get; init; } = 5;
    public int StrokeWidth { get; init; } = 2;
    public MosaicMode MosaicMode { get; init; } = MosaicMode.Brush;
    // 记录原图像素直径，独立于画笔粗细和长图预览缩放比例。
    public int MosaicBrushSize { get; init; } = 24;
    public NumberStyle NumberStyle { get; init; } = NumberStyle.Decimal;
    public int TextSize { get; init; } = 18;
    public WatermarkStyle Watermark { get; init; } = new();
    public Color InkColor { get; init; } = Color.FromArgb(249, 59, 58);
    public int CornerRadius { get; init; }
    public bool Shadow { get; init; }
}

// 同名组和预设顺序都可能变化。目录决定浏览内容，同一目录下再用唯一的截图保存键区分预设。
internal sealed record HistorySelection(string Folder, string AutoSaveKey, string EntryKey)
{
    internal ArchivePreset? Find(ArchivePreset[] presets)
    {
        var matches = presets.Where(p => string.Equals(p.Folder, Folder, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 ? matches[0] : matches.FirstOrDefault(p => p.AutoSaveKey == AutoSaveKey);
    }
}

internal sealed record LauncherSettings
{
    public ScreenshotSettings Screenshot { get; init; } = new();
    public UiFontSize UiFontSize { get; init; } = UiFontSize.Standard;
    public bool HotkeysEnabled { get; init; } = true;
    // 只记录是否在启动时申请授权。当前进程是否已获授权由快捷键注册结果决定。
    public bool AutoElevateScreenshotHotKey { get; init; }
    public bool ScreenshotEnabled { get; init; } = true;
    public string ScreenshotKey { get; init; } = "Ctrl+Alt+A";
    // 保存位置只属于专用快捷键，不随画笔参数写回，也不复用录屏目录。
    public string AutoSaveKey { get; init; } = "";
    public string ScreenshotFolder { get; init; } = "";
    public ArchiveGrouping FolderGrouping { get; init; } = ArchiveGrouping.Day;
    public string HistoryKey { get; init; } = "";
    public string PresetName { get; init; } = "";
    // 第一组沿用旧版字段，升级时无需改写配置。其余组作为一个值参与原有的原子保存。
    public ArchivePreset[] AdditionalPresets { get; init; } = [];
    public ArchivePreset[] ArchivePresets => [new(AutoSaveKey, ScreenshotFolder, FolderGrouping, HistoryKey, PresetName), .. AdditionalPresets];
    public HistorySelection? LastHistoryPreset { get; init; }
    public HistoryLayout HistoryLayout { get; init; } = HistoryLayout.Vertical;
    public HistoryTimeDisplay HistoryTime { get; init; } = HistoryTimeDisplay.PastDays;
    // 贴图原本只支持移动，旧配置和新安装均不主动接管滚轮。
    public bool PinnedZoomEnabled { get; init; }
    // 大图预览和桌面贴图共用的单格滚轮放大百分比，反向滚动按同一倍率的倒数缩小。
    public int ZoomStepPercent { get; init; } = ImageZoom.DefaultStep;
    public string RecordKey { get; init; } = "Ctrl+Alt+S";
    public string PauseKey { get; init; } = "Ctrl+Alt+P";
    // 仅新安装模板预填搜索键。旧配置缺少此字段时不抢占用户的现有组合键。
    public string SearchKey { get; init; } = "";
    // 旧配置保留原行为。没有搜索历史时，仍然只在用户首次唤起后建库。
    public bool FileSearchEnabled { get; init; } = true;
    public bool AutoRun
    {
        get; init;
    }
    public bool RunTip { get; init; } = true;
    public bool TrayClickScreenshot
    {
        get; init;
    }
    public string Folder { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), AppIdentity.Name + "录屏");
    public int Fps { get; init; } = 30;
    public WindowFrameRateMode WindowFrameRate { get; init; } = WindowFrameRateMode.Auto;
    public bool Speaker { get; init; } = true;
    public bool AutoCopyVideo { get; init; }
    public bool HideToolbarAfterCopy { get; init; }
    public bool Mic
    {
        get; init;
    }
    public bool Pointer { get; init; } = true;
    public bool Clicks
    {
        get; init;
    }

    internal Dictionary<(string Section, string Key), string> Values() => new()
    {
        [("General", "UiFontSize")] = ((int)UiFontSize).ToString(CultureInfo.InvariantCulture),
        [("General", "EnableHotKey")] = Flag(HotkeysEnabled),
        [("General", "AutoElevateScreenshotHotKey")] = Flag(AutoElevateScreenshotHotKey),
        [("General", "EnableScreenShot")] = Flag(ScreenshotEnabled),
        [("General", "HotKey")] = ScreenshotKey,
        [("Screenshot", "AutoSaveHotKey")] = AutoSaveKey,
        [("Screenshot", "Folder")] = ScreenshotFolder,
        [("Screenshot", "FolderGrouping")] = FolderGrouping.ToString(),
        [("Screenshot", "HistoryHotKey")] = HistoryKey,
        [("Screenshot", "PresetName")] = PresetName,
        [("Screenshot", "AdditionalPresets")] = JsonSerializer.Serialize(AdditionalPresets),
        [("Screenshot", "LastHistoryPreset")] = LastHistoryPreset == null ? "" : JsonSerializer.Serialize(LastHistoryPreset),
        [("Screenshot", "HistoryLayout")] = HistoryLayout.ToString(),
        [("Screenshot", "HistoryTime")] = HistoryTime.ToString(),
        [("Screenshot", "PinnedZoomEnabled")] = Flag(PinnedZoomEnabled),
        [("Screenshot", "ZoomStepPercent")] = ZoomStepPercent.ToString(CultureInfo.InvariantCulture),
        [("Recording", "HotKey")] = RecordKey,
        [("Recording", "PauseHotKey")] = PauseKey,
        [("FileSearch", "HotKey")] = SearchKey,
        [("FileSearch", "Enabled")] = Flag(FileSearchEnabled),
        [("General", "AutoRun")] = Flag(AutoRun),
        [("General", "RunTip")] = Flag(RunTip),
        [("General", "TrayClickScreenshot")] = Flag(TrayClickScreenshot),
        [("Recording", "Folder")] = Folder,
        [("Recording", "FrameRate")] = Fps.ToString(),
        [("Recording", "WindowFrameRateMode")] = ((int)WindowFrameRate).ToString(CultureInfo.InvariantCulture),
        [("Recording", "AutoCopyVideo")] = Flag(AutoCopyVideo),
        [("Recording", "HideToolbarAfterCopy")] = Flag(HideToolbarAfterCopy),
        [("Recording", "SystemSound")] = Flag(Speaker),
        [("Recording", "Microphone")] = Flag(Mic),
        [("Recording", "Cursor")] = Flag(Pointer),
        [("Recording", "ClickHighlight")] = Flag(Clicks),
        [("Screenshot", "CopyColorKey")] = Screenshot.CopyColorKey.ToString(),
        [("Screenshot", "ShowPixelLoupe")] = Flag(Screenshot.ShowPixelLoupe),
        [("Screenshot", "HideMoying")] = Flag(Screenshot.HideMoying),
        [("Screenshot", "DoubleClickToFinish")] = Flag(Screenshot.DoubleClickToFinish),
        [("Screenshot", "ShapeWidth")] = Screenshot.ShapeWidth.ToString(CultureInfo.InvariantCulture),
        [("Screenshot", "StrokeWidth")] = Screenshot.StrokeWidth.ToString(CultureInfo.InvariantCulture),
        [("Screenshot", "MosaicMode")] = ((int)Screenshot.MosaicMode).ToString(CultureInfo.InvariantCulture),
        [("Screenshot", "MosaicBrushSize")] = Screenshot.MosaicBrushSize.ToString(CultureInfo.InvariantCulture),
        [("Screenshot", "NumberStyle")] = ((int)Screenshot.NumberStyle).ToString(CultureInfo.InvariantCulture),
        [("Screenshot", "TextSize")] = Screenshot.TextSize.ToString(CultureInfo.InvariantCulture),
        [("Screenshot", "WatermarkFontSize")] = Screenshot.Watermark.FontSize.ToString(CultureInfo.InvariantCulture),
        [("Screenshot", "WatermarkDensity")] = ((int)Screenshot.Watermark.Density).ToString(CultureInfo.InvariantCulture),
        [("Screenshot", "WatermarkAngle")] = Screenshot.Watermark.Angle.ToString(CultureInfo.InvariantCulture),
        [("Screenshot", "WatermarkTransparency")] = Screenshot.Watermark.Transparency.ToString(CultureInfo.InvariantCulture),
        [("Screenshot", "InkColor")] = $"#{Screenshot.InkColor.R:X2}{Screenshot.InkColor.G:X2}{Screenshot.InkColor.B:X2}",
        [("Screenshot", "CornerRadius")] = Screenshot.CornerRadius.ToString(CultureInfo.InvariantCulture),
        [("Screenshot", "Shadow")] = Flag(Screenshot.Shadow)
    };
    private static string Flag(bool value) => value ? "true" : "false";
}

internal sealed class SettingsFile
{
    private readonly string path;
    public SettingsFile(string file)
    {
        path = Path.GetFullPath(file);
    }
    public LauncherSettings Read() => ReadDocument().Settings();

    public (LauncherSettings Next, Action Commit) Prepare(LauncherSettings before, LauncherSettings edited)
    {
        var doc = ReadDocument();
        var previous = before.Values();
        var current = doc.Settings();
        // 快捷键、目录和分类一起决定截图的去向，避免并发修改后写入未经确认的路径。
        var previousPresets = before.ArchivePresets;
        var editedPresets = edited.ArchivePresets;
        var currentPresets = current.ArchivePresets;
        if (!editedPresets.SequenceEqual(previousPresets) && !currentPresets.SequenceEqual(previousPresets) &&
            !currentPresets.SequenceEqual(editedPresets))
        {
            throw new IOException("截图与历史设置刚被修改，请重新打开通用设置。");
        }
        var disk = current.Values();
        bool dirty = false;
        foreach (var entry in edited.Values())
        {
            if (entry.Value == previous[entry.Key])
            {
                continue;
            }
            if (disk[entry.Key] != previous[entry.Key] && disk[entry.Key] != entry.Value)
            {
                throw new IOException("此设置刚被修改，请重新打开通用设置。");
            }
            if (entry.Value.Contains('\r') || entry.Value.Contains('\n'))
            {
                throw new ArgumentException("设置值不能换行。");
            }
            doc.Set(entry.Key.Section, entry.Key.Key, entry.Value);
            dirty = true;
        }
        // 设置页可能早于历史窗口打开。只在预设确实被移除时清理磁盘上的记忆，避免旧草稿覆盖新选择。
        if (!editedPresets.SequenceEqual(previousPresets) && current.LastHistoryPreset is { } last && last.Find(editedPresets) == null)
        {
            doc.Set("Screenshot", "LastHistoryPreset", "");
            dirty = true;
        }
        return (doc.Settings(), () =>
        {
            if (!dirty)
            {
                return;
            }
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                doc.Save(temp);
                // 只替换本次编辑的字段。配置发生并发变化时保住磁盘版本，并保留可恢复的上一份配置。
                byte[] actual = File.Exists(path) ? File.ReadAllBytes(path) : Array.Empty<byte>();
                if (!actual.SequenceEqual(doc.Original))
                {
                    throw new IOException("配置文件已变化，请重新打开设置。");
                }
                if (File.Exists(path))
                {
                    File.Replace(temp, path, path + ".bak");
                }
                else
                {
                    File.Move(temp, path);
                }
            }
            finally { if (File.Exists(temp)) { File.Delete(temp); } }
        }
        );
    }

    private Document ReadDocument() => new(File.Exists(path) ? File.ReadAllBytes(path) : Array.Empty<byte>());

    private sealed class Document
    {
        public byte[] Original
        {
            get;
        }
        private readonly List<string> lines;
        private readonly string newline;
        private readonly Encoding encoding;
        [DllImport("kernel32")] private static extern uint GetACP();

        public Document(byte[] bytes)
        {
            Original = bytes;
            if (bytes.AsSpan().StartsWith(Encoding.Unicode.GetPreamble()))
            {
                encoding = Encoding.Unicode;
            }
            else if (bytes.AsSpan().StartsWith(Encoding.BigEndianUnicode.GetPreamble()))
            {
                encoding = Encoding.BigEndianUnicode;
            }
            else if (bytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()))
            {
                encoding = new UTF8Encoding(true, true);
            }
            else
            {
                try
                {
                    encoding = new UTF8Encoding(false, true);
                    encoding.GetCharCount(bytes);
                }
                catch (DecoderFallbackException)
                {
                    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                    encoding = Encoding.GetEncoding((int)GetACP(), EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                }
            }
            string text = encoding.GetString(bytes, encoding.GetPreamble().Length, bytes.Length - encoding.GetPreamble().Length);
            newline = text.Contains("\r\n") || text.Length == 0 ? "\r\n" : "\n";
            lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        }
        private (int Item, int End, bool Section) Locate(string section, string key)
        {
            bool inside = false;
            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i].Trim();
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    if (inside)
                    {
                        return (-1, i, true);
                    }
                    inside = String.Equals(line[1..^1].Trim(), section, StringComparison.OrdinalIgnoreCase);
                }
                else if (inside && line.IndexOf('=') is int eq && eq > 0 &&
                    String.Equals(line[..eq].Trim(), key, StringComparison.OrdinalIgnoreCase))
                {
                    return (i, i, true);
                }
            }
            return (-1, lines.Count > 0 && lines[^1] == "" ? lines.Count - 1 : lines.Count, inside);
        }
        private string Get(string section, string key, string fallback)
        {
            int i = Locate(section, key).Item;
            return i < 0 ? fallback : lines[i][(lines[i].IndexOf('=') + 1)..].Trim();
        }
        private bool Bool(string section, string key, bool fallback) => bool.TryParse(Get(section, key, ""), out var b) ? b : fallback;

        private ArchivePreset[] ReadPresets()
        {
            string value = Get("Screenshot", "AdditionalPresets", "");
            if (value.Length == 0) { return []; }
            try
            {
                var presets = JsonSerializer.Deserialize<ArchivePreset[]>(value);
                return presets?.Where(p => p is { AutoSaveKey: not null, Folder: not null, HistoryKey: not null })
                    .Select(p => p.Normalize()).ToArray() ?? [];
            }
            catch (JsonException)
            {
                // 不让手工损坏的附加预设阻断主程序启动，修改其它偏好时仍保留原始配置行。
                return [];
            }
        }

        private HistorySelection? ReadHistorySelection()
        {
            string value = Get("Screenshot", "LastHistoryPreset", "");
            if (value.Length == 0) { return null; }
            try
            {
                var last = JsonSerializer.Deserialize<HistorySelection>(value);
                return last is { Folder.Length: > 0, AutoSaveKey.Length: > 0, EntryKey: not null } ? last : null;
            }
            catch (JsonException) { return null; }
        }

        public LauncherSettings Settings()
        {
            var d = new LauncherSettings();
            int screenshotNumber(string key, int fallback, int min, int max) =>
                int.TryParse(Get("Screenshot", key, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) &&
                value >= min && value <= max ? value : fallback;
            var ink = Get("Screenshot", "InkColor", "");
            var copyColor = Get("Screenshot", "CopyColorKey", d.Screenshot.CopyColorKey.ToString());
            string hotkey(string s, string k, string fallback)
            {
                var raw = Get(s, k, fallback);
                return Shortcut.TryParse(raw, out var chord) ? chord.ToString() : raw;
            }
            return d with
            {
                Screenshot = d.Screenshot with
                {
                    CopyColorKey = Shortcut.TryParse(copyColor, out var key, forSelection: true) ? key : d.Screenshot.CopyColorKey,
                    ShowPixelLoupe = Bool("Screenshot", "ShowPixelLoupe", d.Screenshot.ShowPixelLoupe),
                    HideMoying = Bool("Screenshot", "HideMoying", d.Screenshot.HideMoying),
                    DoubleClickToFinish = Bool("Screenshot", "DoubleClickToFinish", d.Screenshot.DoubleClickToFinish),
                    ShapeWidth = screenshotNumber("ShapeWidth", d.Screenshot.ShapeWidth, 1, 32),
                    StrokeWidth = screenshotNumber("StrokeWidth", d.Screenshot.StrokeWidth, 1, 32),
                    MosaicMode = (MosaicMode)screenshotNumber("MosaicMode", (int)d.Screenshot.MosaicMode, (int)MosaicMode.Brush, (int)MosaicMode.Rectangle),
                    MosaicBrushSize = screenshotNumber("MosaicBrushSize", d.Screenshot.MosaicBrushSize, 1, ScreenshotSettings.MaxMosaicBrushSize),
                    NumberStyle = (NumberStyle)screenshotNumber("NumberStyle", (int)d.Screenshot.NumberStyle, (int)NumberStyle.Decimal, (int)NumberStyle.Alphabetic),
                    TextSize = screenshotNumber("TextSize", d.Screenshot.TextSize, 12, 96),
                    Watermark = new WatermarkStyle(
                        screenshotNumber("WatermarkFontSize", d.Screenshot.Watermark.FontSize, WatermarkStyle.MinFontSize, WatermarkStyle.MaxFontSize),
                        (WatermarkDensity)screenshotNumber("WatermarkDensity", (int)d.Screenshot.Watermark.Density, (int)WatermarkDensity.Sparse, (int)WatermarkDensity.Dense),
                        screenshotNumber("WatermarkAngle", d.Screenshot.Watermark.Angle, WatermarkStyle.MinAngle, WatermarkStyle.MaxAngle),
                        screenshotNumber("WatermarkTransparency", d.Screenshot.Watermark.Transparency, 0, 100)),
                    InkColor = ink.Length == 7 && ink[0] == '#' &&
                        int.TryParse(ink.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb)
                        ? Color.FromArgb(unchecked((int)0xff000000) | rgb) : d.Screenshot.InkColor,
                    CornerRadius = screenshotNumber("CornerRadius", d.Screenshot.CornerRadius, 0, 48),
                    Shadow = Bool("Screenshot", "Shadow", d.Screenshot.Shadow)
                },
                UiFontSize = int.TryParse(Get("General", "UiFontSize", ""), NumberStyles.None, CultureInfo.InvariantCulture, out int size)
                    && Enum.IsDefined((UiFontSize)size) ? (UiFontSize)size : d.UiFontSize,
                HotkeysEnabled = Bool("General", "EnableHotKey", d.HotkeysEnabled),
                AutoElevateScreenshotHotKey = Bool("General", "AutoElevateScreenshotHotKey", d.AutoElevateScreenshotHotKey),
                ScreenshotEnabled = Bool("General", "EnableScreenShot", d.ScreenshotEnabled),
                ScreenshotKey = hotkey("General", "HotKey", d.ScreenshotKey),
                AutoSaveKey = hotkey("Screenshot", "AutoSaveHotKey", d.AutoSaveKey),
                ScreenshotFolder = Get("Screenshot", "Folder", d.ScreenshotFolder),
                FolderGrouping = Enum.TryParse<ArchiveGrouping>(Get("Screenshot", "FolderGrouping", ""), true, out var grouping)
                    && Enum.IsDefined(grouping) ? grouping : d.FolderGrouping,
                HistoryKey = hotkey("Screenshot", "HistoryHotKey", d.HistoryKey),
                PresetName = Get("Screenshot", "PresetName", d.PresetName),
                AdditionalPresets = ReadPresets(),
                LastHistoryPreset = ReadHistorySelection(),
                HistoryLayout = Enum.TryParse<HistoryLayout>(Get("Screenshot", "HistoryLayout", ""), true, out var layout)
                    && Enum.IsDefined(layout) ? layout : d.HistoryLayout,
                HistoryTime = Enum.TryParse<HistoryTimeDisplay>(Get("Screenshot", "HistoryTime", ""), true, out var time)
                    && Enum.IsDefined(time) ? time : d.HistoryTime,
                PinnedZoomEnabled = Bool("Screenshot", "PinnedZoomEnabled", d.PinnedZoomEnabled),
                ZoomStepPercent = screenshotNumber("ZoomStepPercent", d.ZoomStepPercent, ImageZoom.MinStep, ImageZoom.MaxStep),
                RecordKey = hotkey("Recording", "HotKey", d.RecordKey),
                PauseKey = hotkey("Recording", "PauseHotKey", d.PauseKey),
                SearchKey = hotkey("FileSearch", "HotKey", d.SearchKey),
                FileSearchEnabled = Bool("FileSearch", "Enabled", d.FileSearchEnabled),
                AutoRun = Bool("General", "AutoRun", false),
                RunTip = Bool("General", "RunTip", true),
                TrayClickScreenshot = Bool("General", "TrayClickScreenshot", false),
                Folder = Get("Recording", "Folder", d.Folder),
                Fps = int.TryParse(Get("Recording", "FrameRate", "30"), out int fps) && fps is 15 or 30 or 60 ? fps : 30,
                WindowFrameRate = Enum.TryParse<WindowFrameRateMode>(Get("Recording", "WindowFrameRateMode", ""), out var mode)
                    && Enum.IsDefined(mode) ? mode : d.WindowFrameRate,
                AutoCopyVideo = Bool("Recording", "AutoCopyVideo", d.AutoCopyVideo),
                HideToolbarAfterCopy = Bool("Recording", "HideToolbarAfterCopy", d.HideToolbarAfterCopy),
                Speaker = Bool("Recording", "SystemSound", true),
                Mic = Bool("Recording", "Microphone", false),
                Pointer = Bool("Recording", "Cursor", true),
                Clicks = Bool("Recording", "ClickHighlight", false)
            };
        }
        public void Set(string section, string key, string value)
        {
            var pos = Locate(section, key);
            if (pos.Item >= 0)
            {
                lines[pos.Item] = lines[pos.Item][..(lines[pos.Item].IndexOf('=') + 1)] + value;
                return;
            }
            int index = pos.End;
            if (!pos.Section)
            {
                lines.Insert(index++, "[" + section + "]");
            }
            lines.Insert(index, key + "=" + value);
        }
        public void Save(string file)
        {
            string result = string.Join(newline, lines);
            try
            {
                File.WriteAllText(file, result, encoding);
            }
            catch (EncoderFallbackException) { File.WriteAllText(file, result, Encoding.Unicode); }
        }
    }
}
