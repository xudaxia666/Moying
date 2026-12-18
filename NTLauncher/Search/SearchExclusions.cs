namespace NTLauncher.Search;

// 默认项也只是可编辑的路径。** 只匹配目录层级，后面必须是完整的单个目录名。
internal sealed class SearchExclusions
{
    private const string Any = @"**\";
    private readonly string[] paths;
    private readonly (string Root, string Part, string End)[] patterns;
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;

    public SearchExclusions(SearchOptions options)
    {
        paths = options.Excluded;
        patterns = options.ExcludedPatterns.Select(p =>
        {
            int at = p.IndexOf(Any, StringComparison.Ordinal);
            string end = "\\" + p[(at + Any.Length)..];
            return (p[..at], end + "\\", end);
        }).ToArray();
    }

    public static bool Pattern(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return false; }
        int at = value.IndexOf(Any, StringComparison.Ordinal);
        if (at < 0 || at > 0 && (value[at - 1] != '\\' || !Path.IsPathFullyQualified(value))) { return false; }
        string name = value[(at + Any.Length)..];
        return name.Length > 0 && name is not "." and not ".." && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    public bool Matches(string path)
    {
        foreach (var p in patterns)
        {
            if (p.Root.Length != 0 && !path.StartsWith(p.Root, StringComparison.OrdinalIgnoreCase)) { continue; }
            if (path.EndsWith(p.End, StringComparison.OrdinalIgnoreCase) ||
                path.Contains(p.Part, StringComparison.OrdinalIgnoreCase)) { return true; }
        }
        foreach (string item in paths)
        {
            if (SearchOptions.Under(path, item)) { return true; }
        }
        return false;
    }

    internal static string[] Defaults()
    {
        var items = new List<string> { Any + "node_modules" };
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var roots = SearchVolume.Connected().Where(v => !v.Portable).Select(v => v.Root).ToArray();

        void Add(string path)
        {
            if (!Path.IsPathFullyQualified(path) || !roots.Any(r => SearchOptions.Under(path, r))) { return; }
            path = Path.TrimEndingDirectorySeparator(path);
            if (IgnoreCase.Equals(path, Path.GetPathRoot(path)) || (!Directory.Exists(path) && !File.Exists(path))) { return; }
            if (items.Any(p => !Pattern(p) && SearchOptions.Under(path, p))) { return; }
            items.Add(path);
        }
        foreach (string root in roots) { Add(Path.Combine(root, "dev-cache")); }
        Add(windows);
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        Add(Path.Combine(local, "Programs"));
        Add(Path.Combine(local, "Temp"));
        Add(Path.Combine(common, "Package Cache"));
        foreach (string root in roots)
        {
            foreach (string name in new[] { "Program Files", "Program Files (x86)", "WindowsApps", "WpSystem",
                "$Recycle.Bin", "System Volume Information", "Recovery", "$Windows.~WS", "$Windows.~BT",
                "Windows.old", "PerfLogs", "WUDownloadCache", "pagefile.sys", "swapfile.sys", "hiberfil.sys",
                "DumpStack.log", "DumpStack.log.tmp", "bootmgr", ".pnpm-store", "QQMusicCache" })
            {
                Add(Path.Combine(root, name));
            }
        }

        // 只在应用数据树中匹配通用缓存名，不能排除源码里的 Cache、build、target 等目录。
        var appData = Path.GetDirectoryName(local);
        if (appData != null && IgnoreCase.Equals(Path.GetFileName(appData), "AppData"))
        {
            foreach (string name in new[] { "Cache", "Caches", "Code Cache", "GPUCache", "CacheStorage",
                "CachedData", "DawnCache", "ShaderCache", "GrShaderCache", "cache2" })
            {
                items.Add(Path.Combine(appData, Any + name));
            }
        }
        foreach (string name in new[] { ".cache", "npm-cache", @".nuget\packages", @".gradle\caches", @".cargo\registry" })
        {
            Add(Path.Combine(profile, name));
        }
        foreach (string name in new[] { "npm-cache", "pnpm-cache", "go-build", "ms-playwright", @"uv\cache", "D3DSCache" })
        {
            Add(Path.Combine(local, name));
        }
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm-cache"));
        string repository = Path.Combine(profile, @".m2\repository");
        Add(repository);
        // Maven 仓库可能已迁到其他盘。只收录确认含 Maven 元数据的本机目标，不跟随任意链接扫描。
        try
        {
            if (Directory.Exists(repository) && new DirectoryInfo(repository).LinkTarget is { } target &&
                roots.Any(r => SearchOptions.Under(target, r)) && Directory.Exists(Path.Combine(target, @"org\apache\maven")))
            {
                Add(target);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        foreach (string root in roots)
        {
            // 自定义安装目录常混放微信文件、草稿及素材。只取明确的程序子目录，保留同级用户数据。
            var software = Path.Combine(root, "soft");
            Add(Path.Combine(software, "dingdingcache"));
            Add(Path.Combine(software, "JianyingPro Prerender"));
            foreach (var parent in new[] { software, Path.Combine(root, "tools") })
            {
                foreach (var dir in Subfolders(parent))
                {
                    if (IsInstall(dir)) { Add(dir); continue; }
                    if (parent != software) { continue; }
                    foreach (var child in Subfolders(dir))
                    {
                        if (IsInstall(child)) { Add(child); }
                    }
                }
            }
        }
        return items.Distinct(IgnoreCase).ToArray();
    }

    private static string[] Subfolders(string path)
    {
        try
        {
            if (!Directory.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) { return []; }
            return Directory.GetDirectories(path, "*", new EnumerationOptions
            {
                IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static bool IsInstall(string path)
    {
        try
        {
            // 不依据上次访问时间猜测使用频率。带卸载程序或常见程序入口的目录才加入默认项。
            return Directory.EnumerateFiles(path, "*.exe").Any(f =>
                Path.GetFileName(f).StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(f).StartsWith("uninst", StringComparison.OrdinalIgnoreCase) ||
                IgnoreCase.Equals(Path.GetFileNameWithoutExtension(f), Path.GetFileName(path)) ||
                IgnoreCase.Equals(Path.GetFileName(f), "wpsupdate.exe") ||
                IgnoreCase.Equals(Path.GetFileName(f), "wemeetapp.exe") ||
                IgnoreCase.Equals(Path.GetFileName(f), "Photoshop.exe"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
