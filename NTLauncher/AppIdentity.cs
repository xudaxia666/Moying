namespace NTLauncher;

internal static class AppIdentity
{
    public const string Name = "墨影";
    public const string Title = Name + " · 截图与录屏";
    public const string Author = "xudaxia666";
    public const string AuthorUrl = "https://github.com/" + Author;
    public const string RepositoryUrl = AuthorUrl + "/Moying";
    public static string Version => typeof(AppIdentity).Assembly.GetName().Version!.ToString(3);
    public static string Caption(string operation) => $"{Name} · {operation}";

    // 自启动和离线翻译都要使用本次构建的应用入口，不能误启动旧目录的副本或 dotnet 宿主。
    private static readonly string AppId = typeof(AppIdentity).Assembly.GetName().Name!;
    public static string ExecutablePath => Path.Combine(AppContext.BaseDirectory, AppId + ".exe");

    // 新数据只写入墨影目录，旧版的加密配置和已下载模型按文件兼容读取。
    private static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static string DataDirectory => Path.Combine(Local, AppId);
    public static string LegacyDataDirectory => Path.Combine(Local, "NTLauncher");
}
