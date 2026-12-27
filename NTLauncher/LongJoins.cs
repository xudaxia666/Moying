using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace NTLauncher;

internal static partial class LongScreenshot
{
    internal sealed partial class ScrollDocument
    {
        // 正文仍只保存不重复的片段。为还原固定页头、页脚及动态内容，撤销另存最近的完整视口并限制总像素。
        private const long BackupPixels = 40_000_000;
        internal sealed record Junction(Bitmap Previous, int Start, int Shift, int Seam);
        private readonly LinkedList<Junction> backups = new();
        internal Junction? Last => backups.Last?.Value;
        internal Bitmap Tail => tail ?? throw new ObjectDisposedException(nameof(ScrollDocument));
        internal int TailStart => tailStart;
        internal int Revision { get; private set; }

        private void ReleaseBackups()
        {
            foreach (var j in backups) { j.Previous.Dispose(); }
            backups.Clear();
        }

        internal bool UndoLast()
        {
            if (Last is not { } link) { return false; }
            backups.RemoveLast();
            pieces[^1].Dispose();
            pieces.RemoveAt(pieces.Count - 1);
            Tail.Dispose();
            tail = link.Previous;
            tailStart = link.Start;
            total -= link.Shift;
            Revision++;
            return true;
        }

        internal bool Join(Bitmap next, bool across, int shift, int seam, bool replace, out string message)
        {
            int length = across ? next.Width : next.Height;
            int breadth = across ? next.Height : next.Width;
            var prior = replace ? Last : null;
            int start = prior?.Start ?? tailStart;
            if (next.Size != Tail.Size || (pieces.Count > 0 && across != horizontal) ||
                replace && (prior == null || !ReferenceEquals(next, tail)) ||
                shift < 1 || shift > length || seam < 0 || seam > length - shift || shift + seam <= start)
            {
                message = "接缝超出可用范围，请调整。";
                return false;
            }
            int newLength = (pieces.Count == 0 ? length : total) + shift - (prior?.Shift ?? 0);
            if (newLength > MaxLength || (long)newLength * breadth > MaxPixels || !replace && pieces.Count >= 511)
            {
                message = "已到单张长图上限，请完成当前图。";
                return false;
            }
            var bounds = across ? new Rectangle(start, 0, shift + seam - start, breadth) :
                new Rectangle(0, start, breadth, shift + seam - start);
            var source = prior?.Previous ?? Tail;
            var slice = source.Clone(bounds, PixelFormat.Format32bppArgb);
            var junction = new Junction(source, start, shift, seam);
            if (replace)
            {
                pieces[^1].Dispose();
                pieces[^1] = slice;
                backups.Last!.Value = junction;
            }
            else
            {
                try { tail = next.Clone(new Rectangle(Point.Empty, next.Size), PixelFormat.Format32bppArgb); }
                catch { slice.Dispose(); throw; }
                pieces.Add(slice);
                backups.AddLast(junction);
                while (backups.Count > 1 && (long)backups.Count * length * breadth > BackupPixels)
                {
                    backups.First!.Value.Previous.Dispose();
                    backups.RemoveFirst();
                }
            }
            tailStart = seam;
            total = newLength;
            horizontal = across;
            Revision++;
            message = $"已拼接 {Count} 段 · {Size.Width} × {Size.Height} 像素";
            return true;
        }

        internal void DrawPreview(Graphics g, Rectangle area)
        {
            // 不反复合成整图。各段共用相同的原图边界取整，避免缩图时累加误差。
            int length = horizontal ? Size.Width : Size.Height;
            int span = horizontal ? area.Width : area.Height;
            int pos = 0;
            g.InterpolationMode = InterpolationMode.Bilinear;
            void Draw(Bitmap image, int start)
            {
                int size = (horizontal ? image.Width : image.Height) - start;
                int a = (int)Math.Round(pos * (double)span / length);
                pos += size;
                int b = (int)Math.Round(pos * (double)span / length);
                if (b <= a) { return; }
                var dest = horizontal ? new Rectangle(area.X + a, area.Y, b - a, area.Height)
                    : new Rectangle(area.X, area.Y + a, area.Width, b - a);
                var src = horizontal ? new Rectangle(start, 0, size, image.Height) : new Rectangle(0, start, image.Width, size);
                g.DrawImage(image, dest, src, GraphicsUnit.Pixel);
            }
            foreach (var piece in pieces) { Draw(piece, 0); }
            Draw(Tail, tailStart);
        }
    }
}
