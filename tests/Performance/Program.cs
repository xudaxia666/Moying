using System.Diagnostics;
using System.Drawing.Imaging;
using System.Reflection;
using System.Security.Cryptography;

// 同一程序分别加载优化前后的发布目录。只使用仓库样图和已安装的模型，不截屏、不改剪贴板、不下载模型。
internal static partial class Program
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static Assembly app = null!;
    private static Type Kind(string name) => app.GetType("NTLauncher." + name, true)!;
    private static MethodInfo Method(Type type, string name) => type.GetMethod(name, All)!;
    private static double Median(List<double> values)
    {
        values.Sort();
        return (values[(values.Count - 1) / 2] + values[values.Count / 2]) / 2;
    }
    private static double Elapsed(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes))[..16];
    private static string Digest(Bitmap image)
    {
        using var buffer = new MemoryStream();
        image.Save(buffer, ImageFormat.Png);
        return Digest(buffer.ToArray());
    }

    [STAThread]
    private static void Main(string[] args)
    {
        var path = Path.GetFullPath(args[0]);
        AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", path);
        app = Assembly.LoadFrom(Path.Combine(path, "Moying.dll"));
        Console.WriteLine($".NET {Environment.Version}  {Digest(File.ReadAllBytes(app.Location))}");
        if (args.Contains("--check"))
        {
            CheckGestures();
            CheckOutput();
            if (args.Contains("--ocr")) { CheckOcr(); }
            if (args.Contains("--translate")) { CheckTranslation(); }
            if (args.Contains("--idle")) { CheckIdle(args); }
            return;
        }
        using var tile = new Bitmap("docs/images/launcher-home.png");
        using var texture = new TextureBrush(tile);
        foreach (int width in new[] { 1920, 3840 })
        {
            using var desktop = new Bitmap(width, width * 9 / 16, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(desktop))
            {
                g.Clear(Color.White);
                g.FillRectangle(texture, 0, 0, desktop.Width, desktop.Height);
            }
            MeasureCanvas(desktop);
            MeasureSave(desktop);
        }
        if (args.Contains("--long"))
        {
            using var page = new Bitmap(1440, 12000);
            using (var g = Graphics.FromImage(page))
            {
                g.Clear(Color.White);
                g.FillRectangle(texture, 0, 0, page.Width, page.Height);
            }
            MeasureSave(page);
        }
        if (args.Contains("--ocr"))
        {
            using var sample = new Bitmap("tests/fixtures/english-200.png");
            var read = Method(Kind("LocalOcr"), "RecognizeAsync");
            MeasureText("OCR", () => (Task<string>)read.Invoke(null, [sample, CancellationToken.None])!,
                "The meeting starts at nine tomorrow.");
        }
        if (args.Contains("--translate"))
        {
            foreach (var (from, to, text) in new[] { ("en", "zh-Hans", "The meeting starts at nine tomorrow."),
                                                     ("zh-Hans", "en", "明天上午九点开会。") })
            {
                var type = Kind("LocalTranslation");
                var route = Activator.CreateInstance(type, All, null, [from, to], null)!;
                var translate = Method(type, "TranslateAsync");
                var progress = new Progress<int>();
                MeasureText(from + "-" + to, () => (Task<string>)translate.Invoke(route,
                    [text, false, progress, CancellationToken.None])!);
            }
        }
    }

    private static void MeasureText(string title, Func<Task<string>> read, string? expected = null)
    {
        List<double> times = [];
        for (int i = 0; i < 8; i++)
        {
            long start = Stopwatch.GetTimestamp();
            string output = read().GetAwaiter().GetResult();
            times.Add(Elapsed(start));
            expected ??= output;
            if (string.IsNullOrWhiteSpace(output) || output != expected) { throw new Exception(title + " 输出不一致"); }
        }
        Console.WriteLine($"{title} first {times[0]:F2} ms, warm x7 {Median(times[1..]):F2} ms, output {expected}");
    }

    private static void MeasureCanvas(Bitmap desktop)
    {
        var type = Kind("ScreenshotCanvas");
        var settings = Activator.CreateInstance(Kind("ScreenshotSettings"));
        var ctor = type.GetConstructors().Single();
        var bounds = new Rectangle(Point.Empty, desktop.Size);
        List<double> create = [], resize = [], memory = [];
        using var proc = Process.GetCurrentProcess();
        long Bytes() { proc.Refresh(); return proc.PrivateMemorySize64; }
        for (int i = 0; i < 8; i++)
        {
            var before = Bytes();
            long start = Stopwatch.GetTimestamp();
            using var crop = desktop.Clone(bounds, PixelFormat.Format32bppArgb);
            using var canvas = (Control)ctor.Invoke([crop, settings]);
            canvas.Size = desktop.Size;
            create.Add(Elapsed(start));
            memory.Add((Bytes() - before) / 1048576d);
            start = Stopwatch.GetTimestamp();
            Method(type, "Reframe").Invoke(canvas, [crop, Point.Empty, false]);
            resize.Add(Elapsed(start));
        }
        Console.WriteLine($"{desktop.Width} crop+canvas {Median(create[1..]):F2} ms, reframe {Median(resize[1..]):F2} ms, private delta {Median(memory[1..]):F1} MiB");
        using var source = desktop.Clone(bounds, PixelFormat.Format32bppArgb);
        using var control = (Control)ctor.Invoke([source, settings]);
        control.Size = desktop.Size;
        _ = control.Handle;
        var paint = Method(type, "OnPaint");
        var move = Method(type, "OnMouseMove");
        var tool = Enum.Parse(Kind("ScreenshotTool"), "Pen");
        type.GetProperty("Tool")!.SetValue(control, tool);
        var stroke = Activator.CreateInstance(Kind("ScreenshotCanvas+Stroke"), All, null,
            [tool, new Point(200, 250), Color.Red, 2, 18], null)!;
        type.GetField("gesture", All)!.SetValue(control, stroke);
        using var target = new Bitmap(desktop.Width, desktop.Height, PixelFormat.Format32bppPArgb);
        void Paint(Rectangle clip)
        {
            using var g = Graphics.FromImage(target);
            g.SetClip(clip);
            using var e = new PaintEventArgs(g, clip);
            paint.Invoke(control, [e]);
        }
        Rectangle dirty = default;
        control.Invalidated += (_, e) => dirty = dirty.IsEmpty ? e.InvalidRect : Rectangle.Union(dirty, e.InvalidRect);
        List<double> draws = [];
        for (int i = 1; i <= 520; i++)
        {
            dirty = default;
            var e = new MouseEventArgs(MouseButtons.Left, 0, 200 + i, 250 + (int)(40 * Math.Sin(i / 22d)), 0);
            long start = Stopwatch.GetTimestamp();
            move.Invoke(control, [e]);
            if (i == 500) { Paint(bounds); }
            if (i <= 500) { continue; }
            if (dirty.IsEmpty) { throw new Exception("画笔没有刷新"); }
            Paint(dirty);
            draws.Add(Elapsed(start));
        }
        var preview = Digest(target);
        Paint(bounds);
        if (Digest(target) != preview) { throw new Exception("局部刷新残影"); }
        using var committed = (Bitmap)Method(type, "RenderImage").Invoke(control, null)!;
        Method(type, "Undo").Invoke(control, null);
        using var restored = (Bitmap)Method(type, "RenderImage").Invoke(control, null)!;
        if (Digest(restored) != Digest(source)) { throw new Exception("撤销没有还原原图"); }
        Console.WriteLine($"{desktop.Width} pen x20 {Median(draws):F2} ms, preview {preview}, committed {Digest(committed)}");
    }

    private static void MeasureSave(Bitmap image)
    {
        var type = Kind("ImageFinish");
        var save = type.GetMethod("SavePngAsync", All) ?? Method(type, "SavePng");
        var encode = type.GetMethod("EncodePngAsync", All);
        var file = Path.Combine(Path.GetTempPath(), $"moying-perf-{Guid.NewGuid():N}.png");
        List<double> blocked = [], total = [], copyBlocked = [], copyTotal = [];
        try
        {
            for (int i = 0; i < 6; i++)
            {
                long start = Stopwatch.GetTimestamp();
                var task = save.Invoke(null, [image, file]) as Task;
                blocked.Add(Elapsed(start));
                task?.GetAwaiter().GetResult();
                total.Add(Elapsed(start));
                using var png = new MemoryStream();
                start = Stopwatch.GetTimestamp();
                // 老版本在 UI 线程直接调用 Image.Save，新版本只计准备数据，不触碰实际剪贴板。
                if (encode == null) { image.Save(png, ImageFormat.Png); task = null; }
                else { task = (Task)encode.Invoke(null, [image, png])!; }
                copyBlocked.Add(Elapsed(start));
                task?.GetAwaiter().GetResult();
                copyTotal.Add(Elapsed(start));
                if (Digest(png.ToArray()) != Digest(File.ReadAllBytes(file))) { throw new Exception("复制数据与文件不一致"); }
            }
            var digest = Digest(File.ReadAllBytes(file));
            if (digest != Digest(image)) { throw new Exception("保存图片发生变化"); }
            Console.WriteLine($"{image.Width} PNG caller {Median(blocked[1..]):F2} ms, total {Median(total[1..]):F2} ms, output {digest}");
            Console.WriteLine($"{image.Width} copy encode caller {Median(copyBlocked[1..]):F2} ms, total {Median(copyTotal[1..]):F2} ms");
        }
        finally { File.Delete(file); }
    }
}
