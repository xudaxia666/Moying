using System.Diagnostics;

namespace NTLauncher;

internal static class RecordingGif
{
    public static async Task ExportAsync(string video, string destination)
    {
        string? ffmpeg = new[] { Path.Combine(AppContext.BaseDirectory, "tools") }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            .Select(dir => dir.Trim().Trim('"'))
            .Where(Path.IsPathFullyQualified)
            .Select(dir => Path.Combine(dir, "ffmpeg.exe"))
            .FirstOrDefault(File.Exists);
        if (ffmpeg == null) { throw new FileNotFoundException($"未找到 FFmpeg。可将 ffmpeg.exe 放在{AppIdentity.Name}的 tools 目录后重新导出。"); }
        string id = Guid.NewGuid().ToString("N");
        string palette = Path.Combine(Path.GetTempPath(), $"Moying-palette-{id}.png");
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".recording-{id}.gif");
        var original = new FileInfo(destination);
        DateTime? overwriteVersion = original.Exists ? original.LastWriteTimeUtc : null;
        const string filter = "fps=12,scale=w='min(960,iw)':h=-1:flags=lanczos";
        try
        {
            // 分两次生成调色板和动图，长视频不用将全部帧缓存在内存里。
            await Run(ffmpeg, "-i", video, "-vf", filter + ",palettegen=stats_mode=diff", "-frames:v", "1", "-update", "1", palette);
            await Run(ffmpeg, "-i", video, "-i", palette, "-filter_complex", "[0:v]" + filter + "[v];[v][1:v]paletteuse=dither=sierra2_4a", "-an", "-loop", "0", temporary);
            if (new FileInfo(temporary).Length == 0) { throw new IOException("编码器没有生成动图。"); }
            if (overwriteVersion.HasValue && File.GetLastWriteTimeUtc(destination) != overwriteVersion.Value)
            { throw new IOException("目标文件在导出过程中已变化，请换一个文件名。"); }
            File.Move(temporary, destination, overwriteVersion.HasValue);
        }
        finally
        {
            foreach (string file in new[] { palette, temporary })
            {
                try { File.Delete(file); } catch (IOException) { }
            }
        }
    }

    private static async Task Run(string exe, params string[] arguments)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (string arg in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-n" }.Concat(arguments))
        { info.ArgumentList.Add(arg); }
        using var process = Process.Start(info) ?? throw new IOException("无法启动 FFmpeg。");
        Task<string> read = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string error = (await read).Trim();
        if (process.ExitCode != 0)
        { throw new IOException(error.Length == 0 ? $"FFmpeg 退出码 {process.ExitCode}" : error[..Math.Min(error.Length, 480)]); }
    }
}
