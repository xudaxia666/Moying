using BergamotTranslatorSharp;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NTLauncher;

internal sealed class LocalTranslation
{
    internal static readonly Dictionary<string, string> Languages = new()
    {
        ["zh-Hans"] = "简体中文", ["en"] = "英语", ["zh-Hant"] = "繁体中文", ["ja"] = "日语",
        ["ko"] = "韩语", ["fr"] = "法语", ["de"] = "德语", ["ru"] = "俄语", ["es"] = "西班牙语",
        ["it"] = "意大利语", ["pt"] = "葡萄牙语"
    };

    internal static string SuggestSource(string text)
    {
        // 只给出初始选项。优先识别假名、谚文等特征，避免日文里的汉字把方向带反。
        int han = 0, latin = 0, cyrillic = 0;
        foreach (char c in text)
        {
            switch (c)
            {
                case >= '\u3041' and <= '\u3096' or >= '\u30A1' and <= '\u30FA': return "ja";
                case >= '\uAC00' and <= '\uD7A3': return "ko";
                case >= '\u0400' and <= '\u04FF': cyrillic++; break;
                case >= '\u3400' and <= '\u9FFF': han++; break;
                case >= 'A' and <= 'Z' or >= 'a' and <= 'z': latin++; break;
            }
        }
        if (cyrillic > Math.Max(han, latin))
        {
            return "ru";
        }
        return han * 2 > latin ? "zh-Hans" : "en";
    }

    // 固定 Firefox 桌面版的模型、词表与 SHA-256，避免不同版本混用。下载地址不含截图或原文。
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        BaseAddress = new Uri("https://firefox-settings-attachments.cdn.mozilla.net/main-workspace/translations-models/")
    };
    private static readonly Dictionary<string, Asset[]> Models = ReadManifest();
    private static readonly Dictionary<string, SemaphoreSlim> FileLocks = Models.Values.SelectMany(files => files)
        .Select(file => file.Sha256).Distinct().ToDictionary(hash => hash, _ => new SemaphoreSlim(1, 1));
    private static readonly SemaphoreSlim Inference = new(1, 1);
    private readonly Asset[][] packs;

    internal LocalTranslation(string source, string target)
    {
        packs = source == "en" || target == "en"
            ? [Models[$"{source}_{target}"]]
            : [Models[$"{source}_en"], Models[$"en_{target}"]];
    }

    private static Dictionary<string, Asset[]> ReadManifest()
    {
        using var stream = typeof(LocalTranslation).Assembly.GetManifestResourceStream(typeof(LocalTranslation), "Resources.TranslationModels.json");
        return JsonSerializer.Deserialize<Dictionary<string, Asset[]>>(stream!)!;
    }

    private sealed record Asset(string Kind, string File, long Bytes, string Sha256)
    {
        private string Name => Sha256 + Path.GetExtension(File);
        public string Cache => Path.Combine(AppIdentity.DataDirectory, "TranslationModels", Name);
        private string[] Candidates => [
            Path.Combine(AppContext.BaseDirectory, "TranslationModels", Name),
            Cache,
            Path.Combine(AppIdentity.LegacyDataDirectory, "TranslationModels", Name)
        ];
        private volatile bool damaged;

        private bool HasSize(string path) => new FileInfo(path) is { Exists: true } info && info.Length == Bytes;
        public bool Available => !damaged && Candidates.Any(HasSize);

        public async Task<string?> FindValidAsync(CancellationToken token)
        {
            foreach (string path in Candidates)
            {
                if (HasSize(path) && await VerifyAsync(path, token).ConfigureAwait(false))
                {
                    damaged = false;
                    return path;
                }
            }
            damaged = true;
            return null;
        }

        public void Publish(string partial)
        {
            System.IO.File.Move(partial, Cache, true);
            damaged = false;
        }

        public async Task<bool> VerifyAsync(string path, CancellationToken token)
        {
            using var file = System.IO.File.OpenRead(path);
            byte[] hash = await SHA256.HashDataAsync(file, token).ConfigureAwait(false);
            return hash.AsSpan().SequenceEqual(Convert.FromHexString(Sha256));
        }
    }

    private IEnumerable<Asset> Files => packs.SelectMany(p => p).DistinctBy(a => a.Sha256);
    internal long MissingBytes => Files.Where(a => !a.Available).Sum(a => a.Bytes);

    private static async Task DownloadAsync(Asset asset, Action<long> report, CancellationToken token)
    {
        string path = asset.Cache;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string partial = path + "." + Guid.NewGuid().ToString("N") + ".part";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        try
        {
            using var response = await Client.GetAsync(asset.File, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            long received = 0;
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buffer = new byte[81920];
                int count;
                while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
                {
                    received += count;
                    if (received > asset.Bytes)
                    {
                        throw new InvalidDataException("语言包大小不符，请重试。");
                    }
                    await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    report(count);
                }
            }
            // 仅发布完整且校验通过的文件。取消或断网后，其他已校验的文件仍能复用。
            if (received != asset.Bytes || !await asset.VerifyAsync(partial, ct).ConfigureAwait(false))
            {
                throw new InvalidDataException("语言包校验失败，请重新下载。");
            }
            ct.ThrowIfCancellationRequested();
            asset.Publish(partial);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("语言包下载超时，请检查网络后重试。");
        }
        catch (HttpRequestException ex)
        {
            string detail = ex.StatusCode is { } code ? $"（HTTP {(int)code}）" : "";
            throw new InvalidOperationException($"语言包下载失败{detail}，请检查网络后重试。", ex);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    private async Task<Dictionary<string, string>> EnsureModelsAsync(bool allowDownload, IProgress<int> progress, CancellationToken token)
    {
        long total = MissingBytes, count = 0;
        int previous = -1;
        void Report(long bytes)
        {
            count += bytes;
            int percent = (int)Math.Min(100, 100 * count / Math.Max(1, total));
            if (percent != previous)
            {
                progress.Report(percent);
                previous = percent;
            }
        }

        var paths = new Dictionary<string, string>();
        foreach (var asset in Files)
        {
            // 多个窗口只互斥同一份文件，下载新语言不会阻塞其他已安装语言的离线翻译。
            var gate = FileLocks[asset.Sha256];
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (await asset.FindValidAsync(token).ConfigureAwait(false) is { } path)
                {
                    paths[asset.Sha256] = path;
                    continue;
                }
                if (!allowDownload)
                {
                    throw new InvalidDataException("语言包缺失或已损坏，请点击「下载并翻译」修复。");
                }
                Report(0);
                await DownloadAsync(asset, Report, token).ConfigureAwait(false);
                paths[asset.Sha256] = asset.Cache;
            }
            finally { gate.Release(); }
        }
        return paths;
    }

    private static string Configuration(Asset[] pack, Dictionary<string, string> paths)
    {
        // 引擎以 YAML 读取路径。配置仅包含已校验的本地模型文件，不写入识别文字。
        string PathFor(string kind)
        {
            string file = paths[pack.Single(a => a.Kind == kind).Sha256];
            return "'" + file.Replace('\\', '/').Replace("'", "''") + "'";
        }
        bool shared = pack.Any(a => a.Kind == "vocab");
        return $"""
            models:
            - {PathFor("model")}
            vocabs:
            - {PathFor(shared ? "vocab" : "srcvocab")}
            - {PathFor(shared ? "vocab" : "trgvocab")}
            shortlist:
            - {PathFor("lex")}
            - false
            beam-size: 1
            normalize: 1.0
            max-length-break: 128
            mini-batch-words: 1024
            workspace: 128
            max-length-factor: 2.0
            skip-cost: true
            cpu-threads: 0
            quiet: true
            quiet-translation: true
            gemm-precision: int8shiftAlphaAll
            """;
    }

    private const string SessionArgument = "--session";
    private const string TranslationFailure = "离线翻译失败，请重试或切换引擎。";
    // 原生模型占用较大，仅为连续校对保留短暂的复用时间。
    private static readonly LocalWorker Worker = new(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(10),
        "本地翻译超时，请缩短原文后重试。", TranslationFailure, reportError: false);

    internal async Task<string> TranslateAsync(string text, bool allowDownload, IProgress<int> progress, CancellationToken token)
    {
        // 每次都校验文件内容。仅当按推理顺序排列的所有模型、词表和路径相同时，才复用已加载的服务。
        var paths = await EnsureModelsAsync(allowDownload, progress, token).ConfigureAwait(false);
        var configurations = packs.Select(pack => Configuration(pack, paths)).ToArray();
        progress.Report(-1);
        // 本地原生推理会占用一至两份模型内存。串行运行，避免不同窗口并发加载大模型。
        await Inference.WaitAsync(token).ConfigureAwait(false);
        var configs = new List<string>();
        try
        {
            return await Worker.RunAsync(string.Join('\0', configurations), Start, Encoding.UTF8.GetBytes(text),
                response => JsonSerializer.Deserialize<string>(response) is { } value && !string.IsNullOrWhiteSpace(value)
                    ? value : throw new InvalidOperationException(TranslationFailure), token).ConfigureAwait(false);
        }
        finally
        {
            Inference.Release();
            foreach (string path in configs) { File.Delete(path); }
        }

        ProcessStartInfo Start()
        {
            // 原生推理崩溃不能连带关闭截图窗口。只在首次加载或切换模型时生成独立进程的临时配置。
            var start = new ProcessStartInfo(AppIdentity.ExecutablePath);
            start.ArgumentList.Add("--translate-local");
            start.ArgumentList.Add(SessionArgument);
            foreach (var configuration in configurations)
            {
                string path = Path.GetTempFileName();
                configs.Add(path);
                File.WriteAllText(path, configuration);
                start.ArgumentList.Add(path);
            }
            return start;
        }
    }

    internal static int RunWorker(string[] configs)
    {
        try
        {
            bool session = configs[0] == SessionArgument;
            if (session) { configs = configs[1..]; }
            using var service = configs.Length == 1 ? new BlockingService(configs[0]) : new BlockingService(configs[0], configs[1]);
            using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            if (!session)
            {
                // 保留原先的单次标准输入入口。
                using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
                output.Write(TranslateLines(service, input.ReadToEnd()));
                return 0;
            }
            using var pipe = new BinaryReader(Console.OpenStandardInput());
            while (true)
            {
                int length;
                try { length = pipe.ReadInt32(); }
                catch (EndOfStreamException) { return 0; }
                byte[] bytes = pipe.ReadBytes(length);
                if (bytes.Length != length) { return 1; }
                string result = TranslateLines(service, Encoding.UTF8.GetString(bytes));
                output.WriteLine(JsonSerializer.Serialize(result));
                output.Flush();
            }
        }
        catch (Exception) { return 1; }
    }

    private static string TranslateLines(BlockingService service, string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var translations = new Dictionary<string, string>();
        // 截图里的标题、表格和段落不能合并为一句。仅在本次请求中复用重复行，不缓存上一次的原文。
        for (int index = 0; index < lines.Length; index++)
        {
            string line = lines[index];
            if (string.IsNullOrWhiteSpace(line)) { continue; }
            if (!translations.TryGetValue(line, out string? translated))
            {
                translated = service.Translate(line);
                if (string.IsNullOrWhiteSpace(translated)) { throw new InvalidDataException(TranslationFailure); }
                translations[line] = translated;
            }
            lines[index] = translated;
        }
        return string.Join(Environment.NewLine, lines);
    }
}
