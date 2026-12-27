using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NTLauncher;

// 内置规则的名称也是导入、合并时的固定键。文件只保存它们的启用状态，更新识别逻辑不必迁移配置。
internal sealed record RedactionRule(string Name, bool Enabled = true, string? Keyword = null, string? Pattern = null)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(150);
    private static Regex Matcher(string pattern) => new(pattern, RegexOptions.CultureInvariant, Timeout);
    private static readonly Regex Identity = Matcher(
        @"(?<![0-9])[1-9][0-9]{5}[-一]?(?<mask>(?:18|19|20)[0-9]{6})[-一]?[0-9]{3}[0-9Xx×](?![0-9])");
    private static readonly Regex Card = Matcher(
        @"(?<![0-9])[1-9](?:[-一]?[0-9]){8,14}[-一]?(?<mask>[0-9](?:[-一]?[0-9]){3})(?![0-9])");
    private static readonly Regex Mobile = Matcher(@"(?<![0-9])(?:\+?86[-一]?)?1[3-9][0-9][-一]?[0-9]{4}[-一]?(?<mask>[0-9]{4})(?![0-9])");
    private static readonly Regex CardLabel = Matcher(@"(?:卡号|银行卡|信用卡|借记卡|储蓄卡|银行账号|收款账号|(?i:bankcard|cardnumber))[:=《]?$");
    private static readonly Regex OrderLabel = Matcher(@"(?:订单|流水|运单|快递|合同|交易|单据)(?:编号|号码|号)?[:=《]?$");
    private static readonly Regex OtherNumber = Matcher(@"号[^0-9]?$");
    private static readonly Regex BankHint = Matcher(@"(?:银|钅艮|卡|账户|账号)[^0-9]{0,6}$");
    private const string PersonLabel = @"(?:姓名|联系[.·]?人|收件人|收货人|寄件人|持卡人|开户人|户名|申请人|经办人|客户名|患者)";
    private static readonly Dictionary<string, (string Hint, Regex Expression)> BuiltIns = new()
    {
        ["手机号"] = ("遮住最后 4 位", Mobile),
        ["身份证"] = ("遮住 18 位号码中的 8 位出生日期", Identity),
        ["银行卡"] = ("遮住最后 4 位", Card),
        ["姓名"] = ("姓名、联系人、收件人等字段保留首字", Matcher(
            @"(?:" + PersonLabel + @"[:=]|(?<![\u3400-\u9fff])(?:真实|用户|客户|紧急)?" + PersonLabel + @")" +
            @"[\u3400-\u9fff](?<mask>[\u3400-\u9fff]{1,3}?)(?=$|[^\u3400-\u9fff]|手机|电话|地址|联系|性别|身份|邮箱|年龄)")),
        ["邮箱"] = ("遮住 @ 前的账号，保留域名", Matcher(
            @"(?<mask>[A-Za-z0-9_+%-]+(?:[.·。][A-Za-z0-9_+%-]+)*)@(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?[.·。,°])+?[A-Za-z]{2,63}")),
        ["验证码"] = ("遮住验证码、动态码等字段的 4–8 位数字", Matcher(
            @"(?:验(?:证|讠正)码|动态码|校验码|安全码|(?i:OTP|verificationcode))[为是]?[:=]?(?<mask>[0-9]{4,8})(?![0-9])"))
    };

    internal static RedactionRule[] Defaults => BuiltIns.Keys.Select(name => new RedactionRule(name)).ToArray();
    internal bool BuiltIn => BuiltIns.ContainsKey(Name);
    internal bool Numeric => Name is "手机号" or "身份证" or "银行卡" or "验证码";
    internal string Hint => BuiltIn ? BuiltIns[Name].Hint : Keyword != null ? $"关键词　{Keyword}" : $"正则　{Pattern}";

    // 小字号的 5、0、1 常被识别成 S、O、I。仅为数字规则生成等长副本，保留邮箱、关键词及 OCR 原始坐标。
    private static readonly Regex DigitRun = Matcher(@"[0-9SOIl]{4,}");
    internal static string RepairDigits(string text) => DigitRun.Replace(text, match =>
    {
        var value = match.Value;
        int errors = value.Count(c => !char.IsAsciiDigit(c));
        if (errors == 0 || errors > Math.Min(3, value.Length / 4)) { return value; }
        return value.Replace('S', '5').Replace('O', '0').Replace('I', '1').Replace('l', '1');
    });

    internal Regex Compile()
    {
        if (BuiltIns.TryGetValue(Name, out var preset))
        {
            if (Keyword != null || Pattern != null) { throw new InvalidDataException($"“{Name}”是内置规则，请为自定义规则换一个名称。"); }
            return preset.Expression;
        }
        if ((Keyword == null) == (Pattern == null) || string.IsNullOrWhiteSpace(Keyword ?? Pattern) ||
            (Keyword ?? Pattern)!.Length > 256)
        {
            throw new InvalidDataException($"“{Name}”需填写 keyword 或 pattern 中的一项，长度为 1–256 个字符。");
        }
        string expression = Pattern ?? Regex.Escape(string.Concat(Keyword!.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c))));
        try
        {
            // 外部表达式只允许非回溯引擎支持的语法，不执行脚本，不把识别内容放进报错。
            var regex = new Regex(expression, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, Timeout);
            if (regex.IsMatch("")) { throw new InvalidDataException($"“{Name}”不能匹配空字符串。"); }
            return regex;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException($"“{Name}”的正则格式有误或过于复杂。请使用非回溯正则，可用 (?<mask>…) 指定遮盖部分。");
        }
    }

    internal static bool Accept(Regex expression, Match match, string text)
    {
        var prefix = text.AsSpan(0, match.Index);
        if (expression == Mobile) { return !OrderLabel.IsMatch(prefix); }
        if (expression == Identity)
        {
            return DateOnly.TryParseExact(match.Groups["mask"].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                && !CardLabel.IsMatch(prefix) && !OrderLabel.IsMatch(prefix);
        }
        if (expression != Card) { return true; }
        // 18 位长串优先看字段和出生日期，避免把身份证尾号或订单号也涂掉。
        if (CardLabel.IsMatch(prefix)) { return true; }
        if (OrderLabel.IsMatch(prefix) || Identity.IsMatch(match.Value)) { return false; }
        // 小字「订单号」「流水号」可能只剩末尾的「号」可读。其他编号字段不能仅凭长度、前缀推断为银行卡。
        if (OtherNumber.IsMatch(prefix) && !BankHint.IsMatch(prefix)) { return false; }
        var digits = string.Concat(match.Value.Where(char.IsAsciiDigit));
        if (digits.Length >= 16 && digits.StartsWith("62", StringComparison.Ordinal)) { return true; }
        // 没有卡号标签的普通长串，要求常见卡组织前缀和 Luhn 校验同时成立。
        if (digits[0] is not ('3' or '4' or '5' or '6')) { return false; }
        int sum = 0;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            int digit = digits[i] - '0';
            if ((digits.Length - i) % 2 == 0) { digit *= 2; }
            sum += digit > 9 ? digit - 9 : digit;
        }
        return sum % 10 == 0;
    }
}

internal static class RedactionRules
{
    private sealed record Document(int Version, RedactionRule[] Rules);
    private const int MaxBytes = 64 * 1024;
    internal static string LocalPath => Path.Combine(AppContext.BaseDirectory, "redaction-rules.json");
    private static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static RedactionRule[] Load() => File.Exists(LocalPath)
        ? Import(LocalPath, RedactionRule.Defaults) : RedactionRule.Defaults;

    internal static RedactionRule[] Import(string path, IReadOnlyList<RedactionRule> existing)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxBytes) { throw new InvalidDataException("打码规则文件不能超过 64 KB。"); }
        RedactionRule[] incoming;
        try
        {
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
            var content = reader.ReadToEnd();
            if (Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase))
            {
                incoming = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct().Select(value => new RedactionRule(value, Keyword: value)).ToArray();
            }
            else
            {
                var document = JsonSerializer.Deserialize<Document>(content, Format);
                if (document is not { Version: 1, Rules: not null })
                {
                    throw new InvalidDataException("请使用 version 为 1 且包含 rules 列表的 JSON 规则文件。");
                }
                incoming = document.Rules;
            }
        }
        catch (JsonException ex) { throw new InvalidDataException($"规则文件第 {ex.LineNumber + 1} 行格式有误，请检查字段和 JSON 语法。"); }
        catch (DecoderFallbackException) { throw new InvalidDataException("请使用 UTF-8 编码的打码规则文件。"); }
        Validate(incoming);
        var merged = existing.ToDictionary(r => r.Name);
        foreach (var rule in incoming) { merged[rule.Name] = rule; }
        if (merged.Count > 128) { throw new InvalidDataException("合并后最多支持 128 条打码规则。"); }
        return merged.Values.ToArray();
    }

    private static void Validate(RedactionRule[] rules)
    {
        if (rules.Length is 0 or > 128) { throw new InvalidDataException("请提供 1–128 条打码规则。"); }
        var names = new HashSet<string>();
        foreach (var rule in rules)
        {
            if (rule == null || string.IsNullOrWhiteSpace(rule.Name) || rule.Name.Length > 64 ||
                rule.Name != rule.Name.Trim() || rule.Name.Any(char.IsControl) || !names.Add(rule.Name))
            {
                throw new InvalidDataException("规则名应为 1–64 个字符，不能重复或带有首尾空格、换行。");
            }
            rule.Compile();
        }
    }

    internal static void Save(string path, RedactionRule[] rules)
    {
        Validate(rules);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Document(1, rules), Format);
        if (bytes.Length > MaxBytes) { throw new InvalidDataException("合并后的规则超过 64 KB，请减少规则后再保存。"); }
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            if (File.Exists(path)) { File.Replace(temp, path, path == LocalPath ? path + ".bak" : null); }
            else { File.Move(temp, path); }
        }
        finally { if (File.Exists(temp)) { File.Delete(temp); } }
    }
}
