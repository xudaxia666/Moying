using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace NTLauncher;

internal enum CutMode { None, Crop, Rows, Columns }

internal sealed partial class ScreenshotCanvas
{
    private readonly Stack<Mark> redo = new();
    private sealed class FrameChange(int radius, bool shadow) : Mark
    {
        public int Radius { get; } = radius;
        public bool Shadow { get; } = shadow;
        protected override void Paint(Graphics graphics) { }
    }

    internal event Action<int, bool>? FrameRestored;
    internal void RecordFrame(int radius, bool shadow)
    {
        var old = history.OfType<FrameChange>().LastOrDefault();
        if ((old?.Radius ?? 0) == radius && (old?.Shadow ?? false) == shadow) { return; }
        // 外观独立于正文，只在最后导出时合成，不能反复把阴影边距算入裁剪或 OCR。
        history.Add(new FrameChange(radius, shadow));
        redo.Clear();
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RestoreFrame()
    {
        var old = history.OfType<FrameChange>().LastOrDefault();
        FrameRestored?.Invoke(old?.Radius ?? 0, old?.Shadow ?? false);
    }
    private bool HasCuts => history.Any(m => m is ImageCut);
    internal bool IsDocument => viewScale.HasValue;

    // 只记录被删去的区间。续截时，旧图末端被裁掉的内容不会重新出现，新追加的行或列仍保留。
    private readonly record struct AxisCut(int Start, int GapAt, int Gap)
    {
        public int Removed => Start + Gap;
        public int Forward(int n) => Math.Max(0, n - Start - Math.Clamp(n - GapAt, 0, Gap));
        public int Back(int n) => n + Start + (n + Start >= GapAt ? Gap : 0);
        public IEnumerable<(int Source, int Destination, int Length)> Spans(int length)
        {
            if (GapAt > Start) { yield return (Start, 0, GapAt - Start); }
            if (GapAt + Gap < length) { yield return (GapAt + Gap, GapAt - Start, length - GapAt - Gap); }
        }
    }

    private sealed class ImageCut(CutMode mode, Rectangle selection, Size size) : Mark
    {
        private readonly AxisCut x = mode switch
        {
            CutMode.Crop => new(selection.Left, selection.Right, size.Width - selection.Right),
            CutMode.Columns => new(0, selection.Left, selection.Width),
            _ => default
        };
        private readonly AxisCut y = mode switch
        {
            CutMode.Crop => new(selection.Top, selection.Bottom, size.Height - selection.Bottom),
            CutMode.Rows => new(0, selection.Top, selection.Height),
            _ => default
        };

        internal Rectangle ToSource(Rectangle r) => new(x.Back(r.Left), y.Back(r.Top), r.Width, r.Height);
        internal Rectangle Forward(Rectangle r) => Rectangle.FromLTRB(x.Forward(r.Left), y.Forward(r.Top), x.Forward(r.Right), y.Forward(r.Bottom));

        internal Bitmap Apply(Bitmap image)
        {
            var result = new Bitmap(image.Width - x.Removed, image.Height - y.Removed, PixelFormat.Format32bppArgb);
            try
            {
                using var g = Graphics.FromImage(result);
                g.CompositingMode = CompositingMode.SourceCopy;
                foreach (var row in y.Spans(image.Height))
                foreach (var col in x.Spans(image.Width))
                {
                    g.SetClip(new Rectangle(col.Destination, row.Destination, col.Length, row.Length));
                    g.DrawImageUnscaled(image, col.Destination - col.Source, row.Destination - row.Source);
                }
                return result;
            }
            catch { result.Dispose(); throw; }
        }
        protected override void Paint(Graphics graphics) { }
    }

    // 替换原位笔迹，保持层次。移动或删除的历史只保存两个对象引用，不为每一步缓存整张长图。
    private sealed class StrokeChange(int index, Stroke before, Mark after) : Mark
    {
        public int Index => index;
        public Stroke Before => before;
        public Mark After => after;
        protected override void Paint(Graphics graphics) { }
    }

    private sealed class DeletedStroke : Mark
    {
        protected override void Paint(Graphics graphics) { }
    }

    private Rectangle CurrentBounds(Mark layer, Rectangle bounds)
    {
        for (int i = history.IndexOf(layer) + 1; i < history.Count; i++)
        {
            if (history[i] is ImageCut cut) { bounds = cut.Forward(bounds); }
        }
        return bounds;
    }

    // 裁剪前的打码和标注在当时的坐标系里合成，再按顺序执行裁剪。跨接缝的遮盖也不会错位。
    private Bitmap RenderLayers(Watermark? visible)
    {
        var result = (Bitmap)original.Clone();
        try
        {
            if (!HasCuts)
            {
                using var graphics = Graphics.FromImage(result);
                Replay(graphics, visible);
                return result;
            }
            int from = history.FindLastIndex(m => m is ClearMark) + 1;
            for (int i = 0; i < history.Count; i++)
            {
                if (history[i] is ImageCut cut)
                {
                    var next = cut.Apply(result);
                    result.Dispose();
                    result = next;
                }
                else if (i >= from && (history[i] is not Watermark || ReferenceEquals(history[i], visible)))
                {
                    using var g = Graphics.FromImage(result);
                    history[i].Draw(g);
                }
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private void ApplyDocumentChange(Mark mark, bool replay = false)
    {
        if (mark is StrokeChange change) { history[change.Index] = change.After; }
        if (mark is RemoveRedaction removal) { removal.Apply(); }
        history.Add(mark);
        try
        {
            if (mark is ImageCut cut)
            {
                var next = cut.Apply(rendered);
                rendered.Dispose();
                rendered = next;
            }
            else if (mark is FrameChange) { RestoreFrame(); }
            else { Rebuild(); }
        }
        catch
        {
            history.RemoveAt(history.Count - 1);
            if (mark is StrokeChange edit) { history[edit.Index] = edit.Before; }
            if (mark is RemoveRedaction removed) { removed.Restore(); }
            throw;
        }
        if (!replay) { redo.Clear(); }
        if (mark is Watermark watermark) { Settings = Settings with { Watermark = watermark.Style }; }
        ContentVersion++;
        Invalidate();
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void Redo()
    {
        EndText(true);
        if (!CanRedo) { return; }
        DiscardGesture();
        ClearDocumentSelection();
        ResetErasePointer();
        var mark = redo.Pop();
        try { ApplyDocumentChange(mark, true); }
        catch { redo.Push(mark); throw; }
    }

    internal void ReplaceLongImage(Bitmap image)
    {
        EndText(true);
        CommitWatermark();
        ClearDocumentSelection();
        ResetErasePointer();
        var previous = original;
        original = CopyPixels(image);
        Bitmap next;
        try { next = RenderLayers(VisibleWatermark()); }
        catch { original.Dispose(); original = previous; throw; }
        previous.Dispose();
        rendered.Dispose();
        rendered = next;
        ContentVersion++;
        Invalidate();
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    internal bool ApplyCut(CutMode mode, Rectangle selection)
    {
        var r = Rectangle.Intersect(selection, new Rectangle(Point.Empty, PixelSize));
        if (mode == CutMode.None || r.Width < 1 || r.Height < 1 ||
            mode == CutMode.Rows && r.Height == rendered.Height ||
            mode == CutMode.Columns && r.Width == rendered.Width ||
            mode == CutMode.Crop && r.Size == PixelSize) { return false; }
        EndText(true);
        CommitWatermark();
        ClearDocumentSelection();
        Commit(new ImageCut(mode, r, PixelSize));
        return true;
    }
}
