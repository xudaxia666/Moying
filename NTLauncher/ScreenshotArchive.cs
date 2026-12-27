using System.Drawing.Imaging;
using System.Globalization;

namespace NTLauncher;

internal sealed record ArchivePreset(string AutoSaveKey = "", string Folder = "",
    ArchiveGrouping Grouping = ArchiveGrouping.Day, string HistoryKey = "", string Name = "")
{
    internal bool Empty => AutoSaveKey.Length == 0 && Folder.Length == 0 && HistoryKey.Length == 0 && Name.Length == 0;

    // 名称仅用于展示。未命名时跟随目录，根目录保留盘符。
    internal string DisplayName
    {
        get
        {
            if (Name.Length > 0) { return Name; }
            string leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(Folder));
            return leaf.Length == 0 ? Folder : leaf;
        }
    }

    internal ArchivePreset Normalize()
    {
        static string Key(string text) => Shortcut.TryParse(text, out var chord) ? chord.ToString() : text;
        return new(Key(AutoSaveKey), Folder.Trim(), Enum.IsDefined(Grouping) ? Grouping : ArchiveGrouping.Day,
            Key(HistoryKey), Name?.Trim() ?? "");
    }

    internal string Caption(int index, bool includeKey = false)
    {
        return string.Join("  ·  ", new[] { Name.Length == 0 ? $"预设 {index + 1}" : Name,
            includeKey ? AutoSaveKey : "", Name.Length == 0 ? DisplayName : "" }
            .Where(part => part.Length > 0));
    }

    internal string? ConfigurationError()
    {
        if (Empty) { return null; }
        if (string.IsNullOrWhiteSpace(AutoSaveKey) || !Shortcut.TryParse(AutoSaveKey, out _))
        {
            return "请同时设置「截图并保存」快捷键和截图目录。";
        }
        if (!Path.IsPathFullyQualified(Folder) || !Directory.Exists(Folder))
        {
            return "请选择可访问的截图目录，或清除截图存储设置。";
        }
        return null;
    }
}

// 仅由专用热键创建。一次选区、长截图及其编辑器共享同一个目标，途中改设置也不改变本次去向。
internal sealed class ScreenshotArchive(string folder, ArchiveGrouping grouping = ArchiveGrouping.Day)
{
    internal DateTime CapturedAt { get; } = DateTime.Now;
    internal ArchiveGrouping Grouping { get; } = grouping;

    // 只允许一级目录。设置预览、实际保存和历史发现使用同一组日期格式。
    private const string Day = "yyyy-MM-dd", CompactDay = "yyyyMMdd", ChineseDay = "yyyy年MM月dd日",
        Month = "yyyy-MM", Year = "yyyy年";
    private static readonly string[] DayFormats = [Day, CompactDay, ChineseDay];
    private static readonly string[] PeriodFormats = [Month, Year];

    internal static bool TryReadDay(string name, out DateOnly day) =>
        DateOnly.TryParseExact(name, DayFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    internal static bool IsPeriod(string name) =>
        DateOnly.TryParseExact(name, PeriodFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    internal static string Subfolder(ArchiveGrouping mode, DateTime time) => mode == ArchiveGrouping.Direct ? "" :
        time.ToString(mode switch
        {
            ArchiveGrouping.CompactDay => CompactDay,
            ArchiveGrouping.ChineseDay => ChineseDay,
            ArchiveGrouping.Month => Month,
            ArchiveGrouping.Year => Year,
            _ => Day
        }, CultureInfo.InvariantCulture);

    internal static string RelativePath(ArchiveGrouping mode, DateTime time) => Path.Combine(Subfolder(mode, time),
        AppIdentity.Name + "-" + time.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture) + ".png");

    internal string Save(Bitmap image, DateTime time, MemoryStream? encoded = null)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder)) { throw new DirectoryNotFoundException("截图目录不可用。"); }
        // Windows 文件名不允许半角冒号。文件夹与文件名只取同一次本地时间，避免跨午夜拆分。
        string target = Path.Combine(folder, RelativePath(Grouping, time));
        string stem = Path.GetFileNameWithoutExtension(target);
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) { throw new IOException("截图目录是链接，请检查保存位置。"); }
        string temp = Path.Combine(directory.FullName, $".screenshot-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (encoded == null) { image.Save(file, ImageFormat.Png); }
                else { encoded.WriteTo(file); }
                file.Flush(true);
            }
            // 同目录原子发布。只在目标确实重名时换序号，权限、空间等错误原样交给调用方。
            for (int i = 0; ; i++)
            {
                string path = Path.Combine(directory.FullName, stem + (i == 0 ? "" : "-" + i.ToString(CultureInfo.InvariantCulture)) + ".png");
                try
                {
                    File.Move(temp, path, false);
                    return path;
                }
                catch (IOException) when (File.Exists(path)) { }
            }
        }
        finally { File.Delete(temp); }
    }
}
