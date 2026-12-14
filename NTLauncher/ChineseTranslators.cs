using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NTLauncher;

internal static class ChineseTranslators
{
    internal static HttpRequestMessage Create(TranslationEngine engine, string appId, string secret,
        string source, string target, string text)
    {
        string salt = Guid.NewGuid().ToString("N");
        var fields = new Dictionary<string, string> { ["q"] = text, ["salt"] = salt };
        string endpoint;
        if (engine == TranslationEngine.Youdao)
        {
            if (text.Length > 5000)
            {
                throw new InvalidOperationException("有道翻译单次最多 5000 个字符，请缩短原文或分段翻译。");
            }
            endpoint = "https://openapi.youdao.com/api";
            fields["from"] = YoudaoLanguage(source);
            fields["to"] = YoudaoLanguage(target);
            fields["strict"] = "true";
            fields["appKey"] = appId;
            fields["signType"] = "v3";
            string time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            fields["curtime"] = time;
            // 有道 v3 示例使用 UTF-16 长度和下标。仅签名输入取首尾各 10 位，表单仍提交完整原文。
            string input = text.Length <= 20 ? text : text[..10] + text.Length.ToString(CultureInfo.InvariantCulture) + text[^10..];
            byte[] signature = SHA256.HashData(Encoding.UTF8.GetBytes(appId + input + salt + time + secret));
            fields["sign"] = Convert.ToHexString(signature).ToLowerInvariant();
        }
        else if (engine == TranslationEngine.Baidu)
        {
            // 单次额度取决于应用套餐，交给平台判断，不主动分段产生多次计费。
            endpoint = "https://fanyi-api.baidu.com/api/trans/vip/translate";
            fields["from"] = BaiduLanguage(source);
            fields["to"] = BaiduLanguage(target);
            fields["appid"] = appId;
            // 百度通用翻译规定用未做表单编码的原文计算 MD5，提前转义会导致签名校验失败。
            byte[] signature = MD5.HashData(Encoding.UTF8.GetBytes(appId + text + salt + secret));
            fields["sign"] = Convert.ToHexString(signature).ToLowerInvariant();
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(engine));
        }
        return new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(fields) };
    }

    private static string YoudaoLanguage(string language) => language switch
    {
        "zh-Hans" => "zh-CHS", "zh-Hant" => "zh-CHT", _ => language
    };

    private static string BaiduLanguage(string language) => language switch
    {
        "zh-Hans" => "zh", "zh-Hant" => "cht", "ja" => "jp", "ko" => "kor",
        "fr" => "fra", "es" => "spa", _ => language
    };

    internal static string Parse(TranslationEngine engine, JsonElement root)
    {
        // 两家都可能在 HTTP 200 中返回业务错误。只显示本地提示，避免回显原文或鉴权信息。
        if (engine == TranslationEngine.Youdao)
        {
            string code = root.GetProperty("errorCode").ToString();
            if (code != "0")
            {
                throw new InvalidOperationException(code switch
                {
                    "102" => "有道不支持当前语言组合，请更换语言。",
                    "103" => "有道翻译原文过长，请分段翻译。",
                    "108" or "111" or "202" => "有道鉴权失败，请检查应用 ID 和应用密钥。",
                    "110" or "112" or "205" => "请在有道智云为当前应用绑定文本翻译 API。",
                    "203" => "请在有道智云检查应用的 IP 白名单。",
                    "206" => "有道时间戳校验失败，请同步电脑时间后重试。",
                    "207" => "有道拒绝了重复请求，请重新翻译。",
                    "401" => "有道账户余额不足，请检查账户或切换引擎。",
                    "411" or "412" => "有道翻译请求过于频繁，请稍后重试。",
                    _ => "有道翻译失败，请稍后重试或切换引擎。"
                });
            }
            return string.Join(Environment.NewLine, root.GetProperty("translation").EnumerateArray()
                .Select(item => item.GetString() ?? throw new JsonException()));
        }
        if (engine != TranslationEngine.Baidu)
        {
            throw new ArgumentOutOfRangeException(nameof(engine));
        }
        if (root.TryGetProperty("error_code", out var error) && error.ToString() != "52000")
        {
            throw new InvalidOperationException(error.ToString() switch
            {
                "52001" => "百度翻译超时，请缩短原文或稍后重试。",
                "52003" or "58002" => "请检查百度 APPID 并确认已开通通用文本翻译。",
                "54001" => "百度签名校验失败，请检查 APPID 和密钥。",
                "54003" or "54005" => "百度翻译请求过于频繁，请稍后重试。",
                "54004" => "百度账户余额不足，请检查账户或切换引擎。",
                "58000" or "58003" => "百度限制了当前 IP 的访问，请检查翻译平台的账号和 IP 设置。",
                "58001" => "百度不支持当前语言组合，请更换语言。",
                "90107" => "请在百度翻译开放平台检查开发者认证状态。",
                "20003" => "百度未接受这段原文，请检查内容或切换引擎。",
                _ => "百度翻译失败，请稍后重试或切换引擎。"
            });
        }
        return string.Join(Environment.NewLine, root.GetProperty("trans_result").EnumerateArray()
            .Select(item => item.GetProperty("dst").GetString() ?? throw new JsonException()));
    }
}
