using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NTLauncher;

internal static class LocalOcr
{
    // 现有启动器面向通用 net8.0-windows。系统自带的 Windows PowerShell 5.1 可以直接调用 WinRT；
    // 只传入 PNG 字节，不把截图、文字或文件名拼进命令，也不需要临时图片或网络服务。
    private const string Recognizer = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        try {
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
            $png = New-Object System.IO.MemoryStream
            [Console]::OpenStandardInput().CopyTo($png)
            $png.Position = 0
            $random = [System.IO.WindowsRuntimeStreamExtensions]::AsRandomAccessStream($png)
            $decoder = Wait-Operation ($decoderType::CreateAsync($random)) $decoderType
            $limit = [double]$engineType::MaxImageDimension
            $scale = [Math]::Min(1.0, $limit / [Math]::Max($decoder.PixelWidth, $decoder.PixelHeight))
            $transform = [Windows.Graphics.Imaging.BitmapTransform, Windows.Graphics.Imaging, ContentType=WindowsRuntime]::new()
            $transform.ScaledWidth = [uint32][Math]::Max(1.0, [Math]::Floor($decoder.PixelWidth * $scale))
            $transform.ScaledHeight = [uint32][Math]::Max(1.0, [Math]::Floor($decoder.PixelHeight * $scale))
            $pixels = Wait-Operation ($decoder.GetSoftwareBitmapAsync($pixelFormat::Bgra8, $alpha::Premultiplied, $transform, $orientation::IgnoreExifOrientation, $color::DoNotColorManage)) $softwareBitmap
            $result = Wait-Operation ($engine.RecognizeAsync($pixels)) $resultType
            $lines = @(foreach ($line in $result.Lines) {
                $words = @(foreach ($word in $line.Words) {
                    $r = $word.BoundingRect
                    @{ Text=$word.Text; X=$r.X; Y=$r.Y; Width=$r.Width; Height=$r.Height }
                })
                @{ Text=$line.Text; Words=$words }
            })
            [Console]::WriteLine((ConvertTo-Json -Compress -Depth 5 -InputObject @{
                Width=$pixels.PixelWidth; Height=$pixels.PixelHeight; Angle=[double]$result.TextAngle; Lines=$lines
            }))
        }
        catch {
            [Console]::Error.WriteLine($_.Exception.GetBaseException().Message)
            exit 1
        }
        """;

    public static async Task<string> RecognizeAsync(Bitmap image, CancellationToken cancellationToken = default)
    {
        var geometry = await RunAsync(image, cancellationToken).ConfigureAwait(false);
        string text = string.Join(Environment.NewLine, geometry.Lines.Select(LineText)).Trim();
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
        if (words.Length < 2 || line.Text != string.Join(" ", words.Select(w => w.Text))) { return line.Text; }
        var text = new StringBuilder(words[0].Text);
        for (int i = 1; i < words.Length; i++)
        {
            var a = words[i - 1];
            var b = words[i];
            // 仅合并单个英文字母被切出的窄缝。正常词距、不同栏位和原本没有空格的行保持不变。
            float gap = b.X - a.X - a.Width;
            bool split = (a.Text.Length == 1 || b.Text.Length == 1) && a.Text.Length > 0 && b.Text.Length > 0 &&
                a.Text is not ("a" or "A" or "I") && b.Text is not ("a" or "A" or "I") &&
                char.IsAsciiLetter(a.Text[^1]) && char.IsAsciiLetter(b.Text[0]) &&
                gap >= 0 && gap < Math.Max(a.Height, b.Height) * .23f;
            if (!split) { text.Append(' '); }
            text.Append(b.Text);
        }
        return text.ToString();
    }

    internal sealed record Word(string Text, Rectangle Bounds);
    private sealed record WordData(string Text, float X, float Y, float Width, float Height);
    private sealed record LineData(string Text, WordData[] Words);
    private sealed record Geometry(int Width, int Height, double Angle, LineData[] Lines);

    internal static async Task<IReadOnlyList<Word[]>> RecognizeWordsAsync(Bitmap image, CancellationToken token)
    {
        Size original = image.Size;
        var geometry = await RunAsync(image, token).ConfigureAwait(false);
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

    private static async Task<Geometry> RunAsync(Bitmap image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        using var png = await Task.Run(() => Encode(image), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", Recognizer })
        {
            start.ArgumentList.Add(argument);
        }
        using var worker = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Windows 本地文字识别。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        // 匿名管道写入也可能被尚未读取 stdin 的子进程阻塞，取消时主动终止本次工作进程。
        using var stop = deadline.Token.Register(() => Stop(worker));
        var output = worker.StandardOutput.ReadToEndAsync();
        var error = worker.StandardError.ReadToEndAsync();
        try
        {
            try
            {
                await png.CopyToAsync(worker.StandardInput.BaseStream, deadline.Token).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // 语言包或系统组件初始化失败时，子进程可能先关闭输入管道。保留它的具体错误。
            }
            finally
            {
                try
                {
                    worker.StandardInput.Close();
                }
                catch (IOException) when (worker.HasExited) { }
            }
            await worker.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            var text = (await output.ConfigureAwait(false)).Trim();
            var detail = (await error.ConfigureAwait(false)).Trim();
            if (worker.ExitCode != 0)
            {
                throw new InvalidOperationException(string.IsNullOrEmpty(detail) ? "Windows 本地文字识别失败。" : detail);
            }
            var geometry = JsonSerializer.Deserialize<Geometry>(text);
            if (geometry is not { Width: > 0, Height: > 0, Lines: not null } || !double.IsFinite(geometry.Angle))
            {
                throw new InvalidDataException("Windows OCR 未提供有效的文字位置。");
            }
            return geometry;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("本地文字识别超时，请缩小选区后重试。");
        }
        finally
        {
            Stop(worker);
            await worker.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(output, error).ConfigureAwait(false);
        }
    }

    private static void Stop(Process worker)
    {
        if (worker.HasExited)
        {
            return;
        }
        try
        {
            worker.Kill();
        }
        catch (InvalidOperationException) when (worker.HasExited) { }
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
