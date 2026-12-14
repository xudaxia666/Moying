using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace NTLauncher;

internal enum InkTool { Pen = 0, Arrow = 1, Rectangle = 2 }

internal sealed class RecordingInk : Form
{
    private sealed record Stroke(InkTool Tool, List<Point> Points);
    private readonly List<Stroke> strokes = new();
    private Bitmap? inkSurface;
    private int surfaceDpi;
    private InputSurface? input;
    private Stroke? current;
    private InkTool tool;

    public RecordingInk(Rectangle bounds)
    {
        Text = AppIdentity.Caption("录屏标注");
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Color.Fuchsia;
        TransparencyKey = BackColor;
        DoubleBuffered = true;
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get { var p = base.CreateParams; p.ExStyle |= 0x20 | 0x08000000; return p; }
    }

    public void BeginDrawing(InkTool selected)
    {
        tool = selected;
        if (!Visible)
        {
            Show();
        }
        if (input == null || input.IsDisposed)
        {
            input = new InputSurface(Bounds, this);
            input.Show();
        }
        input.Activate();
    }

    public void Undo()
    {
        if (current != null)
        {
            current = null;
        }
        else if (strokes.Count > 0)
        {
            strokes.RemoveAt(strokes.Count - 1);
        }
        else
        {
            return;
        }
        ResetSurface();
    }
    public void ClearInk()
    {
        strokes.Clear();
        current = null;
        ResetSurface();
    }
    private void ResetSurface()
    {
        inkSurface?.Dispose();
        inkSurface = null;
        Invalidate();
    }

    private float InkWidth => Math.Max(3, DeviceDpi / 24f);
    private Pen CreatePen() => new(Color.FromArgb(255, 64, 54), InkWidth)
    {
        StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
    };

    private Bitmap Surface()
    {
        if (inkSurface?.Size == ClientSize && surfaceDpi == DeviceDpi)
        {
            return inkSurface;
        }
        inkSurface?.Dispose();
        inkSurface = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppPArgb);
        surfaceDpi = DeviceDpi;
        using var g = Graphics.FromImage(inkSurface);
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = CreatePen();
        // 历史笔迹只在撤销、尺寸或 DPI 变化时回放。拖动时直接把新线段追加到缓存。
        foreach (var stroke in strokes)
        {
            DrawStroke(g, pen, stroke);
        }
        if (current is { Tool: InkTool.Pen })
        {
            DrawStroke(g, pen, current);
        }
        return inkSurface;
    }

    private static void DrawStroke(Graphics g, Pen pen, Stroke stroke)
    {
        var points = stroke.Points;
        Point first = points[0], last = points[^1];
        switch (stroke.Tool)
        {
            case InkTool.Pen:
                for (int i = 1; i < points.Count; i++)
                {
                    g.DrawLine(pen, points[i - 1], points[i]);
                }
                break;
            case InkTool.Rectangle:
                g.DrawRectangle(pen, Math.Min(first.X, last.X), Math.Min(first.Y, last.Y),
                    Math.Abs(last.X - first.X), Math.Abs(last.Y - first.Y));
                break;
            case InkTool.Arrow:
                using (var arrow = (Pen)pen.Clone())
                using (var head = new AdjustableArrowCap(4, 5, true))
                {
                    arrow.CustomEndCap = head;
                    g.DrawLine(arrow, first, last);
                }
                break;
        }
    }

    private void InvalidateSegment(Point a, Point b, InkTool kind)
    {
        var bounds = Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
            Math.Max(a.X, b.X) + 1, Math.Max(a.Y, b.Y) + 1);
        int pad = (int)Math.Ceiling(InkWidth * (kind == InkTool.Arrow ? 6 : 1)) + 2;
        var outer = Rectangle.Inflate(bounds, pad, pad);
        var inner = Rectangle.Inflate(bounds, -pad, -pad);
        if (kind == InkTool.Rectangle && inner.Width > 0 && inner.Height > 0)
        {
            using var outline = new Region(outer);
            outline.Exclude(inner);
            Invalidate(outline);
        }
        else
        {
            Invalidate(outer);
        }
    }
    private void MoveStroke(Point point)
    {
        if (current == null || current.Points[^1] == point)
        {
            return;
        }
        var points = current.Points;
        var last = points[^1];
        if (current.Tool == InkTool.Pen)
        {
            using var g = Graphics.FromImage(Surface());
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = CreatePen();
            g.DrawLine(pen, last, point);
            points.Add(point);
            InvalidateSegment(last, point, InkTool.Pen);
        }
        else
        {
            // 拉伸形状时旧轮廓也要擦除，底下的笔迹直接从缓存恢复。
            InvalidateSegment(points[0], last, current.Tool);
            points[^1] = point;
            InvalidateSegment(points[0], point, current.Tool);
        }
    }

    private void EndStroke()
    {
        if (current == null)
        {
            return;
        }
        if (current.Tool != InkTool.Pen)
        {
            using var g = Graphics.FromImage(Surface());
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = CreatePen();
            DrawStroke(g, pen, current);
            InvalidateSegment(current.Points[0], current.Points[^1], current.Tool);
        }
        strokes.Add(current);
        current = null;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (strokes.Count == 0 && current == null)
        {
            return;
        }
        var clip = Rectangle.Intersect(e.ClipRectangle, ClientRectangle);
        if (clip.Width <= 0 || clip.Height <= 0)
        {
            return;
        }
        var g = e.Graphics;
        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(Surface(), clip, clip, GraphicsUnit.Pixel);
        if (current is { Tool: not InkTool.Pen })
        {
            g.CompositingMode = CompositingMode.SourceOver;
            g.PixelOffsetMode = PixelOffsetMode.Default;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = CreatePen();
            DrawStroke(g, pen, current);
        }
    }

    // 单独接收鼠标输入，结束绘制后立即交还鼠标；保留下来的笔迹可随屏幕写入视频。
    private sealed class InputSurface : Form
    {
        private readonly RecordingInk ink;
        public InputSurface(Rectangle bounds, RecordingInk canvas)
        {
            ink = canvas; Text = AppIdentity.Caption("绘制录屏标注");
            AutoScaleMode = AutoScaleMode.None; FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual; Bounds = bounds; TopMost = true;
            ShowInTaskbar = false; BackColor = Color.Black; Opacity = 0.01; Cursor = Cursors.Cross; KeyPreview = true;
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right)
            {
                Close();
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                ink.EndStroke();
                ink.current = new Stroke(ink.tool, ink.tool == InkTool.Pen ? [e.Location] : [e.Location, e.Location]);
                Capture = true;
            }
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            ink.MoveStroke(e.Location);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left)
            {
                ink.MoveStroke(e.Location);
                ink.EndStroke();
                Capture = false;
            }
        }
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture)
            {
                ink.EndStroke();
            }
        }
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                Close();
                return true;
            }
            if (keyData == (Keys.Control | Keys.Z))
            {
                ink.Undo();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }
        protected override void OnFormClosed(FormClosedEventArgs e) { ink.EndStroke(); base.OnFormClosed(e); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            input?.Dispose();
            inkSurface?.Dispose();
        }
        base.Dispose(disposing);
    }
}
