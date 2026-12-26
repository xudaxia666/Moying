using System.Diagnostics;
using System.Drawing.Imaging;

internal static partial class Program
{
    private static void CheckGestures()
    {
        using var source = new Bitmap(640, 400, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(source)) { g.Clear(Color.LightYellow); }
        var type = Kind("ScreenshotCanvas");
        var ctor = type.GetConstructors().Single();
        var paint = Method(type, "OnPaint");
        var move = Method(type, "OnMouseMove");
        foreach (string name in new[] { "Pen", "Highlight", "Arrow", "Rectangle", "Ellipse", "Brush", "Box" })
        foreach (var size in new[] { source.Size, new Size(297, 195), new Size(875, 612) })
        {
            bool mosaic = name is "Brush" or "Box";
            var tool = Enum.Parse(Kind("ScreenshotTool"), mosaic ? "Mosaic" : name);
            using var control = (Control)ctor.Invoke([source, Activator.CreateInstance(Kind("ScreenshotSettings"))]);
            control.Size = size;
            _ = control.Handle;
            type.GetProperty("Tool")!.SetValue(control, tool);
            var start = (Rectangle)Method(type, "ImagePixel").Invoke(control, [new Point(120, 95)])!;
            using var texture = (TextureBrush)Method(type, "CreateMosaicTexture").Invoke(null, null)!;
            var mark = mosaic ? Activator.CreateInstance(Kind("ScreenshotCanvas+MosaicStroke"), All, null,
                [start, Enum.Parse(Kind("MosaicMode"), name == "Box" ? "Rectangle" : "Brush"), 25, texture], null)
                : Activator.CreateInstance(Kind("ScreenshotCanvas+Stroke"), All, null,
                    [tool, start.Location, Color.Red, 6, 18], null);
            type.GetField("gesture", All)!.SetValue(control, mark);
            using var preview = new Bitmap(size.Width, size.Height);
            using var reference = new Bitmap(size.Width, size.Height);
            void Draw(Bitmap surface, Rectangle clip)
            {
                using var g = Graphics.FromImage(surface);
                g.SetClip(clip);
                // WinForms 先用控件底色擦除本次更新区域，再调用 OnPaint。
                using var background = new SolidBrush(control.BackColor);
                g.FillRectangle(background, clip);
                using var args = new PaintEventArgs(g, clip);
                paint.Invoke(control, [args]);
            }
            Rectangle dirty = default;
            control.Invalidated += (_, e) => dirty = dirty.IsEmpty ? e.InvalidRect : Rectangle.Union(dirty, e.InvalidRect);
            Draw(preview, control.ClientRectangle);
            foreach (var p in new Point[] { new(210, 150), new(150, 120), new(45, 90), new(20, 10), new(132, 101) })
            {
                dirty = default;
                move.Invoke(control, [new MouseEventArgs(MouseButtons.Left, 0, p.X, p.Y, 0)]);
                if (!dirty.IsEmpty) { Draw(preview, dirty); }
                Draw(reference, control.ClientRectangle);
                if (Digest(preview) != Digest(reference))
                {
                    var differences = (from y in Enumerable.Range(0, size.Height) from x in Enumerable.Range(0, size.Width)
                                       where preview.GetPixel(x, y) != reference.GetPixel(x, y) select new Point(x, y)).ToArray();
                    throw new Exception($"残影 {name} {size} {p} {dirty} 差异 {differences.Length} {differences.First()}..{differences.Last()}");
                }
            }
            using var image = (Bitmap)Method(type, "RenderImage").Invoke(control, null)!;
            Method(type, "Reframe").Invoke(control, [source, Point.Empty, false]);
            using var again = (Bitmap)Method(type, "RenderImage").Invoke(control, null)!;
            if (Digest(again) != Digest(image) || Digest(source) == Digest(image)) { throw new Exception("标注重放错误 " + name); }
        }
        Console.WriteLine("通过 七种笔迹，原尺寸、放大、缩小预览和选区重放");
    }

    private static void CheckOutput()
    {
        var finish = Kind("ImageFinish");
        var export = Method(finish, "ExportAsync");
        using (var bitmap = new Bitmap(64, 64))
        using (var png = new MemoryStream())
        {
            bitmap.SetPixel(1, 1, Color.FromArgb(128, 128, 64, 32));
            ((Task)Method(finish, "EncodePngAsync").Invoke(null, [bitmap, png])!).GetAwaiter().GetResult();
            var data = (DataObject)Method(finish, "ImageData").Invoke(null, [bitmap, png])!;
            if (!data.ContainsImage() || !data.TryGetData("PNG", false, out MemoryStream? encoded) || encoded.Position != 0)
            {
                throw new Exception("剪贴板图像格式不完整");
            }
            using var decoded = new Bitmap(encoded);
            if (decoded.GetPixel(1, 1) != bitmap.GetPixel(1, 1)) { throw new Exception("透明像素丢失"); }
        }
        int ui = Environment.CurrentManagedThreadId;
        using var first = new Form();
        using var second = new Form();
        _ = first.Handle;
        _ = second.Handle;
        List<int> order = [];
        Task<bool> Submit(Form owner, Task encode, int id)
        {
            Action write = () =>
            {
                if (Environment.CurrentManagedThreadId != ui) { throw new Exception("写回未回到 UI 线程"); }
                order.Add(id);
            };
            object?[] inputs = [owner, (Func<Task>)(() => encode), write];
            return (Task<bool>)export.Invoke(null, export.GetParameters().Length == 3 ? inputs : [.. inputs, null])!;
        }
        static bool Wait(Task<bool> job)
        {
            long start = Stopwatch.GetTimestamp();
            while (!job.IsCompleted && Elapsed(start) < 5000) { Application.DoEvents(); Thread.Sleep(1); }
            if (!job.IsCompleted) { throw new TimeoutException(); }
            return job.GetAwaiter().GetResult();
        }
        // 用回调代替真实剪贴板，不覆盖用户当前内容。
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = Submit(first, slow.Task, 1);
        if (Wait(Submit(first, Task.CompletedTask, 0))) { throw new Exception("同窗口重复输出"); }
        var b = Submit(second, Task.CompletedTask, 2);
        if (b.IsCompleted) { throw new Exception("提前写入剪贴板"); }
        slow.SetResult();
        if (!Wait(a) || !Wait(b) || !order.SequenceEqual([1, 2])) { throw new Exception("写回乱序"); }
        var closing = new TaskCompletionSource();
        var late = Submit(first, closing.Task, 3);
        first.Dispose();
        closing.SetResult();
        if (Wait(late) || order.Count != 2) { throw new Exception("关闭后仍写回"); }
        try { Wait(Submit(second, Task.FromException(new IOException("模拟失败")), 4)); }
        catch (IOException) { }
        if (!second.Enabled || !Wait(Submit(second, Task.CompletedTask, 5)) || !order.SequenceEqual([1, 2, 5]))
        {
            throw new Exception("失败后未恢复");
        }
        var file = Path.Combine(Path.GetTempPath(), $"moying-conflict-{Guid.NewGuid():N}.png");
        try
        {
            using var image = new Bitmap(3840, 2160);
            File.WriteAllText(file, "A");
            var save = (Task)Method(finish, "SavePngAsync").Invoke(null, [image, file])!;
            File.WriteAllText(file, "external");
            try { save.GetAwaiter().GetResult(); throw new Exception("未拦截文件变化"); }
            catch (IOException) when (File.ReadAllText(file) == "external") { }
        }
        finally { File.Delete(file); }
        Console.WriteLine("通过 重复点击、交错完成、关窗、编码失败重试、保存冲突");
    }

    private static void CheckOcr()
    {
        using var sample = new Bitmap("tests/fixtures/english-200.png");
        using var other = new Bitmap(690, 95);
        using (var graphics = Graphics.FromImage(other))
        using (var font = new Font("Arial", 30, GraphicsUnit.Pixel))
        {
            graphics.Clear(Color.White);
            graphics.DrawString("Please confirm your email address.", font, Brushes.Black, 10, 20);
        }
        var method = Method(Kind("LocalOcr"), "RecognizeAsync");
        Task<string> Read(Bitmap image, CancellationToken token = default) => (Task<string>)method.Invoke(null, [image, token])!;
        using var cancel = new CancellationTokenSource(100);
        try { Read(sample, cancel.Token).GetAwaiter().GetResult(); throw new Exception("取消无效"); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        var output = Task.WhenAll(Read(sample), Read(other)).GetAwaiter().GetResult();
        if (output[0] != "The meeting starts at nine tomorrow." || output[1] != "Please confirm your email address." ||
            Read(sample).GetAwaiter().GetResult() != output[0]) { throw new Exception("并发 OCR 错位"); }
        Console.WriteLine("通过 OCR 取消恢复、双窗口并发及进程复用");
    }

    private static void CheckTranslation()
    {
        var type = Kind("LocalTranslation");
        var progress = new Progress<int>();
        string Translate(string text, bool reverse = false)
        {
            var route = Activator.CreateInstance(type, All, null, reverse ? ["zh-Hans", "en"] : ["en", "zh-Hans"], null)!;
            return ((Task<string>)Method(type, "TranslateAsync").Invoke(route, [text, false, progress, CancellationToken.None])!)
                .GetAwaiter().GetResult();
        }
        const string input = "The meeting starts at nine tomorrow.";
        var line = Translate(input);
        var multi = Translate($"{input}\n\n{input}");
        var other = Translate("Please confirm your email address.");
        if (multi != $"{line}\r\n\r\n{line}" || other == line || Translate("明天上午九点开会。", true) == line ||
            Translate(input) != line) { throw new Exception("离线翻译内容或模型不一致"); }
        Console.WriteLine("通过 翻译多行、空行、不同原文、双向切换和切回");
    }

    private static void CheckIdle(string[] args)
    {
        foreach (string name in new[] { "LocalTranslation", "LocalOcr" })
        {
            if (!args.Contains(name == "LocalOcr" ? "--ocr" : "--translate")) { continue; }
            var cache = Kind(name).GetField("Worker", All)!.GetValue(null)!;
            var idle = cache.GetType().GetField("idle", All)!.GetValue(cache)!;
            var session = idle.GetType().GetProperty("Session", All)!.GetValue(idle)!;
            var proc = (Process)session.GetType().GetProperty("Process", All)!.GetValue(session)!;
            using var child = Process.GetProcessById(proc.Id);
            Console.WriteLine($"{name} idle private {child.PrivateMemorySize64 / 1048576d:F1} MiB, working set {child.WorkingSet64 / 1048576d:F1} MiB");
            if (!child.WaitForExit(name == "LocalTranslation" ? 15000 : 35000)) { throw new Exception(name + " 未按时释放"); }
            Console.WriteLine($"通过 {name} 空闲释放");
        }
    }
}
