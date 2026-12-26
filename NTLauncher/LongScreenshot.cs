using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace NTLauncher;

internal static partial class LongScreenshot
{
    internal static void Start(Rectangle region, Bitmap first, Action<Bitmap> completed, Action? closed = null,
        Action<Bitmap>? edit = null, UiFontSize uiFontSize = UiFontSize.Standard, ScreenshotArchive? archive = null)
    {
        ScrollWindow? window = null;
        try
        {
            if (region.Size != first.Size)
            {
                throw new ArgumentException("选区像素尺寸已变化，请重新框选。");
            }
            window = new ScrollWindow(region, first, completed, closed, edit, UiFonts.For(uiFontSize)) { Archive = archive };
            window.Show();
        }
        catch
        {
            if (window == null)
            {
                closed?.Invoke();
            }
            else
            {
                window.Dispose();
            }
            throw;
        }
    }

    internal sealed class ScrollDocument : IDisposable
    {
        private const long MaxPixels = 32_000_000;
        private const int MaxLength = 32760;
        private readonly List<Bitmap> pieces = new();
        private Bitmap? tail;
        private int tailStart;
        private int total;
        private bool horizontal;
        internal int Count => pieces.Count + 1;
        internal Size Size => tail == null ? Size.Empty : pieces.Count == 0 ? tail.Size : horizontal ? new Size(total, tail.Height) : new Size(tail.Width, total);

        public ScrollDocument(Bitmap first)
        {
            if ((long)first.Width * first.Height > MaxPixels || Math.Max(first.Width, first.Height) > MaxLength)
            {
                throw new ArgumentException("选区过大，请缩小后重试。");
            }
            tail = first.Clone(new Rectangle(Point.Empty, first.Size), PixelFormat.Format32bppArgb);
        }

        internal bool TryAppend(Bitmap next, bool across, out string message)
        {
            Bitmap previous = tail ?? throw new ObjectDisposedException(nameof(ScrollDocument));
            if (next.Size != previous.Size || (pieces.Count > 0 && horizontal != across))
            {
                message = "尺寸或方向已变化，现有图未更改。";
                return false;
            }
            int length = across ? next.Width : next.Height;
            int breadth = across ? next.Height : next.Width;
            int shift = FindShift(previous, next, across);
            if (shift <= 0)
            {
                message = shift == 0 ? "画面尚未滚动，请滚动后再追加。" : "未找到可靠重叠，请回滚一些再追加。";
                return false;
            }
            int newLength = (pieces.Count == 0 ? length : total) + shift;
            if (newLength > MaxLength || (long)newLength * breadth > MaxPixels || pieces.Count >= 511)
            {
                message = "已到单张长图上限，请完成当前图。";
                return false;
            }
            // 接缝放在重叠区中间，保留首段顶部和末段底部，避免在接缝处重复固定页眉、页脚。
            int seam = (length - shift) / 2;
            int cut = shift + seam;
            var bounds = across ? new Rectangle(tailStart, 0, cut - tailStart, breadth) : new Rectangle(0, tailStart, breadth, cut - tailStart);
            Bitmap nextTail = next.Clone(new Rectangle(Point.Empty, next.Size), PixelFormat.Format32bppArgb);
            try
            {
                pieces.Add(previous.Clone(bounds, PixelFormat.Format32bppArgb));
            }
            catch { nextTail.Dispose(); throw; }
            previous.Dispose();
            tail = nextTail;
            tailStart = seam;
            total = newLength;
            horizontal = across;
            message = $"已拼接 {pieces.Count + 1} 段 · {(across ? total : breadth)} × {(across ? breadth : total)} 像素";
            return true;
        }

        internal Bitmap Render()
        {
            Bitmap last = tail ?? throw new ObjectDisposedException(nameof(ScrollDocument));
            if (pieces.Count == 0)
            {
                return last.Clone(new Rectangle(Point.Empty, last.Size), PixelFormat.Format32bppArgb);
            }
            var result = new Bitmap(horizontal ? total : last.Width, horizontal ? last.Height : total, PixelFormat.Format32bppArgb);
            try
            {
                using var g = Graphics.FromImage(result);
                g.CompositingMode = CompositingMode.SourceCopy;
                int pos = 0;
                foreach (var piece in pieces)
                {
                    g.DrawImageUnscaled(piece, horizontal ? pos : 0, horizontal ? 0 : pos);
                    pos += horizontal ? piece.Width : piece.Height;
                }
                g.SetClip(horizontal ? new Rectangle(pos, 0, total - pos, last.Height) : new Rectangle(0, pos, last.Width, total - pos));
                g.DrawImageUnscaled(last, horizontal ? pos - tailStart : 0, horizontal ? 0 : pos - tailStart);
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        private const int Bands = 8;
        private static int FindShift(Bitmap oldImage, Bitmap newImage, bool horizontal)
        {
            int length = horizontal ? oldImage.Width : oldImage.Height;
            if (length < 32)
            {
                return -1;
            }
            var old = Signatures(oldImage, horizontal);
            var next = Signatures(newImage, horizontal);
            if (old.AsSpan().SequenceEqual(next))
            {
                return 0;
            }
            int margin = Math.Max(2, length / 10);
            int minimumOverlap = Math.Max(12, (length - margin * 2) / 8);
            int maxShift = length - 2 * margin - minimumOverlap;
            var votes = new int[maxShift + 1];
            for (int band = 0; band < Bands; band++)
            {
                var unique = new Dictionary<ulong, int>();
                for (int i = margin; i < length - margin; i++)
                {
                    ulong signature = Triplet(old, i, band);
                    if (!unique.TryAdd(signature, i))
                    {
                        unique[signature] = -1;
                    }
                }
                for (int i = margin; i < length - margin; i++)
                {
                    if (unique.TryGetValue(Triplet(next, i, band), out int previous) && previous > i && previous - i <= maxShift)
                    {
                        votes[previous - i]++;
                    }
                }
            }
            // 只采信可定位的纹理，单色块、重复表格线和多个同样可信的位置均不能用来推断滚动量。
            int best = -1, bestVotes = 0;
            foreach (int d in Enumerable.Range(1, maxShift).OrderByDescending(d => votes[d]).Take(6))
            {
                if (votes[d] < 4)
                {
                    break;
                }
                int matched = 0, informative = 0;
                for (int i = margin; i < length - margin - d; i++)
                {
                    for (int b = 0; b < Bands; b++)
                    {
                        int a = (i + d) * Bands + b, n = i * Bands + b;
                        if (old[a] == old[a - Bands] && next[n] == next[n - Bands])
                        {
                            continue;
                        }
                        informative++;
                        if (old[a] == next[n] && old[a - Bands] == next[n - Bands])
                        {
                            matched++;
                        }
                    }
                }
                if (informative < 8 || (long)matched * 100 < (long)informative * 82)
                {
                    continue;
                }
                if (best == -1)
                {
                    best = d;
                    bestVotes = votes[d];
                }
                else if ((long)votes[d] * 4 >= (long)bestVotes * 3)
                {
                    return -1;
                }
            }
            return best;
        }

        private static ulong Triplet(ulong[] rows, int i, int band) =>
            unchecked((rows[(i - 1) * Bands + band] * 1099511628211UL ^ rows[i * Bands + band]) * 1099511628211UL ^ rows[(i + 1) * Bands + band]);

        private static ulong[] Signatures(Bitmap image, bool horizontal)
        {
            int axis = horizontal ? image.Width : image.Height;
            int cross = horizontal ? image.Height : image.Width;
            var hashes = new ulong[axis * Bands];
            var row = new int[image.Width];
            const int samples = 64;
            var points = Enumerable.Range(0, samples).Select(i => (int)(((long)i * 2 + 1) * cross / (samples * 2))).ToArray();
            var data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                if (horizontal)
                {
                    for (int i = 0; i < samples; i++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, points[i] * data.Stride), row, 0, row.Length);
                        for (int x = 0; x < axis; x++)
                        {
                            Add(hashes, x * Bands + i / 8, row[x]);
                        }
                    }
                }
                else
                {
                    for (int y = 0; y < axis; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                        for (int i = 0; i < samples; i++)
                        {
                            Add(hashes, y * Bands + i / 8, row[points[i]]);
                        }
                    }
                }
                return hashes;
            }
            finally { image.UnlockBits(data); }
        }

        private static void Add(ulong[] hashes, int index, int argb) =>
            hashes[index] = unchecked((hashes[index] ^ (uint)(argb & 0x00FCFCFC)) * 1099511628211UL);

        public void Dispose()
        {
            tail?.Dispose();
            tail = null;
            foreach (var piece in pieces)
            {
                piece.Dispose();
            }
            pieces.Clear();
        }
    }
}
