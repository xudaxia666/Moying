using System.Drawing.Imaging;

namespace NTLauncher;

internal static partial class LocalOcr
{
    private static bool NeedsTiles(Size size) => size.Width > 4000 || size.Height > 4000;

    // 预览、翻译、隐私遮盖共用原图分块规则。读取区域带上下文，正文区域决定归属，不能用字符串去重重复的表格行。
    internal static IEnumerable<(Rectangle Area, Rectangle Read)> Tiles(Size size)
    {
        var bounds = new Rectangle(Point.Empty, size);
        int width = size.Width <= 4000 ? size.Width : 3000;
        int height = size.Height <= 4000 ? size.Height : 3600;
        for (int y = 0; y < size.Height; y += height)
        for (int x = 0; x < size.Width; x += width)
        {
            var area = new Rectangle(x, y, width, height);
            yield return (area, Rectangle.Intersect(bounds, Rectangle.Inflate(area, 500, 160)));
        }
    }

    private sealed record TextPart(string Text, Word[] Words, Rectangle Box, int Column);

    private static async Task<List<TextPart>> ReadLongAsync(Bitmap image, bool review, CancellationToken token)
    {
        var parts = new List<TextPart>();
        foreach (var (area, read) in Tiles(image.Size))
        {
            token.ThrowIfCancellationRequested();
            using var tile = image.Clone(read, PixelFormat.Format32bppArgb);
            var geometry = await RunAsync(tile, token, reviewEnglish: review, readNumbers: review).ConfigureAwait(false);
            var mapped = MapWords(geometry, tile.Size);
            var numbers = geometry.Numbers is { } digits && double.IsFinite(digits.Angle)
                ? MapWords(digits, tile.Size).SelectMany(row => row).ToArray() : [];
            for (int i = 0; i < mapped.Length; i++)
            {
                if (mapped[i].Length == 0) { continue; }
                var line = mapped[i];
                string text = LineText(geometry.Lines[i]);
                if (review && numbers.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || char.IsWhiteSpace(c)) &&
                    text.Count(char.IsAsciiLetter) <= (line.Length > 1 ? 1 : 0))
                {
                    // 中文模型有时把一串号码拆成带单个字母的碎片。仅使用位置相符且包含首轮全部数字的整词，不推算缺失数字。
                    var box = line.Select(w => w.Bounds).Aggregate(Rectangle.Union);
                    var matches = numbers.Where(n => n.Bounds.IntersectsWith(box) && n.Text.All(char.IsAsciiDigit) &&
                        Math.Abs(n.Bounds.Left - box.Left) <= box.Height && Math.Abs(n.Bounds.Right - box.Right) <= box.Height).ToArray();
                    string primary = string.Concat(text.Where(char.IsAsciiDigit));
                    if (matches.Length == 1 && primary.Length >= 4 && matches[0].Text.Length >= 8 && matches[0].Text.Length > primary.Length &&
                        IsSubsequence(primary, matches[0].Text))
                    {
                        line = matches;
                        text = matches[0].Text;
                    }
                }
                var words = new List<Word>();
                foreach (var word in line)
                {
                    var b = word.Bounds;
                    b.Offset(read.Location);
                    if (area.Contains(b.X + b.Width / 2, b.Y + b.Height / 2)) { words.Add(new Word(word.Text, b)); }
                }
                if (words.Count == 0) { continue; }
                if (words.Count != line.Length) { text = string.Join(" ", words.Select(w => w.Text)); }
                parts.Add(new TextPart(text, words.ToArray(), words.Select(w => w.Bounds).Aggregate(Rectangle.Union), area.Left));
            }
        }
        token.ThrowIfCancellationRequested();
        var rows = new List<TextPart>();
        foreach (var part in parts.OrderBy(r => r.Box.Top).ThenBy(r => r.Box.Left))
        {
            int index = rows.FindLastIndex(row =>
                Math.Abs((row.Box.Top + row.Box.Bottom) - (part.Box.Top + part.Box.Bottom)) <= Math.Max(row.Box.Height, part.Box.Height) &&
                (row.Column != part.Column || row.Box.IntersectsWith(part.Box) && row.Text == part.Text));
            if (index < 0) { rows.Add(part); continue; }
            var prior = rows[index];
            if (prior.Text == part.Text && prior.Box.IntersectsWith(part.Box)) { continue; }
            var (a, b) = prior.Box.Left < part.Box.Left ? (prior, part) : (part, prior);
            rows[index] = new TextPart(a.Text + " " + b.Text, [.. a.Words, .. b.Words],
                Rectangle.Union(a.Box, b.Box), b.Column);
        }
        return rows;
    }

    private static bool IsSubsequence(string text, string candidate)
    {
        int seen = 0;
        foreach (char c in candidate)
        {
            if (c == text[seen] && ++seen == text.Length) { return true; }
        }
        return false;
    }
}
