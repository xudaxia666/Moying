using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NTLauncher;

internal enum TranslationEngine
{
    Local = 0, Youdao = 1, Baidu = 2, Microsoft = 3, Google = 4, Chat = 5, LibreTranslate = 6
}

internal sealed class TranslationProfile
{
    public TranslationEngine Engine { get; init; }
    public string AppId { get; init; } = "";
    public string Region { get; init; } = "";
    public string Secret { get; init; } = "";
    public string Endpoint { get; init; } = "";
    public string Model { get; init; } = "";

    internal static string Name(TranslationEngine engine) => engine switch
    {
        TranslationEngine.Local => "本地离线",
        TranslationEngine.Youdao => "有道翻译",
        TranslationEngine.Baidu => "百度翻译",
        TranslationEngine.Microsoft => "微软翻译",
        TranslationEngine.Google => "Google 翻译",
        TranslationEngine.Chat => "自定义大模型",
        TranslationEngine.LibreTranslate => "自定义 LibreTranslate",
        _ => throw new ArgumentOutOfRangeException(nameof(engine))
    };

    internal Uri CustomEndpoint()
    {
        if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            throw new ArgumentException("请填写不含凭证、查询参数和片段的 HTTPS 地址。本机可用 HTTP。");
        }
        string path = uri.AbsolutePath.TrimEnd('/');
        string suffix = Engine == TranslationEngine.Chat ? "/chat/completions" : "/translate";
        if (path.Length == 0 && Engine == TranslationEngine.Chat) { path = "/v1"; }
        if (!path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { path += suffix; }
        return new UriBuilder(uri) { Path = path }.Uri;
    }

    internal void Validate()
    {
        if (Engine == TranslationEngine.Local || !Enum.IsDefined(Engine))
        {
            throw new ArgumentException("请选择可配置的翻译引擎。");
        }
        if (Engine is TranslationEngine.Baidu or TranslationEngine.Youdao && string.IsNullOrWhiteSpace(AppId))
        {
            throw new ArgumentException("请填写应用 ID。");
        }
        if (Engine is TranslationEngine.Chat or TranslationEngine.LibreTranslate)
        {
            _ = CustomEndpoint();
            if (Engine == TranslationEngine.Chat && string.IsNullOrWhiteSpace(Model))
            {
                throw new ArgumentException("请填写模型名称。");
            }
        }
        else if (string.IsNullOrWhiteSpace(Secret))
        {
            throw new ArgumentException("请填写密钥。");
        }
        if (Secret.Any(char.IsControl) || Region.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
        {
            throw new ArgumentException("密钥或区域格式无效，请检查输入。");
        }
    }

    private static string ProfilePath(string directory, TranslationEngine engine) =>
        Path.Combine(directory, "Translation", engine + ".bin");

    internal static TranslationProfile? Load(TranslationEngine engine)
    {
        string path = ProfilePath(AppIdentity.DataDirectory, engine);
        if (!File.Exists(path))
        {
            // 只在新配置缺失时兼容旧版。新文件损坏或解密失败时仍向用户报错，避免误用旧凭证。
            path = ProfilePath(AppIdentity.LegacyDataDirectory, engine);
        }
        if (!File.Exists(path)) { return null; }
        var clear = ProtectedData.Unprotect(File.ReadAllBytes(path), Encoding.UTF8.GetBytes(engine.ToString()), DataProtectionScope.CurrentUser);
        try
        {
            var profile = JsonSerializer.Deserialize<TranslationProfile>(clear);
            if (profile?.Engine != engine) { throw new InvalidDataException("翻译引擎配置不匹配。"); }
            profile.Validate();
            return profile;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    internal void Save()
    {
        Validate();
        // 每个引擎独立保存在当前 Windows 用户目录。原子替换和备份只操作密文，不触碰墨影的 config.ini。
        string path = ProfilePath(AppIdentity.DataDirectory, Engine);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] clear = JsonSerializer.SerializeToUtf8Bytes(this);
        try
        {
            var encrypted = ProtectedData.Protect(clear, Encoding.UTF8.GetBytes(Engine.ToString()), DataProtectionScope.CurrentUser);
            File.WriteAllBytes(temp, encrypted);
            if (File.Exists(path))
            {
                File.Replace(temp, path, path + ".bak");
            }
            else { File.Move(temp, path); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            File.Delete(temp);
        }
    }
}
