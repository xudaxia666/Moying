using System.Drawing.Drawing2D;
using System.Text;
using System.Text.RegularExpressions;

namespace NTLauncher;

internal static class PrivacyRedaction
{
    internal sealed record Candidate(string Kind, Rectangle Bounds);
    private static readonly Regex Patterns = new(
        @"(?<id>(?<![0-9])[1-9][0-9]{16}[0-9Xx](?![0-9]))|" +
        @"(?<phone>(?<![0-9])(?:\+?86-?)?1[3-9][0-9]-?[0-9]{4}-?[0-9]{4}(?![0-9]))|" +
        @"(?<email>[A-Za-z0-9_+%-]+(?:\.[A-Za-z0-9_+%-]+)*@(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?[.·。])+[A-Za-z]{2,63})",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static IEnumerable<(string Text, Rectangle[] Positions)> TextRuns(IReadOnlyList<LocalOcr.Word[]> lines, bool partial)
    {
        foreach (var line in lines)
        {
            var text = new StringBuilder();
            var positions = new List<Rectangle>();
            Rectangle? previous = null;
            foreach (var word in line)
            {
                // OCR 往往把邮箱标点与数字分成多个词；仅连接同一行邻近的词，避免横跨表格栏位。
                // 全角冒号两侧常有接近一个字的留白，小字还可能被认成「《」。仅在分隔符两侧放宽间距。
                bool separator = partial && (word.Text is "：" or ":" or "《" || text.Length > 0 && text[^1] is ':' or '=' or '《');
                if (previous is Rectangle last && word.Bounds.Left - last.Right >
                    Math.Max(last.Height, word.Bounds.Height) * (separator ? 1.6 : 1))
                {
                    if (text.Length > 0) { yield return (text.ToString(), positions.ToArray()); }
                    text.Clear();
                    positions.Clear();
                }
                var normalized = word.Text.Normalize(NormalizationForm.FormKC);
                var bounds = word.Bounds;
                int total = partial ? normalized.Sum(Advance) : 0, offset = 0;
                foreach (char c in normalized)
                {
                    // Windows OCR 给出词框。单个词常常包含整串号码，按词内的字宽比例拆分，
                    // 下一词重新用真实坐标起算，分组空格不会把后四位向左推。
                    var box = bounds;
                    if (partial && normalized.Length > 1 && bounds.Width >= normalized.Length)
                    {
                        int left = bounds.X + (int)Math.Floor(bounds.Width * (double)offset / total);
                        offset += Advance(c);
                        int right = bounds.X + (int)Math.Ceiling(bounds.Width * (double)offset / total);
                        box = Rectangle.FromLTRB(left, bounds.Top, right, bounds.Bottom);
                    }
                    if (char.IsWhiteSpace(c)) { continue; }
                    text.Append(partial && c is '–' or '—' or '−' or '‐' ? '-' : c);
                    positions.Add(box);
                }
                previous = word.Bounds;
            }
            if (text.Length > 0) { yield return (text.ToString(), positions.ToArray()); }
        }
    }

    private static int Advance(char value) => value switch
    {
        >= '\u3000' or '@' or 'W' or 'M' or 'm' or 'w' => 10,
        '.' or ':' or '-' or ' ' or 'i' or 'l' or 'I' or 'j' => 3,
        _ => 6
    };

    internal static async Task<IReadOnlyList<Candidate>> ScanAsync(Bitmap image, IReadOnlyList<RedactionRule> rules, CancellationToken token)
    {
        // 长图整张压缩到 OCR 上限会丢失小字。按原图分块，接缝额外带上相邻的一行文字或一串号码，
        // 仅接收中心在本块的结果，避免重叠区重复计数。所有块成功后才由调用方统一写入。
        var bounds = new Rectangle(Point.Empty, image.Size);
        int width = image.Width <= 4000 ? image.Width : 3000;
        int height = image.Height <= 4000 ? image.Height : 3600;
        var numeric = rules.Where(r => r.Enabled && r.Numeric).ToArray();
        var result = new List<Candidate>();
        for (int y = 0; y < image.Height; y += height)
        for (int x = 0; x < image.Width; x += width)
        {
            token.ThrowIfCancellationRequested();
            var area = new Rectangle(x, y, width, height);
            var read = Rectangle.Intersect(bounds, Rectangle.Inflate(area, 500, 160));
            using var tile = read == bounds ? null : image.Clone(read, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var (words, numbers) = await LocalOcr.RecognizeForMasksAsync(tile ?? image, numeric.Length != 0, token).ConfigureAwait(false);
            var hits = Detect(words, read.Size, rules, token);
            if (numbers.Length != 0)
            {
                var extra = Detect(WithLabels(words, numbers), read.Size, numeric, token);
                // 同一位置优先保留首轮坐标。两次识别到的数字不能在位置微差时重复扩张遮盖范围。
                hits = [.. hits, .. extra.Where(hit => !hits.Any(first => first.Bounds.IntersectsWith(hit.Bounds)))];
            }
            foreach (var hit in hits)
            {
                var box = hit.Bounds;
                box.Offset(read.Location);
                if (area.Contains(box.Left + box.Width / 2, box.Top + box.Height / 2))
                {
                    result.Add(hit with { Bounds = box });
                }
            }
        }
        return result;
    }

    private static LocalOcr.Word[][] WithLabels(LocalOcr.Word[][] primary, LocalOcr.Word[][] numbers)
    {
        // 英文补读只取数字，用首轮同一行、紧靠数字左侧的原始词框保留「订单号」「验证码」等中文语境。
        var lines = new List<LocalOcr.Word[]>();
        var fields = primary.SelectMany(row => row.Select((w, i) => (Row: row, End: i + 1, Box: w.Bounds))).ToArray();
        foreach (var line in numbers)
        {
            // 同行可能有多列数字，各自寻找标签。卡号、手机号内部的相邻数字分组仍连续匹配。
            for (int i = 0, end; i < line.Length; i = end)
            {
                var start = line[i].Bounds;
                end = i + 1;
                while (end < line.Length && line[end].Bounds.Left - line[end - 1].Bounds.Right <= start.Height) { end++; }
                var label = fields.Where(f => f.Box.Right <= start.Left + 2 && start.Left - f.Box.Right <= 2 * start.Height &&
                        f.Box.Top < start.Bottom && f.Box.Bottom > start.Top)
                    .OrderByDescending(f => f.Box.Right).FirstOrDefault();
                lines.Add(label.Row == null ? line[i..end] : [.. label.Row[..label.End], .. line[i..end]]);
            }
        }
        return lines.ToArray();
    }

    // 保留左侧菜单的整段预览，只有马赛克菜单的一键操作才按本地规则局部打码。
    internal static IReadOnlyList<Candidate> Find(IReadOnlyList<LocalOcr.Word[]> lines, Size size)
        => Detect(lines, size, null, CancellationToken.None);

    internal static IReadOnlyList<Candidate> Detect(IReadOnlyList<LocalOcr.Word[]> lines, Size size,
        IReadOnlyList<RedactionRule>? rules, CancellationToken token)
    {
        bool partial = rules != null;
        var matchers = rules?.Where(r => r.Enabled).Select(r => (r.Name, Expression: r.Compile(), r.Numeric)).ToArray()
            ?? [("", Patterns, false)];
        if (matchers.Length == 0) { throw new InvalidOperationException("请在「打码规则」中至少启用一条规则。"); }
        var result = new List<Candidate>();
        var seen = new HashSet<Rectangle>();
        foreach (var (raw, positions) in TextRuns(lines, partial))
        {
            string? numeric = null;
            foreach (var (name, expression, digits) in matchers)
            {
                token.ThrowIfCancellationRequested();
                string text = digits ? (numeric ??= RedactionRule.RepairDigits(raw)) : raw;
                FindMatches(name, expression, text, positions);
            }
        }
        return result;

        void FindMatches(string name, Regex expression, string text, Rectangle[] positions)
        {
            bool named = expression.GroupNumberFromName("mask") >= 0;
            foreach (Match match in expression.Matches(text))
            {
                Group part = named ? match.Groups["mask"] : match;
                if (part.Length == 0 || !RedactionRule.Accept(expression, match, text)) { continue; }
                var rect = positions[part.Index];
                for (int i = part.Index + 1; i < part.Index + part.Length; i++)
                {
                    rect = Rectangle.Union(rect, positions[i]);
                }
                int padding = Math.Max(3, (int)Math.Ceiling(rect.Height * .12));
                rect.Inflate(partial ? Math.Max(1, (int)Math.Ceiling(rect.Height * .08)) : padding, padding);
                rect = Rectangle.Intersect(rect, new Rectangle(Point.Empty, size));
                if (rect.Width == 0 || rect.Height == 0 || !seen.Add(rect))
                {
                    continue;
                }
                string kind = partial ? name : match.Groups["id"].Success ? "身份证样式" : match.Groups["phone"].Success ? "手机号" : "邮箱";
                result.Add(new Candidate(kind, rect));
            }
        }
    }

    internal static async Task<int?> ApplyAsync(IWin32Window owner, ScreenshotCanvas canvas, bool automatic, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var rules = automatic ? RedactionRules.Load() : null;
        using var image = canvas.RenderImage();
        long revision = canvas.ContentVersion;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(token);
        // 一键识别期间阻止误按 Enter 复制未打码的原图。识别成功自动关闭，取消时不写入任何候选。
        using Form dialog = automatic ? ProgressWindow(canvas.Font) : new ReviewForm(image, canvas.Font);
        IReadOnlyList<Candidate> found = [];
        Exception? error = null;
        Task recognition = Task.CompletedTask;
        dialog.Shown += (_, _) => recognition = ReadAsync();
        dialog.FormClosing += (_, _) => work.Cancel();
        void CloseForCancellation()
        {
            if (dialog.IsDisposed || !dialog.IsHandleCreated)
            {
                return;
            }
            try
            {
                dialog.BeginInvoke(new Action(() => { if (!dialog.IsDisposed) { dialog.Close(); } }));
            }
            catch (InvalidOperationException) { }
        }
        _ = dialog.Handle;
        using var registration = token.Register(CloseForCancellation);
        bool accepted;
        try
        {
            accepted = WindowVisibility.ShowCaptureDialog(dialog, owner) == DialogResult.OK;
        }
        finally { work.Cancel(); await recognition; }
        if (error != null && !token.IsCancellationRequested) { throw new InvalidOperationException(error.Message); }
        if (accepted && !token.IsCancellationRequested && !canvas.IsDisposed && !canvas.Disposing)
        {
            canvas.Redact(found.Select(c => c.Bounds).ToArray(), revision, mosaic: automatic);
            return found.Count;
        }
        return null;

        async Task ReadAsync()
        {
            try
            {
                if (rules != null)
                {
                    found = await ScanAsync(image, rules, work.Token);
                }
                else
                {
                    var words = await LocalOcr.RecognizeWordsAsync(image, work.Token);
                    found = Find(words, image.Size);
                }
                work.Token.ThrowIfCancellationRequested();
                if (!dialog.IsDisposed)
                {
                    if (dialog is ReviewForm review) { review.Display(found); }
                    else { dialog.DialogResult = DialogResult.OK; }
                }
            }
            catch (OperationCanceledException) when (work.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!dialog.IsDisposed && !work.IsCancellationRequested)
                {
                    if (dialog is ReviewForm review) { review.ShowFailure(ex.GetBaseException().Message); }
                    else
                    {
                        error = ex is RegexMatchTimeoutException ? new InvalidOperationException("规则匹配超时，请简化打码规则。") : ex;
                        dialog.DialogResult = DialogResult.Cancel;
                    }
                }
            }
        }
    }

    private static Form ProgressWindow(Font font)
    {
        var window = new Form
        {
            Text = AppIdentity.Caption("一键打码"), Font = font, BackColor = CaptureStyle.Paper,
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(12)
        };
        var cancel = CaptureStyle.Button("取消", () => window.DialogResult = DialogResult.Cancel);
        cancel.DialogResult = DialogResult.Cancel;
        window.CancelButton = cancel;
        var status = new Label { Text = "正在本机识别选区中的敏感文字…", ForeColor = CaptureStyle.Ink,
            Anchor = AnchorStyles.Left, AutoSize = true, Margin = new Padding(4, 0, 14, 0) };
        window.Controls.Add(CaptureStyle.Row(status, cancel));
        return window;
    }

    private sealed class ReviewForm : Form
    {
        private readonly PictureBox preview;
        private readonly Label status;
        private readonly Button apply;
        public IReadOnlyList<Candidate> Candidates { get; private set; } = Array.Empty<Candidate>();

        public ReviewForm(Bitmap image, Font font)
        {
            SuspendLayout();
            Text = AppIdentity.Caption("隐私遮盖预览");
            Font = font;
            // 窗体和底栏统一按 96 DPI 布局，避免高缩放下只有文字放大，挤掉核对提示。
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(710, 465);
            MinimumSize = new Size(490, 290);
            ShowInTaskbar = false;
            preview = new PictureBox { Dock = DockStyle.Fill, Image = image, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.FromArgb(39, 42, 49), AccessibleName = "候选区域预览" };
            preview.Paint += PaintBoxes;
            status = new Label { Dock = DockStyle.Fill, AutoSize = true, Text = "正在本机查找手机号、邮箱和身份证样式…", AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
            Button ActionButton(string text, DialogResult result) => new()
            {
                Text = text, DialogResult = result, Anchor = AnchorStyles.Right, MinimumSize = new Size(75, 30),
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
            };
            apply = ActionButton("确认遮盖", DialogResult.OK);
            apply.Enabled = false;
            var cancel = ActionButton("取消", DialogResult.Cancel);
            // 窗口收窄时由核对提示撑高底栏，两个操作始终保留在右侧。
            var footer = new TableLayoutPanel
            {
                Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(0, 61), Padding = new Padding(10, 6, 8, 6), ColumnCount = 3, RowCount = 1
            };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.Controls.AddRange([status, apply, cancel]);
            Controls.Add(preview);
            Controls.Add(footer);
            CancelButton = cancel;
            ResumeLayout(true);
            var area = Screen.FromPoint(MousePosition).WorkingArea;
            Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        }
        public void Display(IReadOnlyList<Candidate> found)
        {
            Candidates = found;
            apply.Enabled = found.Count > 0;
            if (found.Count > 0)
            {
                apply.Text = $"确认遮盖 {found.Count} 处";
                status.Text = string.Join("、", found.GroupBy(c => c.Kind).Select(g => $"{g.Key} {g.Count()} 处")) +
                    Environment.NewLine + "请核对框选位置，并检查未识别的信息。";
            }
            else
            {
                status.Text = "未找到符合样式的区域。请自行检查画面，以防漏检。";
            }
            preview.Invalidate();
        }
        public void ShowFailure(string error)
        {
            status.Text = "识别失败：" + error;
        }
        private void PaintBoxes(object? sender, PaintEventArgs e)
        {
            var image = preview.Image;
            if (image == null)
            {
                return;
            }
            float scale = Math.Min(preview.ClientSize.Width / (float)image.Width, preview.ClientSize.Height / (float)image.Height);
            float left = (preview.ClientSize.Width - image.Width * scale) / 2, top = (preview.ClientSize.Height - image.Height * scale) / 2;
            using var fill = new SolidBrush(Color.FromArgb(70, 255, 126, 33));
            using var border = new Pen(Color.FromArgb(255, 125, 26), Math.Max(2, DeviceDpi / 48f)) { Alignment = PenAlignment.Inset };
            foreach (var item in Candidates)
            {
                var r = item.Bounds;
                float x = left + r.X * scale, y = top + r.Y * scale, w = r.Width * scale, h = r.Height * scale;
                e.Graphics.FillRectangle(fill, x, y, w, h);
                e.Graphics.DrawRectangle(border, x, y, w, h);
            }
        }
    }
}
