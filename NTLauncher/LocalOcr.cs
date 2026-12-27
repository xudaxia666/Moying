using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NTLauncher;

internal static partial class LocalOcr
{
    // 现有启动器面向通用 net8.0-windows。系统自带的 Windows PowerShell 5.1 可以直接调用 WinRT；
    // 只传入 PNG 字节，不把截图、文字或文件名拼进命令，也不需要临时图片或网络服务。
    private const string Recognizer = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        $pipe = [System.IO.BinaryReader]::new([Console]::OpenStandardInput())
        function Read-Image([System.IO.MemoryStream]$png) {
            Add-Type -AssemblyName System.Runtime.WindowsRuntime
            $engineType = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
            $decoderType = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
            $softwareBitmap = [Windows.Graphics.Imaging.SoftwareBitmap, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
            $resultType = [Windows.Media.Ocr.OcrResult, Windows.Foundation, ContentType=WindowsRuntime]
            $pixelFormat = [Windows.Graphics.Imaging.BitmapPixelFormat, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
            $alpha = [Windows.Graphics.Imaging.BitmapAlphaMode, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
            $orientation = [Windows.Graphics.Imaging.ExifOrientationMode, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
            $color = [Windows.Graphics.Imaging.ColorManagementMode, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
            $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
                $_.Name -eq 'AsTask' -and $_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and
                $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
            } | Select-Object -First 1
            function Wait-Operation($operation, [Type]$type) {
                $task = $asTask.MakeGenericMethod($type).Invoke($null, @($operation))
                return $task.GetAwaiter().GetResult()
            }
            $languages = @($engineType::AvailableRecognizerLanguages)
            if ($languages.Count -eq 0) { throw '本机没有 Windows OCR 语言包。请在 Windows 语言设置中安装中文或英文的光学字符识别功能。' }
            $language = $languages | Where-Object { $_.LanguageTag -like 'zh-*' } | Select-Object -First 1
            if ($language) { $engine = $engineType::TryCreateFromLanguage($language) }
            if (!$engine) { $engine = $engineType::TryCreateFromUserProfileLanguages() }
            if (!$engine) { $engine = $engineType::TryCreateFromLanguage($languages[0]) }
            if (!$engine) { throw 'Windows 未能初始化本机 OCR 语言包。' }
            $random = [System.IO.WindowsRuntimeStreamExtensions]::AsRandomAccessStream($png)
            $decoder = Wait-Operation ($decoderType::CreateAsync($random)) $decoderType
            $limit = [double]$engineType::MaxImageDimension
            $scale = [Math]::Min(1.0, $limit / [Math]::Max($decoder.PixelWidth, $decoder.PixelHeight))
            $width = [uint32][Math]::Max(1.0, [Math]::Floor($decoder.PixelWidth * $scale))
            $height = [uint32][Math]::Max(1.0, [Math]::Floor($decoder.PixelHeight * $scale))
            function Read-Page($reader, [uint32]$w, [uint32]$h) {
                $transform = [Windows.Graphics.Imaging.BitmapTransform, Windows.Graphics.Imaging, ContentType=WindowsRuntime]::new()
                $transform.ScaledWidth = $w
                $transform.ScaledHeight = $h
                $pixels = Wait-Operation ($decoder.GetSoftwareBitmapAsync($pixelFormat::Bgra8, $alpha::Premultiplied, $transform, $orientation::IgnoreExifOrientation, $color::DoNotColorManage)) $softwareBitmap
                try { return Wait-Operation ($reader.RecognizeAsync($pixels)) $resultType }
                finally { $pixels.Dispose() }
            }
            $result = Read-Page $engine $width $height
            $heights = [Collections.Generic.List[double]]::new()
            $review = [Collections.Generic.List[int]]::new()
            $lineIndex = 0
            $lines = @(foreach ($line in $result.Lines) {
                $words = @(foreach ($word in $line.Words) {
                    $r = $word.BoundingRect
                    @{ Text=$word.Text; X=$r.X; Y=$r.Y; Width=$r.Width; Height=$r.Height }
                })
                # 只复核英文中紧邻的断词和疑似小写 l 的大写 I。中英混排行沿用首轮结果。
                if ($reviewEnglish -and $line.Text -cmatch '^[ -~]+$' -and $line.Text -cmatch '[a-z]{2}') {
                    $suspect = $line.Text -cmatch '[A-Za-z]I[a-z]'
                    for ($i = 1; !$suspect -and $i -lt $words.Count; $i++) {
                        $b = $words[$i]
                        $a = $words[$i-1]
                        $gap = $b.X - $a.X - $a.Width
                        $size = [Math]::Max($a.Height, $b.Height)
                        $suspect = $gap -ge 0 -and $gap -lt $size * 0.2 -and $a.Text -match '[a-z0]$' -and $b.Text -match '^[a-z0]'
                    }
                    if ($suspect) {
                        $review.Add($lineIndex)
                        # 用整行的英文词框估算字号，落单的 m、o 等小写字母会低估实际高度。
                        foreach ($word in $words) {
                            if ($word.Text -match '[a-z]{2}') { $heights.Add($word.Height) }
                        }
                    }
                }
                $lineIndex++
                @{ Text=$line.Text; Words=$words }
            })
            if ($heights.Count -gt 0) {
                try {
                    # 共用解码器和超时，最多复核一次。大字缩至约 17 像素高，优先整倍缩小以减少子像素边缘的干扰。
                    $heights.Sort()
                    $median = $heights[[int][Math]::Floor($heights.Count / 2)]
                    $factor = 1.0
                    if ($median -ge 22) {
                        $divisor = $median / 17.0
                        if ($divisor -ge 2) { $divisor = [Math]::Round($divisor) }
                        # 整图低于 40 像素时容易漏行；小图保留原尺寸。
                        $factor = [Math]::Min(1.0, [Math]::Max(1.0 / $divisor, 40.0 / $height))
                    }
                    $english = $languages | Where-Object { $_.LanguageTag -like 'en-*' } | Select-Object -First 1
                    $reader = $engine
                    if ($english -and $engine.RecognizerLanguage.LanguageTag -notlike 'en-*') {
                        $candidate = $engineType::TryCreateFromLanguage($english)
                        if ($candidate) { $reader = $candidate }
                    }
                    if ($factor -lt 1 -or $reader -ne $engine) {
                        $w = [Math]::Max(1.0, [Math]::Floor($width * $factor))
                        $h = [Math]::Floor($height * $factor)
                        $other = Read-Page $reader $w $h
                        if ($other.Lines.Count -eq $lines.Count) {
                            foreach ($i in $review) {
                                $lines[$i].Review = @(foreach ($word in $other.Lines[$i].Words) {
                                    $r = $word.BoundingRect
                                    @{ Text=$word.Text; Left=$r.X*$width/$w; Right=($r.X+$r.Width)*$width/$w
                                       CenterY=($r.Y + $r.Height / 2)*$height/$h }
                                })
                            }
                        }
                    }
                }
                catch {
                    # 复核失败时仍返回第一次识别的完整结果。
                }
            }
            # 部分纯数字在中文模型下会丢失连续几位。打码和长图提取可复用同一解码器和本机英文语言包补读。
            $numbers = $null
            if ($readNumbers -and $engine.RecognizerLanguage.LanguageTag -notlike 'en-*') {
                try {
                    $english = $languages | Where-Object { $_.LanguageTag -like 'en-*' } | Select-Object -First 1
                    if ($english) {
                        $reader = $engineType::TryCreateFromLanguage($english)
                        $other = Read-Page $reader $width $height
                        $numericLines = @(foreach ($line in $other.Lines) {
                            $words = @(foreach ($word in $line.Words) {
                                if ($word.Text -notmatch '^\+?[0-9][-0-9]*[Xx]?$') { continue }
                                $r = $word.BoundingRect
                                @{ Text=$word.Text; X=$r.X; Y=$r.Y; Width=$r.Width; Height=$r.Height }
                            })
                            if ($words.Count) { @{ Text=''; Words=$words } }
                        })
                        $numbers = @{ Width=$width; Height=$height; Angle=[double]$other.TextAngle; Lines=$numericLines }
                    }
                }
                catch { $numbers = $null }
            }
            [Console]::WriteLine((ConvertTo-Json -Compress -Depth 6 -InputObject @{
                Width=$width; Height=$height; Angle=[double]$result.TextAngle; Lines=$lines; Numbers=$numbers
            }))
        }
        while ($true) {
            try { $length = $pipe.ReadInt32() }
            catch [System.IO.EndOfStreamException] { break }
            try {
                $bytes = $pipe.ReadBytes($length)
                if ($bytes.Length -ne $length) { throw '截图数据未接收完整。' }
                $png = [System.IO.MemoryStream]::new($bytes, $false)
                # 每次调用都有独立作用域，不保留上次的图片、词框和复核结果。
                Read-Image $png
                [Console]::Out.Flush()
            }
            catch {
                [Console]::Error.WriteLine($_.Exception.GetBaseException().Message)
                exit 1
            }
            finally {
                if ($png) { $png.Dispose(); $png = $null }
                if ($bytes) { [Array]::Clear($bytes, 0, $bytes.Length); $bytes = $null }
            }
        }
        """;

    public static async Task<string> RecognizeAsync(Bitmap image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        string text;
        if (NeedsTiles(image.Size))
        {
            var lines = await ReadLongAsync(image, true, cancellationToken).ConfigureAwait(false);
            text = string.Join(Environment.NewLine, lines.Select(line => line.Text)).Trim();
        }
        else
        {
            var geometry = await RunAsync(image, cancellationToken, reviewEnglish: true).ConfigureAwait(false);
            text = string.Join(Environment.NewLine, geometry.Lines.Select(LineText)).Trim();
        }
        if (text.Length == 0)
        {
            throw new InvalidOperationException("选区中没有识别到文字。请重新框选清晰的文字区域。");
        }
        // 中文模型会在汉字和全角标点间插入分词空格。只整理展示文本，隐私打码继续使用原始词框。
        return Regex.Replace(text, @"(?<=[\u3400-\u9FFF，。！？、；：]) +(?=[\u3400-\u9FFF，。！？、；：])", "");
    }

    private static string LineText(LineData line)
    {
        var words = line.Words;
        if (words.Length == 0 || line.Text != string.Join(" ", words.Select(w => w.Text))) { return line.Text; }
        int reviewIndex = 0;
        var text = new StringBuilder();
        for (int i = 0; i < words.Length; i++)
        {
            if (i > 0 && !SingleLetterSplit(words[i - 1], words[i])) { text.Append(' '); }
            text.Append(ReviewedWord(line, ref i, ref reviewIndex));
        }
        return text.ToString();
    }

    // 保留单次识别时合并落单字母的规则，正常词距、不同栏位和独立的 a / I 不合并。
    private static bool SingleLetterSplit(WordData a, WordData b)
    {
        float gap = b.X - a.X - a.Width;
        return (a.Text.Length == 1 || b.Text.Length == 1) && a.Text.Length > 0 && b.Text.Length > 0 &&
            a.Text is not ("a" or "A" or "I") && b.Text is not ("a" or "A" or "I") &&
            char.IsAsciiLetter(a.Text[^1]) && char.IsAsciiLetter(b.Text[0]) &&
            gap >= 0 && gap < Math.Max(a.Height, b.Height) * .23f;
    }

    private static string ReviewedWord(LineData line, ref int index, ref int cursor)
    {
        var words = line.Words;
        var first = words[index];
        if (line.Review is not { Length: > 0 } review) { return first.Text; }

        // 只采纳首尾词框都对得上的单词。复核可能漏词或多断词，不能用整行覆盖首轮结果。
        float tolerance = first.Height * .2f;
        while (cursor < review.Length && review[cursor].Left < first.X - tolerance) { cursor++; }
        if (cursor == review.Length || review[cursor].Left > first.X + tolerance) { return first.Text; }
        var candidate = review[cursor];
        if (Math.Abs(candidate.CenterY - first.Y - first.Height / 2) > first.Height * .5f ||
            candidate.Text == first.Text || candidate.Text.Length < first.Text.Length ||
            !Regex.IsMatch(candidate.Text, @"\A[A-Z]?[a-z]{3,}[.,!?]?\z")) { return first.Text; }

        int end = index;
        var joined = new StringBuilder(first.Text);
        while (joined.Length < candidate.Text.Length && end + 1 < words.Length)
        {
            var a = words[end];
            var b = words[++end];
            float gap = b.X - a.X - a.Width;
            if (a.Text is "a" or "A" or "I" || b.Text is "a" or "A" or "I" ||
                gap < 0 || gap >= Math.Max(a.Height, b.Height) * .2f) { return first.Text; }
            joined.Append(b.Text);
        }
        if (Math.Abs(candidate.Right - words[end].X - words[end].Width) > tolerance) { return first.Text; }

        // 形近字符仅用于比较两次结果。完整编号中的数字不参与纠正，只核对断词内部的 o。
        string key = Regex.Replace(joined.ToString(), @"(?<=[A-Za-z])I(?=[a-z])", "l");
        if (end > index) { key = Regex.Replace(key, @"(?<=[a-z])[0O](?=[a-z])", "o"); }
        if (key != candidate.Text) { return first.Text; }
        index = end;
        return candidate.Text;
    }

    internal sealed record Word(string Text, Rectangle Bounds);
    private sealed record WordData(string Text, float X, float Y, float Width, float Height);
    private sealed record ReviewWord(string Text, float Left, float Right, float CenterY);
    private sealed record LineData(string Text, WordData[] Words, ReviewWord[]? Review);
    private sealed record Geometry(int Width, int Height, double Angle, LineData[] Lines, Geometry? Numbers);

    internal static async Task<IReadOnlyList<Word[]>> RecognizeWordsAsync(Bitmap image, CancellationToken token)
    {
        Size original = image.Size;
        if (NeedsTiles(original))
        {
            var lines = await ReadLongAsync(image, false, token).ConfigureAwait(false);
            return lines.Select(line => line.Words).ToArray();
        }
        var geometry = await RunAsync(image, token, reviewEnglish: false).ConfigureAwait(false);
        return MapWords(geometry, original);
    }

    internal static async Task<(Word[][] Primary, Word[][] Numbers)> RecognizeForMasksAsync(Bitmap image, bool readNumbers, CancellationToken token)
    {
        var geometry = await RunAsync(image, token, reviewEnglish: false, readNumbers).ConfigureAwait(false);
        return (MapWords(geometry, image.Size), geometry.Numbers is { } numbers && double.IsFinite(numbers.Angle)
            ? MapWords(numbers, image.Size) : []);
    }

    private static Word[][] MapWords(Geometry geometry, Size original)
    {
        // WinRT 词框以转正后的图像为基准。先绕 OCR 图中心顺时针还原，再映射回选区的原始像素。
        double angle = geometry.Angle * Math.PI / 180, cos = Math.Cos(angle), sin = Math.Sin(angle);
        double cx = geometry.Width / 2d, cy = geometry.Height / 2d;
        double scaleX = original.Width / (double)geometry.Width, scaleY = original.Height / (double)geometry.Height;
        Rectangle Map(WordData word)
        {
            double xMin = double.PositiveInfinity, yMin = double.PositiveInfinity;
            double xMax = double.NegativeInfinity, yMax = double.NegativeInfinity;
            foreach (var x in new[] { word.X, word.X + word.Width })
            {
                foreach (var y in new[] { word.Y, word.Y + word.Height })
                {
                    double rx = (cx + (x - cx) * cos - (y - cy) * sin) * scaleX;
                    double ry = (cy + (x - cx) * sin + (y - cy) * cos) * scaleY;
                    xMin = Math.Min(xMin, rx);
                    yMin = Math.Min(yMin, ry);
                    xMax = Math.Max(xMax, rx);
                    yMax = Math.Max(yMax, ry);
                }
            }
            return Rectangle.Intersect(new Rectangle(Point.Empty, original), Rectangle.FromLTRB(
                (int)Math.Floor(xMin), (int)Math.Floor(yMin), (int)Math.Ceiling(xMax), (int)Math.Ceiling(yMax)));
        }
        return geometry.Lines.Select(line => line.Words
            .Where(w => !string.IsNullOrWhiteSpace(w.Text) && w.Width > 0 && w.Height > 0)
            .Select(w => new Word(w.Text, Map(w))).Where(w => w.Bounds.Width > 0 && w.Bounds.Height > 0)
            .ToArray()).ToArray();
    }

    private static readonly LocalWorker Worker = new(TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(30),
        "本地文字识别超时，请缩小选区后重试。", "Windows 本地文字识别失败。", reportError: true);

    private static async Task<Geometry> RunAsync(Bitmap image, CancellationToken cancellationToken, bool reviewEnglish, bool readNumbers = false)
    {
        ArgumentNullException.ThrowIfNull(image);
        using var png = await Task.Run(() => Encode(image), cancellationToken).ConfigureAwait(false);
        // 仅传固定模式标记，整段隐私预览保留原始词框，英文断词复核仍仅用于提取文字。
        string mode = reviewEnglish ? "$reviewEnglish = $true\n" : "$reviewEnglish = $false\n";
        if (readNumbers) { mode += "$readNumbers = $true\n"; }
        ProcessStartInfo Start()
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));
            foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", mode + Recognizer })
            {
                start.ArgumentList.Add(argument);
            }
            return start;
        }
        return await Worker.RunAsync(mode, Start, png.GetBuffer().AsMemory(0, (int)png.Length), text =>
        {
            var geometry = JsonSerializer.Deserialize<Geometry>(text);
            if (geometry is not { Width: > 0, Height: > 0, Lines: not null } || !double.IsFinite(geometry.Angle))
            {
                throw new InvalidDataException("Windows OCR 未提供有效的文字位置。");
            }
            return geometry;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static MemoryStream Encode(Bitmap image)
    {
        // 限制单次编码与管道传输的像素量，同时保持比例；各系统 OCR 的单边上限在解码时再校验。
        const double maxPixels = 16_000_000;
        double scale = Math.Min(1.0, Math.Min(8192.0 / Math.Max(image.Width, image.Height),
            Math.Sqrt(maxPixels / ((double)image.Width * image.Height))));
        int width = Math.Max(1, (int)(image.Width * scale));
        int height = Math.Max(1, (int)(image.Height * scale));
        using var normalized = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(normalized))
        {
            graphics.Clear(Color.White);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(image, new Rectangle(0, 0, width, height));
        }
        var png = new MemoryStream();
        try
        {
            normalized.Save(png, ImageFormat.Png);
            png.Position = 0;
            return png;
        }
        catch
        {
            png.Dispose();
            throw;
        }
    }
}
