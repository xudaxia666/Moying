using NTLauncher;
using System.Drawing.Imaging;
using System.Text;

internal static partial class Program
{
    private static void TestRedaction(string work, string[] args)
    {
        var folder = args.Skip(1).FirstOrDefault(arg => !arg.StartsWith("--"));
        TestShapes(folder);
        TestRedactionRemoval();
        TestManualRemoval(folder);
        var defaults = RedactionRule.Defaults;
        var size = new Size(800, 80);
        static LocalOcr.Word Box(string text, int x, int w) => new(text, new Rectangle(x, 10, w, 20));
        IReadOnlyList<PrivacyRedaction.Candidate> Detect(string text, RedactionRule[]? rules = null)
            => PrivacyRedaction.Detect([[Box(text, 0, text.Length * 10)]], size, rules ?? defaults, default);
        void Span(string text, string kind, int left, int right)
        {
            var hits = Detect(text);
            Check(hits.Count == 1 && hits[0].Kind == kind && Math.Abs(hits[0].Bounds.Left - left) <= 3 &&
                Math.Abs(hits[0].Bounds.Right - right) <= 3, $"{kind} 局部坐标 {left}–{right}，实际 {string.Join(' ', hits)}");
        }
        Span("13812345678", "手机号", 70, 110);
        Span("１３９００１２３４５６", "手机号", 70, 110);
        Span("1381234S678", "手机号", 70, 110);
        Span("11010519491231002X", "身份证", 60, 140);
        Span("11010520000229002x", "身份证", 60, 140);
        Span("11010S19491231002×", "身份证", 60, 140);
        Span("6222020123456789012", "银行卡", 150, 190);
        Span("4111111111111111", "银行卡", 120, 160);
        Span("姓名张三", "姓名", 30, 40);
        Span("联系人李晓明", "姓名", 40, 60);
        Span("收件人欧阳小明", "姓名", 40, 70);
        Check(Detect("姓名：张小明，联系人：赵明，收件人：钱宁").Count == 3, "同一行多个人名");
        Check(Detect("邮箱：a+b@163.com，b.test@x.org").Count == 2, "连续两个不同格式的邮箱");
        Check(Detect("support@example℃om").Count == 1, "邮箱后缀的光学识别误差");
        Check(Detect("短信验证码为61S9").Count == 1, "验证码的数字形近字");
        var split = PrivacyRedaction.Detect([
            [Box("+86", 0, 30), Box("138", 35, 30), Box("一", 65, 6), Box("0000", 73, 40), Box("一", 113, 6), Box("5555", 120, 40)],
            [Box("姓名：", 0, 50), Box("赵", 60, 20), Box("明", 80, 20), Box("手机：", 100, 60), Box("139-1111-2222", 164, 130)],
            [Box("银行卡号：", 0, 80), Box("1234", 82, 40), Box("2222", 126, 40), Box("3333", 170, 40), Box("9999", 214, 40)],
            [Box("abc", 20, 30), Box(".xyz+1", 51, 60), Box("＠", 113, 16), Box("example。com", 130, 110)],
            [Box("验讠正码为：", 0, 95), Box("736201", 100, 60)]], size, defaults, default);
        Check(split.Count == 6 && split[0].Bounds.Contains(120, 16) && !split[0].Bounds.Contains(110, 16)
            && split[2].Bounds.Contains(85, 16) && !split[2].Bounds.Contains(68, 16)
            && split[1].Bounds.Contains(270, 16) && split[3].Bounds.Contains(220, 16)
            && split[4].Bounds.Contains(22, 16) && !split[4].Bounds.Contains(123, 16)
            && split[5].Bounds.Contains(155, 16), "分词、分组卡号、同一行多个字段、全角邮箱、OCR 误读的短横线与验证码");
        foreach (string input in new[] { "时间2026-12-27", "订单号6222020123456789012", "交易号4111111111111111",
            "1234567890123456", "11010520250231002X", "12812345678", "请核实姓名和详细地址", "138****1234", "姓名:张", "版本1.3.0" })
        {
            Check(Detect(input).Count == 0, "不误报 " + input);
        }
        Check(PrivacyRedaction.Detect([[Box("1381234", 0, 70), Box("5678", 200, 40)],
            [Box("1381234", 20, 70)], [Box("5678", 20, 40)]], size, defaults, default).Count == 0,
            "不同栏位、跨行号码不拼接");
        var legacy = PrivacyRedaction.Find([[Box("13812345678", 0, 110)]], size);
        Check(legacy.Single().Bounds.Contains(5, 13), "原有隐私预览仍覆盖完整号码");
        var small = PrivacyRedaction.Detect([[Box("13812345678", 0, 110)]], new Size(110, 30), defaults, default);
        Check(small.Single().Bounds.Right == 110 && small[0].Bounds.Bottom == 30, "靠边文字外扩不越过选区");
        var inputFile = Path.Combine(work, "sample.json");
        File.WriteAllText(inputFile, """
            {"version":1,"rules":[{"name":"手机号","enabled":false},
              {"name":"工号","pattern":"EMP-(?<mask>[0-9]{4})"},{"name":"项目","keyword":"内测项目"}]}
            """, Encoding.UTF8);
        var custom = RedactionRules.Import(inputFile, defaults);
        Check(custom.Length == defaults.Length + 2 && Detect("13812345678", custom).Count == 0 &&
            Detect("EMP-3456", custom).Single().Bounds.Left is >= 30 and < 45 &&
            Detect("内测项目", custom).Single().Bounds.Left == 0, "导入开关、局部正则和整段关键词");
        string textFile = Path.Combine(work, "names.txt");
        File.WriteAllText(textFile, "张明\n\n张明\n客服+01\n");
        var withNames = RedactionRules.Import(textFile, custom);
        Check(withNames.Length == custom.Length + 2 && Detect("客服+01", withNames).Count == 1 &&
            Detect("客服01", withNames).Count == 0, "TXT 逐行去重，正则符号按字面量匹配");
        Check(Path.GetDirectoryName(RedactionRules.LocalPath) == work, "规则测试仅使用独立临时目录");
        RedactionRules.Save(RedactionRules.LocalPath, custom);
        RedactionRules.Save(RedactionRules.LocalPath, withNames);
        Check(RedactionRules.Load().SequenceEqual(withNames) && File.Exists(RedactionRules.LocalPath + ".bak"), "保存后重载，保留上一版规则");
        foreach (var json in new[] { "bad json", """{"version":2,"rules":[]}""", """{"version":1,"rules":[{"name":"坏","pattern":"("}]}""",
            """{"version":1,"rules":[{"name":"坏","pattern":"a*"}]}""", """{"version":1,"rules":[{"name":"x","pattern":"(?=x)x"}]}""",
            """{"version":1,"rules":[{"name":"手机号","keyword":"a"}]}""", """{"version":1,"rules":[{"name":"姓名"},{"name":"姓名"}]}""",
            """{"version":1,"rules":[null]}""", new string('x', 65537) })
        {
            File.WriteAllText(inputFile, json);
            try { RedactionRules.Import(inputFile, withNames); throw new Exception("错误规则未拦截"); }
            catch (InvalidDataException) { }
        }
        Check(RedactionRules.Load().SequenceEqual(withNames), "非法 JSON、重复名、非法表达式、超长文件均不污染已保存规则");
        RedactionRules.Save(RedactionRules.LocalPath, defaults);
        TestRuleDialog(folder);
        if (args.Contains("--windows-ocr")) { TestOcrMasks(folder); TestLargeMasks(); TestFieldLabels(); }
    }

    private static void TestRuleDialog(string? folder)
    {
        static IEnumerable<Control> Descendants(Control parent) =>
            parent.Controls.Cast<Control>().SelectMany(c => Descendants(c).Prepend(c));
        foreach (var size in new[] { UiFontSize.Standard, UiFontSize.ExtraLarge })
        {
            using var form = new RedactionRulesForm(UiFonts.For(size).Compact) { Opacity = 0 };
            form.Show();
            if (size == UiFontSize.ExtraLarge) { form.Size = form.MinimumSize; }
            Application.DoEvents();
            var items = Field<ListView>(form, "list");
            var controls = Descendants(form).ToArray();
            Check(controls.OfType<Button>().All(b => b.Parent!.ClientRectangle.Contains(b.Bounds) &&
                form.ClientRectangle.Contains(form.RectangleToClient(b.RectangleToScreen(b.ClientRectangle)))) &&
                items.Items.Count == 6 && items.CheckedItems.Count == 6, $"{size} 规则管理显示完整操作及默认勾选项");
            if (folder != null)
            {
                using var shot = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(shot, new Rectangle(Point.Empty, shot.Size));
                shot.Save(Path.Combine(folder, $"rules-{size}.png"), ImageFormat.Png);
            }
            items.Items[0].Checked = false;
            Field<TextBox>(form, "keyword").Text = "仅限内部";
            controls.OfType<Button>().Single(b => b.Text == "添加").PerformClick();
            Check(!items.Items[0].Checked && items.Items[^1].Text == "仅限内部" && items.Items[^1].Checked,
                "添加关键词保留未保存的勾选");
            if (size == UiFontSize.Standard)
            {
                form.CancelButton!.PerformClick();
                Check(RedactionRules.Load().SequenceEqual(RedactionRule.Defaults), "取消规则编辑不写磁盘");
            }
            else
            {
                controls.OfType<Button>().Single(b => b.Text == "保存规则").PerformClick();
                var saved = RedactionRules.Load();
                Check(!saved[0].Enabled && saved[^1].Keyword == "仅限内部", "规则窗口保存开关和关键词，下次打码读取生效");
                RedactionRules.Save(RedactionRules.LocalPath, RedactionRule.Defaults);
            }
        }
    }

    private static void TestOcrMasks(string? folder)
    {
        string[] sample = ["姓名：张小明     手机：13812345678", "身份证号：11010519491231002X",
            "银行卡号：6222 0200 1234 5678 901", "邮箱：xiaoming.zhang+test@example.com", "验证码：826159",
            "138 0013 8000", "联系人 王军   电话 139-1111-2222", "订单号：202612271234567890", "邮件：support@example.com"];
        foreach (bool dark in new[] { false, true })
        {
            using var source = new Bitmap(660, 476);
            using (var g = Graphics.FromImage(source))
            using (var font = new Font(dark ? "Arial" : "Microsoft YaHei UI", 26, GraphicsUnit.Pixel))
            {
                g.Clear(dark ? Color.FromArgb(28, 32, 38) : Color.White);
                for (int i = 0; i < sample.Length; i++)
                {
                    TextRenderer.DrawText(g, sample[i], font, new Point(18, 10 + 50 * i),
                        dark ? Color.White : Color.Black, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                }
            }
            var hits = PrivacyRedaction.ScanAsync(source, RedactionRules.Load(), default).GetAwaiter().GetResult();
            var style = dark ? "dark" : "light";
            Console.WriteLine($"{style}: {string.Join(" ", hits.Select(h => h.Kind + h.Bounds))}");
            using var editor = new RecordingAreaForm(source) { ShowInTaskbar = false, Opacity = 0 };
            editor.Show();
            editor.Size = editor.MinimumSize;
            Application.DoEvents();
            // 现在控件仅占可见区域，适宽时首行可能在屏幕外。整图模式下按首行原图坐标测试点击与消除。
            typeof(RecordingAreaForm).GetMethod("SetDocumentZoom", Hidden)!.Invoke(editor, [DocumentZoom.FitAll]);
            var canvas = Field<ScreenshotCanvas>(editor, "editing");
            var buttons = Field<Dictionary<CaptureIcon, CaptureIconButton>>(editor, "iconButtons");
            if (dark)
            {
                Field<FlowLayoutPanel>(editor, "editBar").Controls.OfType<CaptureIconButton>().Last(b => b.IconKind == CaptureIcon.Chevron).PerformClick();
                Field<ToolbarPopup>(editor, "annotationMenu").Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "一键打码").PerformClick();
            }
            else
            {
                buttons[CaptureIcon.Mosaic].PerformClick();
                Field<CaptureIconButton>(editor, "autoMosaic").PerformClick();
            }
            Until(() => Field<CancellationTokenSource?>(editor, "redacting") == null, "等待自动打码完成", 40000);
            using var actual = canvas.RenderImage();
            if (folder != null)
            {
                source.Save(Path.Combine(folder, $"before-{style}.png"), ImageFormat.Png);
                actual.Save(Path.Combine(folder, $"masked-{style}.png"), ImageFormat.Png);
            }
            Check(canvas.HasRedaction && actual.Size == source.Size &&
                hits.All(h => actual.GetPixel(h.Bounds.Left + 1, h.Bounds.Top + 1) != source.GetPixel(h.Bounds.Left + 1, h.Bounds.Top + 1)),
                $"{style} Windows OCR 从真实入口一键打码，缩放编辑后原图导出位置一致");
            // 独立于匹配结果抽查数字、姓名和邮箱的已知位置，避免只比较同一套算法的两次返回值。
            Point[] hidden = [new(138, 25), new(414, 25), new(275, 75), new(400, 125), new(136, 175), new(168, 225)];
            Point[] visible = [new(108, 25), new(320, 25), new(176, 75), new(380, 75), new(230, 125), new(420, 175), new(178, 375)];
            Check(hidden.All(p => actual.GetPixel(p.X, p.Y) != source.GetPixel(p.X, p.Y)) &&
                visible.All(p => actual.GetPixel(p.X, p.Y) == source.GetPixel(p.X, p.Y)), "打码命中指定字符，保留首字、号码其他段和邮箱域名");
            Check(hits.Count(h => h.Kind == "手机号") == 3 && hits.Count(h => h.Kind == "邮箱") == 2 &&
                hits.Count(h => h.Kind == "姓名") == 2 && hits.Count(h => h.Kind == "验证码") == 1 &&
                hits.Count(h => h.Kind == "银行卡") == 1 && hits.Count(h => h.Kind == "身份证") == 1 &&
                hits.All(h => h.Bounds.Y is < 350 or > 400), $"{style} 六类共十处打码，保留普通订单号");
            var message = Message.Create(canvas.Handle, 0x100, (int)Keys.Z, 1);
            if (canvas.Tool != ScreenshotTool.Mosaic) { buttons[CaptureIcon.Mosaic].PerformClick(); }
            foreach (var mode in new[] { "mosaicBrush", "mosaicRectangle" })
            {
                Field<RadioButton>(editor, mode).PerformClick();
                int pos = (canvas.Height / 2 << 16) | canvas.Width / 2;
                SendMouse(canvas.Handle, 0x201, 1, pos);
                SendMouse(canvas.Handle, 0x202, 0, pos + (16 << 16) + 16);
                using var manual = canvas.RenderImage();
                int x = source.Width / 2 + 3, y = source.Height / 2 + 3;
                Check(manual.GetPixel(x, y) != source.GetPixel(x, y), "自动打码后继续手动补码 " + mode);
                var erase = Field<CaptureIconButton>(editor, "eraseMosaic");
                erase.PerformClick();
                var phone = hits.First(h => h.Kind == "手机号").Bounds;
                float scale = Math.Min(canvas.Width / (float)source.Width, canvas.Height / (float)source.Height);
                int phonePos = (int)((phone.Top + phone.Height / 2) * scale) << 16 | (int)((phone.Left + phone.Width / 2) * scale);
                SendMouse(canvas.Handle, 0x200, 0, phonePos);
                Check(canvas.Cursor == Cursors.Hand, "缩放长图中悬停自动打码显示可点击状态");
                if (folder != null && mode == "mosaicRectangle")
                {
                    using var hover = new Bitmap(canvas.Width, canvas.Height);
                    canvas.DrawToBitmap(hover, canvas.ClientRectangle);
                    hover.Save(Path.Combine(folder, $"hover-{style}.png"), ImageFormat.Png);
                }
                SendMouse(canvas.Handle, 0x201, 1, phonePos);
                SendMouse(canvas.Handle, 0x202, 0, phonePos);
                using var partial = canvas.RenderImage();
                Check(partial.GetPixel(414, 25) == source.GetPixel(414, 25) && partial.GetPixel(x, y) == manual.GetPixel(x, y) &&
                    hits.Where(h => h.Bounds != phone).All(h => partial.GetPixel(h.Bounds.X + 1, h.Bounds.Y + 1) ==
                        actual.GetPixel(h.Bounds.X + 1, h.Bounds.Y + 1)), "只消除一处 OCR 手机号，其余九处及手动补码不变");
                if (folder != null && mode == "mosaicRectangle")
                {
                    partial.Save(Path.Combine(folder, $"removed-{style}.png"), ImageFormat.Png);
                }
                typeof(RecordingAreaForm).GetMethod("ProcessCmdKey", Hidden)!.Invoke(editor, [message, Keys.Control | Keys.Z]);
                using var recovered = canvas.RenderImage();
                Check(recovered.GetPixel(414, 25) == manual.GetPixel(414, 25) && recovered.GetPixel(x, y) == manual.GetPixel(x, y),
                    "Ctrl+Z 恢复刚消除的号码，保留补码");
                erase.PerformClick();
                typeof(RecordingAreaForm).GetMethod("ProcessCmdKey", Hidden)!.Invoke(editor, [message, Keys.Control | Keys.Z]);
                using var remaining = canvas.RenderImage();
                Check(remaining.GetPixel(x, y) == source.GetPixel(x, y) && remaining.GetPixel(138, 25) == actual.GetPixel(138, 25),
                    "单独撤销补码，保留自动打码");
            }
            typeof(RecordingAreaForm).GetMethod("ProcessCmdKey", Hidden)!.Invoke(editor, [message, Keys.Control | Keys.Z]);
            using var restored = canvas.RenderImage();
            Check(!canvas.CanUndo && !canvas.HasRedaction && hits.All(h => restored.GetPixel(h.Bounds.X, h.Bounds.Y) ==
                source.GetPixel(h.Bounds.X, h.Bounds.Y)), "整批撤销恢复原图");
        }
    }

    private static void TestFieldLabels()
    {
        string[] rows = ["手机号：13812345678", "手机号：15800123456", "收件人：钱晓丽", "联系人 李四",
            "邮箱：user.123+test@gmail.com", "邮箱 abc.def@mail.example.org", "联系邮箱：support@163.com",
            "身份证号：11010519491231002X", "银行卡号：6222020123456789012", "验证码为123456，五分钟内有效",
            "订单号：6222020123456789012", "流水号：4111111111111111", "价格：9988.00 元", "手机：13012340000",
            "姓名：张三 电话：18612345678"];
        foreach (int pixels in new[] { 14, 16, 20, 28, 36 })
        {
            using var image = new Bitmap(1000, 770);
            using (var g = Graphics.FromImage(image))
            using (var font = new Font("Microsoft YaHei UI", pixels, GraphicsUnit.Pixel))
            {
                g.Clear(Color.White);
                for (int i = 0; i < rows.Length; i++)
                {
                    TextRenderer.DrawText(g, rows[i], font, new Point(18, 10 + 50 * i), Color.Black,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                }
            }
            var hits = PrivacyRedaction.ScanAsync(image, RedactionRule.Defaults, default).GetAwaiter().GetResult();
            Check(hits.Count == 13 && hits.All(h => h.Bounds.Y < 500 || h.Bounds.Y >= 650) &&
                hits.Single(h => h.Kind == "银行卡").Bounds.Y / 50 == 8 && hits.Count(h => h.Kind == "邮箱") == 3,
                $"{pixels} px 15 行混排，识别 13 处且跳过同号订单、流水和金额，实测 {string.Join(' ', hits.Select(h => $"{h.Kind}@{h.Bounds.Y / 50 + 1}"))}");
        }
    }

    private static void TestLargeMasks()
    {
        foreach (bool across in new[] { false, true })
        {
            using var image = across ? new Bitmap(7240, 160) : new Bitmap(460, 8240);
            int[] starts = across ? [16, 2900, 6950] : [16, 3584, 8100];
            using (var g = Graphics.FromImage(image))
            using (var font = new Font("Arial", 26, GraphicsUnit.Pixel))
            {
                g.Clear(Color.White);
                foreach (int start in starts)
                {
                    var location = across ? new Point(start, 20) : new Point(20, start);
                    TextRenderer.DrawText(g, "13812345678", font, location, Color.Black, TextFormatFlags.NoPadding);
                }
            }
            var masks = PrivacyRedaction.ScanAsync(image, RedactionRule.Defaults, default).GetAwaiter().GetResult();
            Console.WriteLine($"{image.Size}: {string.Join(" ", masks.Select(h => h.Bounds))}");
            Check(masks.Count == 3 && starts.All(i => masks.Any(m => across ? m.Bounds.Contains(i + 130, 35) : m.Bounds.Contains(150, i + 15))),
                $"{(across ? "横向" : "纵向")}长图首尾及接缝原图坐标正确，无重复记录");
        }
        using var blank = new Bitmap(320, 100);
        Check(PrivacyRedaction.ScanAsync(blank, RedactionRule.Defaults, default).GetAwaiter().GetResult().Count == 0,
            "无文字选区不添加马赛克");
        using var editor = new RecordingAreaForm(blank) { ShowInTaskbar = false, Opacity = 0 };
        editor.Show();
        var canvas = Field<ScreenshotCanvas>(editor, "editing");
        using var stop = new CancellationTokenSource();
        editor.BeginInvoke(new Action(stop.Cancel));
        var job = PrivacyRedaction.ApplyAsync(editor, canvas, true, stop.Token);
        Until(() => job.IsCompleted, "取消一键打码没有退出");
        Check(!canvas.CanUndo && job.GetAwaiter().GetResult() == null, "取消识别不写入撤销历史");
    }

    private static void TestRedactionRemoval()
    {
        using var source = new Bitmap(400, 240);
        using (var g = Graphics.FromImage(source))
        {
            g.Clear(Color.LightYellow);
            g.FillEllipse(Brushes.Coral, 32, 18, 210, 60);
        }
        static byte[] Pixels(ScreenshotCanvas canvas)
        {
            using var image = canvas.RenderImage();
            using var stream = new MemoryStream();
            image.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }
        foreach (double scale in new[] { .5, 1, 1.5 })
        {
            // 故意留下垂直方向的留白，验证鼠标命中使用图像坐标而非控件坐标。
            var size = new Size((int)(400 * scale), (int)(240 * scale) + 20);
            int At(int x, int y) => ((int)(y * scale) + 10) << 16 | (int)(x * scale);
            static void Click(ScreenshotCanvas target, int from, int? to = null)
            {
                SendMouse(target.Handle, 0x201, 1, from);
                SendMouse(target.Handle, 0x202, 0, to ?? from);
            }
            Rectangle first = new(40, 30, 90, 40), second = new(170, 30, 90, 40), third = new(305, 30, 70, 40);
            ScreenshotCanvas Compose(bool includeFirst)
            {
                var c = new ScreenshotCanvas(source, new()) { Size = size, Tool = ScreenshotTool.Mosaic, MosaicMode = MosaicMode.Rectangle };
                Click(c, At(24, 20), At(58, 55));
                c.Redact(includeFirst ? [first, second, third] : [second, third], c.ContentVersion, true);
                c.MosaicMode = MosaicMode.Brush;
                Click(c, At(117, 60));
                c.Redact([new Rectangle(62, 30, 11, 35)], c.ContentVersion);
                c.Tool = ScreenshotTool.Rectangle;
                c.FillShape = true;
                Click(c, At(90, 24), At(104, 46));
                c.PreviewWatermark("示例", Color.Blue);
                c.CommitWatermark();
                c.Tool = ScreenshotTool.EraseRedaction;
                return c;
            }
            using var canvas = Compose(true);
            using var reference = Compose(false);
            var previous = Pixels(canvas);
            long revision = canvas.ContentVersion;
            int a = At(80, 44), b = At(194, 52), c = At(336, 54);
            SendMouse(canvas.Handle, 0x200, 0, a);
            Check(canvas.Cursor == Cursors.Hand && !Field<Rectangle>(canvas, "eraseOutline").IsEmpty &&
                Pixels(canvas).SequenceEqual(previous), $"悬停高亮不进入导出图 {scale:P0}");
            SendMouse(canvas.Handle, 0x200, 0, At(20, 80));
            Check(canvas.Cursor == Cursors.Default && Field<Rectangle>(canvas, "eraseOutline").IsEmpty, "移动到空白时边框消失");
            Click(canvas, At(8, 8));
            Click(canvas, a, b);
            SendMouse(canvas.Handle, 0x204, 2, b);
            SendMouse(canvas.Handle, 0x205, 0, b);
            Check(canvas.ContentVersion == revision && Pixels(canvas).SequenceEqual(previous), "空白、跨区域拖动和右键均不误消除");
            Click(canvas, a);
            Check(canvas.ContentVersion == revision + 1 && Pixels(canvas).SequenceEqual(Pixels(reference)),
                "逐像素对照未打码画面，保留重叠笔刷、框选、黑色遮盖、实心形状及水印");
            Click(canvas, At(66, 45));
            Check(canvas.ContentVersion == revision + 1, "黑色整段隐私遮盖保持不变");
            var beforeManual = Pixels(canvas);
            Click(canvas, At(117, 60));
            Click(canvas, At(38, 34));
            Check(canvas.ContentVersion == revision + 3, "分别消除一笔手动涂抹和一个框选");
            canvas.Undo();
            canvas.Undo();
            Check(Pixels(canvas).SequenceEqual(beforeManual), "恢复两次手动消除后其他图层逐像素一致");
            Click(canvas, c);
            var beforeLast = Pixels(canvas);
            Click(canvas, b);
            Check(canvas.HasErasableRedaction && canvas.HasRedaction, "消除全部自动区域后手动补码仍可操作");
            canvas.Undo();
            Check(Pixels(canvas).SequenceEqual(beforeLast), "撤销只恢复最后一处");
            canvas.Undo();
            canvas.Undo();
            Check(Pixels(canvas).SequenceEqual(previous), "按非顺序消除并逐步撤销，完整恢复各标注");

            using var stacked = new ScreenshotCanvas(source, new()) { Size = size, Tool = ScreenshotTool.EraseRedaction };
            stacked.Redact([first, second], stacked.ContentVersion, true);
            var lower = Pixels(stacked);
            stacked.Redact([new Rectangle(68, 32, 120, 54)], stacked.ContentVersion, true);
            Click(stacked, a);
            Check(Pixels(stacked).SequenceEqual(lower), "点击重叠区只移除最近批次的自动打码");
            stacked.Clear();
            long cleared = stacked.ContentVersion;
            Click(stacked, a);
            Check(!stacked.HasRedaction && stacked.ContentVersion == cleared, "清空后不能命中已隐藏的打码");
            stacked.Undo();
            Check(Pixels(stacked).SequenceEqual(lower), "撤销清空不复活之前消除的区域");
            Click(stacked, a);
            stacked.Reframe(source, new Point(80, 70), moving: true);
            long moved = stacked.ContentVersion;
            Click(stacked, b);
            Check(stacked.ContentVersion == moved, "移动选区后原位置不再命中");
            Click(stacked, At(274, 122));
            Check(!stacked.HasRedaction, "移动选区后新位置可消除，末处清除后不再提示存在打码");
            stacked.Undo();
            stacked.Undo();
            using var restored = stacked.RenderImage();
            Check(restored.GetPixel(164, 114) != source.GetPixel(164, 114) && restored.GetPixel(274, 122) != source.GetPixel(274, 122),
                "移动前后消除的打码都按新坐标恢复");
        }
    }

    private static void TestManualRemoval(string? folder)
    {
        using var source = new Bitmap(540, 280);
        using (var g = Graphics.FromImage(source))
        using (var font = new Font("Microsoft YaHei UI", 22, GraphicsUnit.Pixel))
        {
            g.Clear(Color.White);
            var lines = new[] { "手机", "地址", "备注", "邮箱" };
            string[] samples = ["138 1234 5678", "示例路 16 号 3 栋", "周五下午送达", "hello@example.com"];
            for (int row = 0; row < lines.Length; row++)
            {
                g.DrawString(lines[row], font, Brushes.SlateGray, 24, row * 62 + 24);
                g.DrawString(samples[row], font, Brushes.Black, 120, row * 62 + 24);
            }
        }
        static void Drag(ScreenshotCanvas canvas, params int[] path)
        {
            SendMouse(canvas.Handle, 0x201, 1, path[0]);
            foreach (var point in path.Skip(1)) { SendMouse(canvas.Handle, 0x200, 1, point); }
            SendMouse(canvas.Handle, 0x202, 0, path[^1]);
        }
        static byte[] Snapshot(ScreenshotCanvas canvas)
        {
            using var image = canvas.RenderImage();
            using var stream = new MemoryStream();
            image.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }
        foreach (double scale in new[] { .5, 1, 1.5 })
        {
            int At(int x, int y) => ((int)(y * scale) + 10) << 16 | (int)(x * scale);
            using var canvas = new ScreenshotCanvas(source, new()) { Size = new Size((int)(540 * scale), (int)(280 * scale) + 20) };
            canvas.Redact([new Rectangle(223, 24, 66, 34), new Rectangle(118, 210, 56, 33)], canvas.ContentVersion, true);
            var onlyAuto = Snapshot(canvas);
            canvas.Tool = ScreenshotTool.Mosaic;
            canvas.MosaicMode = MosaicMode.Rectangle;
            Drag(canvas, At(318, 118), At(116, 84));
            var withBox = Snapshot(canvas);
            canvas.MosaicMode = MosaicMode.Brush;
            canvas.MosaicBrushSize = 36;
            Drag(canvas, At(130, 164), At(168, 160), At(216, 166), At(250, 162));
            var withBrush = Snapshot(canvas);
            canvas.Tool = ScreenshotTool.EraseRedaction;
            SendMouse(canvas.Handle, 0x200, 0, At(198, 166));
            Check(canvas.Cursor == Cursors.Hand && Snapshot(canvas).SequenceEqual(withBrush), $"曲线悬停高亮不写入导出像素 {scale:P0}");
            if (folder != null && scale == 1)
            {
                using var hover = new Bitmap(canvas.Width, canvas.Height);
                canvas.DrawToBitmap(hover, canvas.ClientRectangle);
                using var paper = hover.Clone(new Rectangle(0, 10, source.Width, source.Height), PixelFormat.Format32bppArgb);
                paper.Save(Path.Combine(folder, "brush-hover.png"), ImageFormat.Png);
            }
            Drag(canvas, At(198, 166));
            Check(Snapshot(canvas).SequenceEqual(withBox), "从两次采样点之间点击，整条手动曲线消失，框选及自动打码完整保留");
            if (folder != null && scale == 1)
            {
                using var after = canvas.RenderImage();
                after.Save(Path.Combine(folder, "brush-erased.png"), ImageFormat.Png);
            }
            canvas.Undo();
            Drag(canvas, At(180, 100));
            using (var remaining = canvas.RenderImage())
            {
                Check(remaining.GetPixel(180, 100) == source.GetPixel(180, 100) &&
                    remaining.GetPixel(170, 164) != source.GetPixel(170, 164) && remaining.GetPixel(250, 36) != source.GetPixel(250, 36),
                    "消除较早的手动框选，后画的笔刷和自动打码均保留");
            }
            Drag(canvas, At(185, 165));
            Check(Snapshot(canvas).SequenceEqual(onlyAuto), "连续消除两处手动打码，其他像素与初始自动打码完全一致");
            canvas.Undo();
            canvas.Undo();
            Check(Snapshot(canvas).SequenceEqual(withBrush), "两次撤销恢复独立手动打码及原顺序");
            canvas.Tool = ScreenshotTool.Mosaic;
            canvas.MosaicBrushSize = 13;
            Drag(canvas, At(250, 36), At(390, 36), At(390, 190), At(160, 190), At(160, 100));
            canvas.Tool = ScreenshotTool.EraseRedaction;
            long version = canvas.ContentVersion;
            Drag(canvas, At(347, 108));
            Check(version == canvas.ContentVersion, "弯曲笔迹包围盒内部的空白不被命中");
            foreach (var point in new[] { At(250, 36), At(160, 100), At(160, 164) })
            {
                Drag(canvas, point);
                Check(Snapshot(canvas).SequenceEqual(withBrush), "笔刷分别与自动打码、框选或另一笔交叉，仅消除上层手动笔迹");
                canvas.Undo();
            }
            canvas.Redact([new Rectangle(356, 124, 90, 35)], canvas.ContentVersion, true);
            var withLatest = Snapshot(canvas);
            canvas.Undo();
            var withoutLatest = Snapshot(canvas);
            canvas.Redact([new Rectangle(356, 124, 90, 35)], canvas.ContentVersion, true);
            Drag(canvas, At(390, 144));
            Check(Snapshot(canvas).SequenceEqual(withoutLatest), "最后绘制的是自动打码时只消除该自动区域");
            canvas.Undo();
            Check(Snapshot(canvas).SequenceEqual(withLatest), "恢复自动打码后其他笔迹保持原样");
        }
        foreach (int width in new[] { 1, 2, 5, 24, 127, 128 })
        {
            using var canvas = new ScreenshotCanvas(source, new()) { Size = source.Size, Tool = ScreenshotTool.Mosaic, MosaicBrushSize = width };
            static int At(int x, int y) => y << 16 | x;
            Drag(canvas, At(140, 100));
            Drag(canvas, At(255, 100), At(356, 161), At(465, 82));
            canvas.Tool = ScreenshotTool.EraseRedaction;
            using var mask = canvas.RenderImage();
            // 逐点比较真实绘制与命中，尤其是 1 px、奇偶直径、圆头和拐角。
            foreach (int x in new[] { 140, 255, 302, 356, 459, 465 })
            for (int y = 10; y <= 230; y++)
            {
                SendMouse(canvas.Handle, 0x200, 0, At(x, y));
                if ((canvas.Cursor == Cursors.Hand) != (mask.GetPixel(x, y) != source.GetPixel(x, y)))
                {
                    throw new Exception($"笔刷 {width}px 命中偏差 ({x},{y})");
                }
            }
            Drag(canvas, At(140, 100));
            canvas.Reframe(source, new Point(-30, 10), true);
            Drag(canvas, At(326, 171));
            Check(!canvas.HasRedaction && !canvas.HasErasableRedaction, $"{width}px 点按和连续笔迹命中范围准确，移动选区后可继续消除");
            canvas.Undo();
            canvas.Undo();
            using var returned = canvas.RenderImage();
            Check(returned.GetPixel(110, 110) != source.GetPixel(110, 110) && returned.GetPixel(326, 171) != source.GetPixel(326, 171),
                "整笔撤销跟随选区偏移恢复");
        }
    }

    private static void TestShapes(string? folder)
    {
        using var source = new Bitmap(420, 240);
        using (var g = Graphics.FromImage(source)) { g.Clear(Color.White); }
        foreach (var scale in new[] { 1d, .5d, 1.5d })
        {
            using var canvas = new ScreenshotCanvas(source, new()) { Size = new Size((int)(420 * scale), (int)(240 * scale)) };
            int PointAt(int x, int y) => (int)(y * scale) << 16 | (int)(x * scale);
            void Draw(ScreenshotTool tool, int y, bool fill)
            {
                canvas.Tool = tool;
                canvas.FillShape = fill;
                var x = tool == ScreenshotTool.Rectangle ? 20 : 230;
                SendMouse(canvas.Handle, 0x201, 1, PointAt(x + 160, y + 80));
                SendMouse(canvas.Handle, 0x200, 1, PointAt(x, y));
                SendMouse(canvas.Handle, 0x202, 0, PointAt(x, y));
            }
            Draw(ScreenshotTool.Rectangle, 20, false);
            Draw(ScreenshotTool.Ellipse, 20, false);
            canvas.StrokeWidth = 32;
            Draw(ScreenshotTool.Rectangle, 140, true);
            Draw(ScreenshotTool.Ellipse, 140, true);
            using var image = canvas.RenderImage();
            int ink = canvas.InkColor.ToArgb(), white = Color.White.ToArgb();
            Check(image.GetPixel(100, 60).ToArgb() == white && image.GetPixel(310, 60).ToArgb() == white &&
                image.GetPixel(100, 180).ToArgb() == ink && image.GetPixel(310, 180).ToArgb() == ink &&
                image.GetPixel(231, 141).ToArgb() == white && image.GetPixel(19, 160).ToArgb() == white,
                $"反向拖选矩形、椭圆的空心和实心，粗线不扩大填充范围 {scale:P0}");
            if (folder != null && scale == 1) { image.Save(Path.Combine(folder, "shape-sample.png"), ImageFormat.Png); }
            canvas.Undo();
            using var undo = canvas.RenderImage();
            Check(undo.GetPixel(100, 180).ToArgb() == ink && undo.GetPixel(310, 180).ToArgb() == white, "撤销一笔后保留前一个实心图形");
            long version = canvas.ContentVersion;
            canvas.Redact([new Rectangle(22, 22, 45, 30), new Rectangle(100, 170, 30, 30)], version, mosaic: true);
            using var masked = canvas.RenderImage();
            Check(canvas.HasRedaction && masked.GetPixel(26, 26).A == 255 && masked.GetPixel(105, 175).ToArgb() != ink,
                "多处马赛克一次提交不透明像素");
            try { canvas.Redact([new Rectangle(0, 0, 10, 10)], version, true); throw new Exception("过时结果写入画布"); }
            catch (InvalidOperationException) { }
            canvas.Undo();
            using var reset = canvas.RenderImage();
            Check(!canvas.HasRedaction && reset.GetPixel(105, 175).ToArgb() == ink && reset.GetPixel(26, 26).ToArgb() == white,
                "拒绝过时结果，整批撤销保留之前的实心形状");
            canvas.Redact([new Rectangle(240, 120, 40, 30)], canvas.ContentVersion, true);
            canvas.Reframe(source, new Point(-10, 0), moving: true);
            using var shifted = canvas.RenderImage();
            Check(shifted.GetPixel(232, 125).ToArgb() != white && shifted.GetPixel(274, 125).ToArgb() == white &&
                shifted.GetPixel(174, 160).ToArgb() == ink, "移动选区后打码跟随原始内容，实心图形跟随选框");
        }
    }
}
