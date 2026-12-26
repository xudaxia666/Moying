using System.Drawing.Imaging;
using System.Globalization;

namespace NTLauncher;

// 仅由专用热键创建。一次选区、长截图及其编辑器共享同一个目标，途中改设置也不改变本次去向。
internal sealed class ScreenshotArchive(string folder)
{
    internal DateTime CapturedAt { get; } = DateTime.Now;

    internal static string? ConfigurationError(LauncherSettings settings)
    {
        bool hasKey = !string.IsNullOrWhiteSpace(settings.AutoSaveKey);
        bool hasFolder = !string.IsNullOrWhiteSpace(settings.ScreenshotFolder);
        if (!hasKey && !hasFolder && string.IsNullOrWhiteSpace(settings.HistoryKey)) { return null; }
        if (!hasKey || !Shortcut.TryParse(settings.AutoSaveKey, out _)) { return "请同时设置「截图并保存」快捷键和截图目录。"; }
        if (!hasFolder || !Path.IsPathFullyQualified(settings.ScreenshotFolder) || !Directory.Exists(settings.ScreenshotFolder))
        {
            return "请选择可访问的截图目录，或清除截图存储设置。";
        }
        return null;
    }

    internal string Save(Bitmap image, DateTime time, MemoryStream? encoded = null)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder)) { throw new DirectoryNotFoundException("截图目录不可用。"); }
        string date = time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // Windows 文件名不允许半角冒号。文件夹与文件名只取同一次本地时间，避免跨午夜拆分。
        string stem = AppIdentity.Name + "-" + time.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
        var day = Directory.CreateDirectory(Path.Combine(folder, date));
        if (day.Attributes.HasFlag(FileAttributes.ReparsePoint)) { throw new IOException("截图日期目录是链接，请检查保存位置。"); }
        string temp = Path.Combine(day.FullName, $".screenshot-{Guid.NewGuid():N}.tmp");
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
                string path = Path.Combine(day.FullName, stem + (i == 0 ? "" : "-" + i.ToString(CultureInfo.InvariantCulture)) + ".png");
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
