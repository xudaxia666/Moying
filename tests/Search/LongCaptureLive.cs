using System.Diagnostics;
using System.Drawing.Imaging;
using NTLauncher;

internal static partial class Program
{
    private const int FrameSide = 480, StepPixels = 160, PageLength = 2080;

    private static Bitmap LongPage(bool across, int length = PageLength)
    {
        var page = new Bitmap(FrameSide, length);
        using var g = Graphics.FromImage(page);
        g.Clear(Color.White);
        using var rule = new Pen(Color.Black);
        using var font = new Font("Microsoft YaHei UI", 19, FontStyle.Bold, GraphicsUnit.Pixel);
        var random = new Random(3721);
        for (int y = 0; y < length; y++)
        {
            rule.Color = Color.FromArgb(35 + random.Next(120), 90 + random.Next(110), 140 + random.Next(100));
            g.DrawLine(rule, 0, y, 72, y);
        }
        for (int y = 0; y < length; y += 80)
        {
            g.DrawString($"墨影    项目记录     {y / 80 + 1:000}", font, Brushes.MidnightBlue, 98, y + 22);
            g.DrawLine(Pens.LightGray, 94, y + 77, 465, y + 77);
        }
        g.Dispose();
        if (across) { page.RotateFlip(RotateFlipType.Rotate90FlipX); }
        return page;
    }

    // 独立进程的真实窗口，接收产品发出的标准 Windows 滚轮消息。所有内容均为本地生成的测试数据。
    private sealed class ScrollSource(bool across, Bitmap page) : Form
    {
        private int shift;
        protected override void OnPaint(PaintEventArgs e) => e.Graphics.DrawImageUnscaled(page, across ? -shift : 0, across ? 0 : -shift);
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == (across ? 0x20e : 0x20a))
            {
                shift = Math.Clamp(shift + ((int)m.WParam >> 16) * (across ? 1 : -1) / 120 * StepPixels, 0, PageLength - FrameSide);
                Refresh();
                m.Result = 0;
                return;
            }
            base.WndProc(ref m);
        }
    }

    private static void RunLongSource(string[] args)
    {
        bool across = args.Contains("--across");
        using var page = LongPage(across);
        using var source = new ScrollSource(across, page)
        {
            FormBorderStyle = FormBorderStyle.None, TopMost = true, ShowInTaskbar = false,
            StartPosition = FormStartPosition.CenterScreen, ClientSize = new Size(FrameSide, FrameSide), Text = "墨影测试滚动页"
        };
        using var timeout = new System.Windows.Forms.Timer { Interval = 90000 };
        timeout.Tick += (_, _) => source.Close();
        source.Shown += (_, _) =>
        {
            source.Refresh();
            Console.WriteLine(source.Handle);
            timeout.Start();
        };
        Application.Run(source);
    }

    private static void CheckLiveCapture(bool across, string work)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        }
        start.ArgumentList.Add("--long-source");
        if (across) { start.ArgumentList.Add("--across"); }
        using var child = Process.Start(start)!;
        Form? window = null;
        RecordingAreaForm? editor = null;
        nint handle = 0;
        try
        {
            handle = nint.Parse(child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult()!);
            Check(GetWindowRect(handle, out var r) && r.Right - r.Left == FrameSide && r.Bottom - r.Top == FrameSide, "独立滚动页已显示");
            var range = new Rectangle(r.Left, r.Top, FrameSide, FrameSide);
            var center = new Point(r.Left + FrameSide / 2, r.Top + FrameSide / 2);
            Until(() => WindowFromPoint(center) == handle, "测试窗口中心被遮挡");
            Thread.Sleep(180);
            Bitmap? first = null;
            using (var picker = new RecordingAreaForm(CaptureMode.Long))
            {
                picker.FormClosed += (_, _) => first = picker.TakeOutput();
                picker.Show();
                Application.DoEvents();
                Check(ShownOnScreen(picker), "长截图选区原生窗口可见");
                int Pack(Point p) => p.Y << 16 | (p.X & 65535);
                SendMouse(picker.Handle, 0x201, 1, Pack(picker.PointToClient(range.Location)));
                SendMouse(picker.Handle, 0x202, 0, Pack(picker.PointToClient(new Point(range.Right, range.Bottom))));
                Check(picker.OutputBounds == range && first?.Size == range.Size, "真实选区准确交接首帧");
            }
            using var page = LongPage(across);
            using var firstFrame = first!;
            Check(firstFrame.GetPixel(22, 23).ToArgb() == page.GetPixel(22, 23).ToArgb(), "首帧来自测试页面");
            Until(() => WindowFromPoint(center) == handle, "测试窗口未恢复");
            bool released = false;
            byte[]? clipboard = null;
            var directory = Directory.CreateDirectory(Path.Combine(work, across ? "horizontal" : "vertical")).FullName;
            var archive = new ScreenshotArchive(directory, ArchiveGrouping.Direct);
            LongScreenshot.Start(range, firstFrame, b => b.Dispose(), () => released = true, image =>
            {
                editor = new RecordingAreaForm(image)
                {
                    Archive = archive,
                    WriteClipboard = data => { if (data.TryGetData("PNG", false, out MemoryStream? png)) { clipboard = png.ToArray(); } }
                };
                editor.Show();
                return editor;
            }, archive: archive);
            window = Application.OpenForms.Cast<Form>().Single(f => f.GetType().Name == "ScrollWindow");
            Until(() => Field<System.Windows.Forms.Timer>(window, "watch").Enabled, "滚动采集窗未完成初始化");
            var bar = Field<FlowLayoutPanel>(window, "bar");
            Button ButtonAt(string name) => bar.Controls.OfType<Button>().Single(b => b.AccessibleName == name);
            var doc = Field<LongScreenshot.ScrollDocument>(window, "document");
            if (across)
            {
                var option = Field<CheckBox>(window, "horizontal");
                SendMouse(option.Handle, 0x00f5, 0, 0);
                Check(option.Checked, "实际切换横向");
            }
            var drive = Field<Button>(window, "drive");
            void Drive()
            {
                Check(Field<object?>(window, "target") is { } chosen && Field<nint>(chosen, "leaf") == handle, "滚轮仅送到测试页");
                drive.PerformClick();
                Check(Field<bool>(window, "driving"), "启动自动滚动");
            }
            Check(WindowFromPoint(center) == handle || Field<Form>(window, "hint").Visible, "手动滚动前核对独立测试页");
            SendMouse(handle, across ? 0x20e : 0x20a, (across ? 120 : -120) << 16, (center.Y << 16) | (center.X & 65535));
            Until(() => doc.Count == 2, "手动滚动没有自动追加");
            ButtonAt("撤销上一段 · Ctrl+Z").PerformClick();
            Until(() => doc.Count == 1 && bar.Enabled, "未撤销手动追加");
            Check(doc.Size == range.Size && Field<CheckBox>(window, "horizontal").Checked == across, "手动滚动与工具条撤销保留原方向");
            using (var timer = new System.Windows.Forms.Timer { Interval = 50 })
            {
                timer.Tick += (_, _) =>
                {
                    var seam = Application.OpenForms.Cast<Form>().FirstOrDefault(f => f.GetType().Name == "SeamDialog");
                    if (seam == null) { return; }
                    Field<NumericUpDown>(seam, "shift").Value = StepPixels;
                    Field<NumericUpDown>(seam, "seam").Value = 110;
                    seam.AcceptButton!.PerformClick();
                };
                timer.Start();
                window.GetType().GetMethod("AdjustSeam", Hidden)!.Invoke(window, [true]);
                Until(() => doc.Count == 2 && bar.Enabled, "手动拼接未应用");
                Check(doc.Last is { Shift: StepPixels, Seam: 110 }, "手动拼接使用预览中的新增长度和接缝");
                ButtonAt("调整最后一处接缝").PerformClick();
                Until(() => bar.Enabled, "接缝窗口未关闭");
            }
            Drive();
            bool Guard()
            {
                var reason = Field<string?>(window, "rejectedFrame");
                if (reason != null) { throw new Exception(reason); }
                return !Field<bool>(window, "driving");
            }
            Until(() => doc.Count >= 4 || Guard(), "自动滚动未拼接");
            Check(doc.Count >= 4 && ShownOnScreen(window) && ShownOnScreen(Field<Form>(window, "mini")), "滚动工具条及拼接预览原生窗口可见");
            drive.PerformClick();
            ButtonAt("编辑长截图").PerformClick();
            Until(() => editor != null && ShownOnScreen(editor), "长图编辑器没有实际显示");
            Check(!IsWindowVisible(window.Handle), "编辑时隐藏滚动采集工具条");
            var canvas = Field<ScreenshotCanvas>(editor!, "editing");
            canvas.Redact([new Rectangle(105, 80, 88, 45)], canvas.ContentVersion);
            Field<Button>(editor!, "resumeButton").PerformClick();
            Check(!editor!.Visible && !IsWindowVisible(editor.Handle) && ShownOnScreen(window) &&
                !Directory.EnumerateFiles(directory).Any(), "保留标注继续截图，编辑器按预期隐藏，中间状态不归档");
            Drive();
            Until(Guard, "页尾没有停止", 12500);
            Check(doc.Size == page.Size, $"真实{(across ? "横向" : "纵向")}自动拼接到页尾 {doc.Size}，共 {doc.Count} 段");
            using (var actual = doc.Render())
            {
                Check(EqualLongPixels(page, actual), "实际抓取的整张长图与测试页逐像素相同，不含工具条或预览层");
            }
            ButtonAt("编辑长截图").PerformClick();
            Until(() => ShownOnScreen(editor), "续截后编辑器没有实际显示");
            Check(ReferenceEquals(canvas, Field<ScreenshotCanvas>(editor, "editing")) && canvas.HasRedaction &&
                canvas.PixelSize == page.Size && !IsWindowVisible(window.Handle), "续截后复用编辑器并保留标注，采集工具条保持隐藏");
            Field<Button>(editor, "resumeButton").PerformClick();
            Check(ShownOnScreen(window) && !IsWindowVisible(editor.Handle), "再次返回滚动采集");
            ButtonAt("完成并复制长截图").PerformClick();
            Until(() => released && editor.IsDisposed && window.IsDisposed, "交付后没有释放采集及编辑窗体");
            var file = File.ReadAllBytes(Directory.GetFiles(directory, "*.png").Single());
            using var png = new Bitmap(new MemoryStream(file));
            Check(clipboard != null && clipboard.SequenceEqual(file) && png.Size == page.Size &&
                png.GetPixel(120, 90).ToArgb() == Color.Black.ToArgb() &&
                png.GetPixel(page.Width - 3, page.Height - 5).ToArgb() == page.GetPixel(page.Width - 3, page.Height - 5).ToArgb(),
                "续截输出保留打码，自动归档一次且与复制内容一致");
        }
        finally
        {
            window?.Dispose();
            editor?.Dispose();
            if (!child.HasExited && handle != 0) { PostTestMessage(handle, 0x10, 0, 0); }
            if (!child.WaitForExit(1500)) { child.Kill(); child.WaitForExit(); }
        }
    }
}
