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

    internal static IReadOnlyList<Candidate> Find(IReadOnlyList<LocalOcr.Word[]> lines, Size size)
    {
        var result = new List<Candidate>();
        var seen = new HashSet<Rectangle>();
        foreach (var line in lines)
        {
            var text = new StringBuilder();
            var positions = new List<Rectangle>();
            Rectangle? previous = null;
            foreach (var word in line)
            {
                // OCR 往往把邮箱标点与数字分成多个词；仅连接同一行邻近的词，避免横跨表格栏位。
                if (previous is Rectangle last && word.Bounds.Left - last.Right > Math.Max(last.Height, word.Bounds.Height))
                {
                    text.Append('\u001f');
                    positions.Add(Rectangle.Empty);
                }
                foreach (char c in word.Text.Normalize(NormalizationForm.FormKC))
                {
                    if (char.IsWhiteSpace(c))
                    {
                        continue;
                    }
                    text.Append(c);
                    positions.Add(word.Bounds);
                }
                previous = word.Bounds;
            }
            foreach (Match match in Patterns.Matches(text.ToString()))
            {
                var rect = positions[match.Index];
                for (int i = match.Index + 1; i < match.Index + match.Length; i++)
                {
                    rect = Rectangle.Union(rect, positions[i]);
                }
                int padding = Math.Max(3, (int)Math.Ceiling(rect.Height * .12));
                rect.Inflate(padding, padding);
                rect = Rectangle.Intersect(rect, new Rectangle(Point.Empty, size));
                if (rect.Width == 0 || rect.Height == 0 || !seen.Add(rect))
                {
                    continue;
                }
                string kind = match.Groups["id"].Success ? "身份证样式" : match.Groups["phone"].Success ? "手机号" : "邮箱";
                result.Add(new Candidate(kind, rect));
            }
        }
        return result;
    }

    internal static async Task ApplyAsync(IWin32Window owner, ScreenshotCanvas canvas, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var image = canvas.RenderImage();
        long revision = canvas.ContentVersion;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var dialog = new ReviewForm(image, canvas.Font);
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
        // 在获取用户确认之前始终保留原图，所有候选只绘在预览窗口。
        _ = dialog.Handle;
        using var registration = token.Register(CloseForCancellation);
        bool accepted;
        try
        {
            accepted = dialog.ShowDialog(owner) == DialogResult.OK;
        }
        finally { work.Cancel(); await recognition; }
        if (accepted && !token.IsCancellationRequested && !canvas.IsDisposed && !canvas.Disposing)
        {
            canvas.Redact(dialog.Candidates.Select(c => c.Bounds).ToArray(), revision);
        }

        async Task ReadAsync()
        {
            try
            {
                var words = await LocalOcr.RecognizeWordsAsync(image, work.Token);
                work.Token.ThrowIfCancellationRequested();
                if (!dialog.IsDisposed)
                {
                    dialog.Display(Find(words, image.Size));
                }
            }
            catch (OperationCanceledException) when (work.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!dialog.IsDisposed && !work.IsCancellationRequested)
                {
                    dialog.ShowFailure(ex.GetBaseException().Message);
                }
            }
        }
    }

    private sealed class ReviewForm : Form
    {
        private readonly PictureBox preview;
        private readonly Label status;
        private readonly Button apply;
        public IReadOnlyList<Candidate> Candidates { get; private set; } = Array.Empty<Candidate>();

        public ReviewForm(Bitmap image, Font font)
        {
            Text = AppIdentity.Caption("隐私遮盖预览");
            Font = font;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(710, 465);
            MinimumSize = new Size(490, 290);
            ShowInTaskbar = false;
            preview = new PictureBox { Dock = DockStyle.Fill, Image = image, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.FromArgb(39, 42, 49), AccessibleName = "候选区域预览" };
            preview.Paint += PaintBoxes;
            status = new Label { Dock = DockStyle.Fill, Text = "正在本机查找手机号、邮箱和身份证样式…", AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
            apply = new Button { Text = "确认遮盖", AutoSize = true, Enabled = false, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false };
            buttons.Controls.AddRange(new Control[] { apply, cancel });
            var footer = new Panel { Dock = DockStyle.Bottom, Height = Math.Max(61, Font.Height * 2 + 15), Padding = new Padding(10, 10, 8, 5) };
            footer.Controls.Add(status);
            footer.Controls.Add(buttons);
            Controls.Add(preview);
            Controls.Add(footer);
            CancelButton = cancel;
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
