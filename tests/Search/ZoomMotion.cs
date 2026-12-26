using System.Diagnostics;
using System.Runtime.InteropServices;
using NTLauncher;

internal static partial class Program
{
    [DllImport("user32.dll")]
    private static extern uint MsgWaitForMultipleObjectsEx(uint count, nint handles, uint timeout, uint mask, uint flags);

    private static void ZoomMotion()
    {
        VerifyZoomRaster();
        using var stream = typeof(Form1).Assembly.GetManifestResourceStream("NTLauncher.Resources.InkHome.png")!;
        using var source = new Bitmap(stream);
        var area = Screen.FromPoint(Control.MousePosition).WorkingArea;
        var size = new Size(880, 432);
        var initial = new Rectangle(new Point(area.Left + (area.Width - size.Width) / 2, area.Top + (area.Height - size.Height) / 2), size);
        using var window = new PinnedCaptureForm(source, initial, true) { Opacity = 0 };
        window.Show();
        window.Refresh();
        Application.DoEvents();
        var at = new Point(initial.Left + 328, initial.Top + 217);
        int Pack(Point p) => (p.Y << 16) | (p.X & 0xffff);
        void Wheel(int delta) => SendMouse(window.Handle, 0x20a, delta << 16, Pack(at));
        void Reset()
        {
            var p = Pack(window.PointToClient(at));
            SendMouse(window.Handle, 0x201, 1, p);
            SendMouse(window.Handle, 0x202, 0, p);
            SendMouse(window.Handle, 0x203, 1, p);
            SendMouse(window.Handle, 0x202, 0, p);
            window.Refresh();
        }
        var clock = Stopwatch.StartNew();
        var frames = new List<(double Time, Rectangle Box)>();
        window.Paint += (_, _) =>
        {
            if (frames.Count == 0 || frames[^1].Box != window.Bounds)
            {
                frames.Add((clock.Elapsed.TotalMilliseconds, window.Bounds));
            }
        };
        void Pump(int milliseconds)
        {
            double until = clock.Elapsed.TotalMilliseconds + milliseconds;
            while (clock.Elapsed.TotalMilliseconds < until)
            {
                Application.DoEvents();
                MsgWaitForMultipleObjectsEx(0, 0, 2, 0x04ff, 4);
            }
            Application.DoEvents();
        }
        void Run(int count, int delta, int pause)
        {
            Reset();
            frames.Clear();
            frames.Add((clock.Elapsed.TotalMilliseconds, initial));
            for (int i = 0; i < count; i++) { Wheel(delta); Pump(pause); }
            Pump(350);
            var steps = frames.Zip(frames.Skip(1), (a, b) => (b.Box.Width / (double)a.Box.Width - 1) * 100).ToArray();
            var gaps = frames.Zip(frames.Skip(1), (a, b) => b.Time - a.Time).Order().ToArray();
            double drift = frames.Max(f => Math.Abs(f.Box.Left + f.Box.Width * 328d / initial.Width - at.X));
            Console.WriteLine($"输入 {count} × {delta}，变化帧 {steps.Length}，最终宽度 {window.Width}，最大单帧 {steps.DefaultIfEmpty().Max():F2}%，指针漂移 {drift:F2}px，帧间隔中位 {gaps.DefaultIfEmpty().ElementAt(gaps.Length / 2):F1}ms，最终帧 {frames[^1].Time - frames[0].Time:F0}ms");
            int expected = (int)Math.Round(initial.Width * Math.Pow(1.08, count * delta / 120d));
            Check(window.Width == expected && drift <= .51 && steps.All(n => n >= 0), "目标倍率准确，锚点稳定，无反向跳帧");
            if (SystemInformation.IsMenuAnimationEnabled)
            {
                Check(steps.Length > count && steps.Max() < 3.1, "缩放经过多个中间帧，单帧变化受限");
            }
        }
        Run(1, 120, 0);
        Run(5, 120, 38);
        Run(8, 15, 7);
        Reset();
        double Zoom() => Field<double>(window, "zoom");
        Wheel(600);
        Pump(40);
        double turning = Zoom();
        Wheel(-120);
        Pump(60);
        Check(Zoom() < turning, "反向输入后立即转为缩小，不等待上一轮完成");
        Wheel(360);
        Reset();
        Pump(260);
        Check(window.Bounds == initial && Zoom() == 1 && !Field<ImageZoom>(window, "zoomHint").Moving,
            "双击取消在途缩放，初始尺寸不再变化");
        Wheel(240);
        window.Close();
        Pump(100);
        Check(window.IsDisposed, "缩放过程中可直接关闭");

        using var large = new PinnedCaptureForm(source, new Rectangle(area.Location, new Size(1920, 1080)), true) { Opacity = 0 };
        large.Show();
        large.Refresh();
        var sizes = new List<(double time, int width)>();
        large.Paint += (_, _) =>
        {
            if (sizes.Count == 0 || sizes[^1].width != large.Width) { sizes.Add((clock.Elapsed.TotalMilliseconds, large.Width)); }
        };
        int center = Pack(large.PointToScreen(new Point(960, 540)));
        double finish = 0;
        for (int i = 0; i < 5; i++)
        {
            finish = clock.Elapsed.TotalMilliseconds;
            SendMouse(large.Handle, 0x20a, 120 << 16, center);
            Pump(38);
        }
        while (Field<ImageZoom>(large, "zoomHint").Moving && clock.Elapsed.TotalMilliseconds - finish < 3000) { Pump(2); }
        Pump(10);
        Console.WriteLine($"大图变化帧 {sizes.Count}，松手后 {sizes[^1].time - finish:F0} ms 到达，平均间隔 {(sizes[^1].time - sizes[0].time) / Math.Max(1, sizes.Count - 1):F1}ms，宽 {large.Width} 倍率 {Field<double>(large, "zoom")} 目标 {Field<ImageZoom>(large, "zoomHint").Target}");
        Check(large.Width == (int)Math.Round(1920 * Math.Pow(1.08, 5)), "大图连续缩放准确到位");
    }

    private static void VerifyZoomRaster()
    {
        using var source = new Bitmap(90, 40);
        using (var g = Graphics.FromImage(source))
        {
            using var shade = new SolidBrush(Color.FromArgb(128, 64, 100, 190));
            g.FillRectangle(shade, 30, 0, 30, 40);
            g.FillRectangle(Brushes.SeaGreen, 60, 0, 30, 40);
        }
        var background = Color.FromArgb(39, 42, 49);
        using var raster = new ZoomRaster();
        foreach (var size in new[] { new Size(540, 240), new Size(1800, 800) })
        {
            using var frame = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using var quality = (Bitmap)frame.Clone();
            using (var g = Graphics.FromImage(frame))
            {
                g.Clear(Color.Magenta);
                Check(raster.Draw(g, source, background, new Rectangle(Point.Empty, size)), "快速绘制完成 " + size);
            }
            using (var g = Graphics.FromImage(quality))
            {
                g.Clear(background);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                g.DrawImage(source, new Rectangle(Point.Empty, size), new Rectangle(Point.Empty, source.Size), GraphicsUnit.Pixel);
            }
            foreach (int i in new[] { 1, 3, 5 })
            {
                var moving = frame.GetPixel(frame.Width * i / 6, frame.Height / 2);
                var still = quality.GetPixel(frame.Width * i / 6, frame.Height / 2);
                Check(Math.Abs(moving.R - still.R) + Math.Abs(moving.G - still.G) + Math.Abs(moving.B - still.B) <= 4,
                    $"运动和静止取样一致 {moving} / {still}");
            }
            raster.Release();
        }
        Check(source.GetPixel(1, 1).A == 0 && source.GetPixel(45, 20).A == 128, "显示缓存不改变原图透明度");
    }
}
