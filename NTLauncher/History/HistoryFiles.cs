using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using Microsoft.VisualBasic.FileIO;

namespace NTLauncher.History;

internal sealed record HistoryEntry(string Path, DateTime Time, int Sequence, long LastWrite, long Length)
{
    internal static HistoryEntry FromFile(FileInfo file)
    {
        var stamp = file.LastWriteTime;
        int sequence = 0;
        string stem = System.IO.Path.GetFileNameWithoutExtension(file.Name);
        // 同秒序号按数值倒序，不能按字符串把 -10 排在 -2 后面。导入的其它图片沿用文件时间。
        if (stem.Length >= 22 && DateTime.TryParseExact(stem[..22], "'墨影-'yyyy-MM-dd HH-mm-ss",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var named) &&
            (stem.Length == 22 || stem[22] == '-' && int.TryParse(stem.AsSpan(23), NumberStyles.None, CultureInfo.InvariantCulture, out sequence)))
        {
            stamp = named;
        }
        return new(file.FullName, stamp, sequence, file.LastWriteTimeUtc.Ticks, file.Length);
    }

    private void CheckCurrent()
    {
        // 目录可能在弹窗打开后被替换。不要把旧缩略图上的删除或贴图动作应用到同名新文件。
        var file = new FileInfo(Path);
        if (!file.Exists || file.LastWriteTimeUtc.Ticks != LastWrite || file.Length != Length ||
            file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Directory!.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException("图片已变动，请刷新历史图片组。");
        }
    }

    internal void Recycle(Action<string>? recycle = null)
    {
        CheckCurrent();
        // 交由系统处理回收，保留 Windows 在无法回收时的确认和错误提示。
        if (recycle != null) { recycle(Path); return; }
        FileSystem.DeleteFile(Path, UIOption.AllDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
    }

    internal Bitmap Read(Size limit = default) => Read(limit, out _);

    internal Bitmap Read(Size limit, out Size originalSize)
    {
        CheckCurrent();
        using var file = File.Open(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        // 在读取线程先完成 PNG 解码。延迟到 DrawImage 才解码会长时间占用 GDI+ 绘制资源，
        // 跨天加载新图时连 UI 线程上的日期文字也会等待。
        using var source = Image.FromStream(file, useEmbeddedColorManagement: false, validateImageData: true);
        originalSize = source.Size;
        var size = limit.IsEmpty ? originalSize : Fit(originalSize, limit);
        var image = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        try
        {
            using var g = Graphics.FromImage(image);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.DrawImage(source, new Rectangle(Point.Empty, size), new Rectangle(Point.Empty, source.Size), GraphicsUnit.Pixel);
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    internal static Size Fit(Size source, Size limit)
    {
        double scale = Math.Min(1, Math.Min((double)limit.Width / source.Width, (double)limit.Height / source.Height));
        return new Size(Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)));
    }
}

internal sealed class HistoryDay(DateOnly date)
{
    internal DateOnly Date => date;
    internal string DateLabel { get; } = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    internal string ShortLabel { get; } = date.ToString("MM.dd", CultureInfo.InvariantCulture);
    internal int Top { get; set; }
    internal List<HistoryEntry>? Items { get; set; }
    internal string? Error { get; set; }
    private readonly List<string> directories = [];
    private readonly List<HistoryEntry> loose = [];

    private static bool Picture(FileSystemInfo file) =>
        !file.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
        file.Extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif";

    private static void ReadPictures(DirectoryInfo directory, CancellationToken token, Action<HistoryEntry> add)
    {
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) { throw new IOException("日期目录已变化"); }
        foreach (var file in directory.EnumerateFiles())
        {
            token.ThrowIfCancellationRequested();
            if (Picture(file)) { add(HistoryEntry.FromFile(file)); }
        }
    }

    // 不受当前分类限制。按天的目录延迟到即将显示时再读，根目录及月、年目录按图片时间建日期轴。
    internal static List<HistoryDay> Discover(string folder, DateOnly today, CancellationToken token)
    {
        var days = new Dictionary<DateOnly, HistoryDay>();
        HistoryDay Group(DateOnly date)
        {
            if (!days.TryGetValue(date, out var day)) { days.Add(date, day = new HistoryDay(date)); }
            return day;
        }
        void AddPicture(HistoryEntry image) => Group(DateOnly.FromDateTime(image.Time)).loose.Add(image);
        Group(today);
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) { continue; }
            if (entry is FileInfo file)
            {
                if (Picture(file)) { AddPicture(HistoryEntry.FromFile(file)); }
            }
            else if (ScreenshotArchive.TryReadDay(entry.Name, out var day))
            {
                Group(day).directories.Add(entry.FullName);
            }
            else if (entry is DirectoryInfo period && ScreenshotArchive.IsPeriod(entry.Name))
            {
                // 个别分类被移走或权限发生变化时，仍保留其它分类中的可用图片。
                try { ReadPictures(period, token, AddPicture); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Group(today).Error = "部分截图目录无法读取";
                }
            }
        }
        return days.Values.OrderByDescending(d => d.Date == today).ThenByDescending(d => d.Date).ToList();
    }

    internal List<HistoryEntry> Load(CancellationToken token)
    {
        var items = new List<HistoryEntry>(loose);
        foreach (string directory in directories)
        {
            try { ReadPictures(new DirectoryInfo(directory), token, items.Add); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = "部分截图目录无法读取";
            }
        }
        if (items.Count == 0 && directories.Count > 0 && Error != null) { Error = "无法读取这一天的图片"; }
        return items.OrderByDescending(i => i.Time).ThenByDescending(i => i.Sequence)
            .ThenBy(i => i.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
