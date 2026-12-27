using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using NTLauncher;

internal static partial class Program
{
    private static bool EqualLongPixels(Bitmap a, Bitmap b)
    {
        if (a.Size != b.Size) { return false; }
        static byte[] Pixels(Bitmap image)
        {
            var data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var buffer = new byte[data.Stride * image.Height];
                Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);
                return buffer;
            }
            finally { image.UnlockBits(data); }
        }
        var first = Pixels(a);
        var other = Pixels(b);
        for (int i = 0; i < first.Length; i++)
        {
            if (first[i] == other[i]) { continue; }
            Console.WriteLine($"首个差异 {i / 4 % a.Width},{i / 4 / a.Width} 通道 {i % 4}，预期 {first[i]} 实际 {other[i]}");
            return false;
        }
        return true;
    }

    private static void CheckLongImages(string work, string[] args)
    {
        if (args.Contains("--live"))
        {
            // 与托盘入口一致，整个续截会话使用同一条 STA 消息循环，异步读屏后不允许跨线程创建控件。
            Control.CheckForIllegalCrossThreadCalls = true;
            using var pump = new ApplicationContext();
            using var dispatch = new Control();
            _ = dispatch.Handle;
            Exception? failure = null;
            dispatch.BeginInvoke(new Action(() =>
            {
                try
                {
                    CheckLiveCapture(false, work);
                    CheckLiveCapture(true, work);
                }
                catch (Exception ex) { failure = ex; }
                finally { pump.ExitThread(); }
            }));
            Application.Run(pump);
            if (failure != null) { throw new InvalidOperationException("真实滚动回归失败", failure); }
            return;
        }
        if (args.Contains("--windows-ocr")) { CheckLongOcr(); return; }
        var point = Screen.PrimaryScreen!.Bounds.Location;
        Check(!LongScreenshot.ValidRegion(new Rectangle(point, new Size(31, 31))) &&
            LongScreenshot.ValidRegion(new Rectangle(point, new Size(32, 16))) && LongScreenshot.ValidRegion(new Rectangle(point, new Size(16, 32))),
            "只开放满足最低像素要求的滚动方向");
        foreach (bool across in new[] { false, true })
        {
            using var page = LongPage(across);
            Bitmap Frame(int i) => page.Clone(new Rectangle(across ? i : 0, across ? 0 : i, FrameSide, FrameSide), PixelFormat.Format32bppArgb);
            using var initial = Frame(0);
            using var second = Frame(160);
            using var third = Frame(320);
            using var doc = new LongScreenshot.ScrollDocument(initial);
            Check(!doc.TryAppend(initial, across, out _) && doc.TryAppend(second, across, out _) &&
                doc.TryAppend(third, across, out _) && !doc.TryAppend(second, across, out _) && doc.Count == 3, "拼接跳过重复、反向画面");
            using var expected = page.Clone(new Rectangle(0, 0, across ? 800 : 480, across ? 480 : 800), PixelFormat.Format32bppArgb);
            using var whole = doc.Render();
            Check(EqualLongPixels(expected, whole), "横纵向多段拼接完整");
            Check(doc.Join(doc.Tail, across, 161, 120, true, out _) && (across ? doc.Size.Width : doc.Size.Height) == 801 &&
                doc.Join(doc.Tail, across, 160, 110, true, out _), "调整最后接缝位置和新增长度");
            using var corrected = doc.Render();
            Check(EqualLongPixels(expected, corrected), "调整接缝没有破坏其他片段");
            Check(doc.UndoLast() && doc.Count == 2 && EqualLongPixels(doc.Tail, second) && doc.UndoLast() && EqualLongPixels(doc.Tail, initial), "连续撤销还原原始视口");
            Check(doc.Join(second, across, 160, 100, false, out _) && doc.TryAppend(third, across, out _), "手动拼接后可继续自动匹配");
            CheckEditorNavigation(across, args);
        }
        CheckLongCuts();
        CheckDocumentActions();
    }

    private static void CheckLongOcr()
    {
        foreach (bool across in new[] { false, true })
        {
            using var image = across ? new Bitmap(7240, 160) : new Bitmap(460, 16000);
            using (var g = Graphics.FromImage(image))
            using (var font = new Font("Arial", across ? 26 : 20, GraphicsUnit.Pixel))
            {
                g.Clear(Color.White);
                foreach (int pos in across ? new[] { 16, 2900, 6950 } : new[] { 16, 3584, 15860 })
                {
                    TextRenderer.DrawText(g, "13812345678", font, across ? new Point(pos, 20) : new Point(20, pos), Color.Black, TextFormatFlags.NoPadding);
                }
            }
            var text = LocalOcr.RecognizeAsync(image).GetAwaiter().GetResult();
            Check(string.Concat(text.Where(c => !char.IsWhiteSpace(c))) == string.Concat(Enumerable.Repeat("13812345678", 3)),
                $"{image.Size} 识别原图首尾和接缝，保留重复正文且不重复接缝");
            var lines = LocalOcr.RecognizeWordsAsync(image, default).GetAwaiter().GetResult();
            Check(lines.SelectMany(row => row).Any(w => across ? w.Bounds.Left > 6800 : w.Bounds.Top > 15700), "隐私预览原始坐标覆盖长图尾部");
        }
    }

    private static void CheckEditorNavigation(bool across, string[] args)
    {
        using var page = LongPage(across, 8240);
        using var editor = new RecordingAreaForm(page, uiFontSize: UiFontSize.ExtraLarge) { ShowInTaskbar = false, Opacity = 0 };
        editor.Show();
        Application.DoEvents();
        var canvas = Field<ScreenshotCanvas>(editor, "editing");
        var view = Field<LongViewport>(editor, "documentViewport");
        var buttons = Field<Dictionary<CaptureIcon, CaptureIconButton>>(editor, "iconButtons");
        void Zoom(DocumentZoom mode) => editor.GetType().GetMethod("SetDocumentZoom", Hidden)!.Invoke(editor, [mode]);
        Zoom(DocumentZoom.Actual);
        float Center() => across ? view.Center.X : view.Center.Y;
        view.MoveTo(3456, 3456);
        float anchor = Center();
        foreach (var icon in new[] { CaptureIcon.Mosaic, CaptureIcon.Pen, CaptureIcon.Arrow, CaptureIcon.Shapes, CaptureIcon.Number })
        {
            buttons[icon].Focus();
            buttons[icon].PerformClick();
            Application.DoEvents();
            Check(Math.Abs(Center() - anchor) <= 2, $"切换{icon}保持原图位置 {anchor} → {Center()}");
        }
        editor.Size = editor.MinimumSize;
        Application.DoEvents();
        Check(Math.Abs(Center() - anchor) <= 2, "改变窗口大小仍保持位置");
        editor.GetType().GetMethod("Use", Hidden)!.Invoke(editor, [ScreenshotTool.Watermark, false]);
        Check(view.Height >= editor.LogicalToDeviceUnits(102), $"最小窗口水印画布可操作，高度 {view.Height}");
        editor.GetType().GetMethod("Use", Hidden)!.Invoke(editor, [ScreenshotTool.Select, false]);
        Zoom(DocumentZoom.FitAll);
        Zoom(DocumentZoom.Actual);
        Check(Math.Abs(Center() - anchor) <= 2, $"显示整图后回到先前阅读位置 {anchor} → {Center()}");
        editor.GetType().GetMethod("ZoomBy", Hidden)!.Invoke(editor, [120, null]);
        Check(view.ScaleRatio > 1 && Math.Abs(Center() - anchor) <= 2, "连续缩放使用原图坐标");
        int Pack(int a, int b) => (b << 16) | (65535 & a);
        SendMouse(canvas.Handle, 0x201, 1, Pack(140, 150));
        SendMouse(canvas.Handle, 0x200, 1, Pack(100, 110));
        SendMouse(canvas.Handle, 0x202, 0, Pack(100, 110));
        Check(Center() > anchor + 30, "拖动画布平移");
        Zoom(DocumentZoom.Actual);
        view.MoveTo(30000, 30000);
        buttons[CaptureIcon.Mosaic].PerformClick();
        view.MoveTo(30000, 30000);
        canvas.MosaicMode = MosaicMode.Rectangle;
        int x = canvas.Width - 70, y = canvas.Height - 70;
        SendMouse(canvas.Handle, 0x201, 1, Pack(x, y));
        SendMouse(canvas.Handle, 0x200, 1, Pack(x + 60, y + 60));
        SendMouse(canvas.Handle, 0x202, 0, Pack(x + 60, y + 60));
        using var masked = canvas.RenderImage();
        Check(masked.Size == page.Size && masked.GetPixel(page.Width - 30, page.Height - 30) != page.GetPixel(page.Width - 30, page.Height - 30),
            "长图末端打码与原图坐标一致");
        int output = Array.IndexOf(args, "--images");
        if (output >= 0)
        {
            editor.ClientSize = new Size(editor.LogicalToDeviceUnits(870), editor.LogicalToDeviceUnits(620));
            Zoom(across ? DocumentZoom.FitHeight : DocumentZoom.FitWidth);
            view.MoveTo(2200, 2200);
            SaveImage(editor, args[output + 1], across ? "across" : "vertical");
        }
    }

    private static void CheckLongCuts()
    {
        using var page = LongPage(false);
        using var editor = new RecordingAreaForm(page) { ShowInTaskbar = false, Opacity = 0 };
        editor.Show();
        Application.DoEvents();
        var canvas = Field<ScreenshotCanvas>(editor, "editing");
        canvas.Redact([new Rectangle(110, 695, 55, 250)], canvas.ContentVersion);
        Check(canvas.ApplyCut(CutMode.Rows, new Rectangle(0, 720, 480, 170)) &&
            canvas.ApplyCut(CutMode.Columns, new Rectangle(200, 0, 30, 1910)) &&
            canvas.ApplyCut(CutMode.Crop, new Rectangle(10, 5, 400, 1880)), "连续删行、删列、裁剪");
        using var result = canvas.RenderImage();
        Check(result.Size == new Size(400, 1880) && result.GetPixel(120, 725).ToArgb() == Color.Black.ToArgb() &&
            result.GetPixel(12, 1421) == page.GetPixel(22, 1596) && result.GetPixel(322, 952) == page.GetPixel(362, 1127),
            "裁剪后跨接缝的打码保持完整，原始行列精确对应");
        for (int i = 0; i < 4; i++) { canvas.Undo(); }
        using var undone = canvas.RenderImage();
        Check(EqualLongPixels(page, undone), "撤销至原图");
        for (int i = 0; i < 4; i++) { canvas.Redo(); }
        using var redone = canvas.RenderImage();
        Check(EqualLongPixels(result, redone), "重做裁剪完整复现");
        using var longer = LongPage(false, 2480);
        canvas.ReplaceLongImage(longer);
        using var extended = canvas.RenderImage();
        Check(extended.Height == 2280 && extended.GetPixel(12, 1890) == longer.GetPixel(22, 2090) &&
            extended.GetPixel(120, 725).ToArgb() == Color.Black.ToArgb(), "续截保留删除区间、裁剪和打码");
        canvas.Undo();
        canvas.Redact([new Rectangle(14, 25, 10, 10)], canvas.ContentVersion);
        Check(!canvas.CanRedo, "新增操作清除旧重做分支");
    }

    private static void CheckDocumentActions()
    {
        using var source = new Bitmap(480, 2400);
        using (var g = Graphics.FromImage(source)) { g.Clear(Color.White); }
        using var editor = new RecordingAreaForm(source) { ShowInTaskbar = false, Opacity = 0 };
        editor.Show();
        Application.DoEvents();
        var canvas = Field<ScreenshotCanvas>(editor, "editing");
        var view = Field<LongViewport>(editor, "documentViewport");
        var tools = Field<Dictionary<CaptureIcon, CaptureIconButton>>(editor, "iconButtons");
        var select = Field<Button>(editor, "selectTool");
        var options = Field<FlowLayoutPanel>(editor, "documentOptions");
        int Pack(int x, int y) => y << 16 | (x & 65535);
        void Drag(int x, int y, int toX, int toY)
        {
            SendMouse(canvas.Handle, 0x201, 1, Pack(x, y));
            SendMouse(canvas.Handle, 0x200, 1, Pack(toX, toY));
            SendMouse(canvas.Handle, 0x202, 0, Pack(toX, toY));
            Application.DoEvents();
        }
        void Key(Keys keys)
        {
            var msg = Message.Create(canvas.Handle, 0x100, (int)(keys & Keys.KeyCode), 1);
            editor.GetType().GetMethod("ProcessCmdKey", Hidden)!.Invoke(editor, [msg, keys]);
        }
        tools[CaptureIcon.Shapes].PerformClick();
        view.MoveTo(0, 1100);
        canvas.InkColor = Color.Red;
        canvas.FillShape = true;
        Drag(40, 80, 112, 140);
        select.PerformClick();
        view.MoveTo(0, 1100);
        Drag(60, 100, 152, 167);
        using var moved = canvas.RenderImage();
        Check(canvas.HasSelectedStroke && moved.GetPixel(60, 1200).ToArgb() == Color.White.ToArgb() &&
            moved.GetPixel(152, 1267).ToArgb() == Color.Red.ToArgb(), "滚动后选择并拖动已画矩形");
        using (var timer = new System.Windows.Forms.Timer { Interval = 40 })
        {
            timer.Tick += (_, _) =>
            {
                if (Application.OpenForms.OfType<StrokeDialog>().SingleOrDefault() is not { } dialog) { return; }
                timer.Stop();
                Field<Button>(dialog, "swatch").BackColor = Color.RoyalBlue;
                dialog.DialogResult = DialogResult.OK;
            };
            timer.Start();
            ((Button)options.Controls["edit"]!).PerformClick();
        }
        using var changed = canvas.RenderImage();
        Check(changed.GetPixel(152, 1267).ToArgb() == Color.RoyalBlue.ToArgb(), "二次修改仅改变选中标注");
        Key(Keys.Delete);
        using var deleted = canvas.RenderImage();
        Check(EqualLongPixels(deleted, source), "删除单条标注");
        Key(Keys.Control | Keys.Z);
        using var restored = canvas.RenderImage();
        Check(EqualLongPixels(changed, restored), "撤销恢复已修改的标注");
        Key(Keys.Control | Keys.Y);
        using var redone = canvas.RenderImage();
        Check(EqualLongPixels(deleted, redone), "Ctrl+Y 重新删除");
        Field<Button>(editor, "bandTool").PerformClick();
        view.MoveTo(0, 1100);
        Drag(60, 100, 130, 180);
        Check(canvas.CutSelection == new Rectangle(0, 1200, 480, 81), "删段按原图坐标预览");
        Key(Keys.Enter);
        Check(canvas.PixelSize == new Size(480, 2319), "Enter 应用删段");
        Field<Button>(editor, "cropTool").PerformClick();
        view.MoveTo(0, 0);
        Drag(30, 20, 379, 299);
        Field<Button>(editor, "cutApply").PerformClick();
        Check(canvas.PixelSize == new Size(350, 280), "工具栏应用裁剪");
        canvas.Undo();
        var map = Field<Control>(view, "map");
        int at = Pack(map.Width / 2, map.Height * 3 / 4);
        SendMouse(map.Handle, 0x201, 1, at);
        SendMouse(map.Handle, 0x202, 0, at);
        Check(view.Center.Y > 1450, "单击缩略图跳转至后半段");
        var p = canvas.PointToScreen(new Point(130, 155));
        int old = view.Offset.Y;
        PostTestMessage(canvas.Handle, 0x20a, (120 << 16), Pack(p.X, p.Y));
        Application.DoEvents();
        Check(view.Offset.Y < old, "普通滚轮滚动画面");
        float pivot = view.Offset.Y + 155;
        PostTestMessage(canvas.Handle, 0x20a, (120 << 16) | 8, Pack(p.X, p.Y));
        Application.DoEvents();
        Check(view.ScaleRatio > 1 && Math.Abs((view.Offset.Y + 155) / view.ScaleRatio - pivot) <= 2, "Ctrl+滚轮围绕指针缩放");
        editor.GetType().GetMethod("SetDocumentZoom", Hidden)!.Invoke(editor, [DocumentZoom.Actual]);
        Field<FlowLayoutPanel>(editor, "documentHeader").Controls.OfType<Button>().Single(b => b.Text == "外观").PerformClick();
        Field<CaptureValueSlider>(editor, "radius").Value = 20;
        Field<CaptureSwitch>(editor, "shade").Checked = true;
        Check(Field<FlowLayoutPanel>(editor, "sizeBar").Visible, "长图圆角与阴影可设置");
        Key(Keys.Control | Keys.Z);
        Check(!Field<CaptureSwitch>(editor, "shade").Checked && Field<CaptureValueSlider>(editor, "radius").Value == 20,
            "撤销阴影保留圆角");
        Key(Keys.Control | Keys.Y);
        bool asked = false;
        using (var timer = new System.Windows.Forms.Timer { Interval = 50 })
        {
            timer.Tick += (_, _) => EnumThreadWindows(GetCurrentThreadId(), (h, _) =>
            {
                if (!IsWindowVisible(h) || GetWindow(h, 4) != editor.Handle || IsWindowEnabled(editor.Handle)) { return true; }
                asked = true;
                PostTestMessage(h, 0x111, 7, 0);
                return false;
            }, 0);
            timer.Start();
            Key(Keys.Escape);
        }
        Check(asked && editor.Visible && canvas.PixelSize.Height == 2319, "Esc 放弃确认选择否，原图和编辑均可继续");
        Bitmap? result = null;
        editor.FormClosed += (_, _) => result = editor.TakeOutput();
        tools[CaptureIcon.Pin].PerformClick();
        using var styled = result!;
        Check(styled.Size == new Size(512, 2351) && styled.GetPixel(0, 0).A == 0 && styled.GetPixel(16, 16).A < 255 &&
            styled.GetPixel(100, 100).A == 255, "贴图输出包含圆角与阴影，额外边距正确");
    }
}
