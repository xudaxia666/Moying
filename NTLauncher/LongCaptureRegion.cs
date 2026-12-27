using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace NTLauncher;

internal static partial class LongScreenshot
{
    private sealed class WheelTarget
    {
        private readonly IntPtr leaf;
        private readonly IntPtr root;
        private readonly uint pid;
        private readonly Point point;
        private WheelTarget(IntPtr leaf, IntPtr root, uint pid, Point point)
        {
            this.leaf = leaf;
            this.root = root;
            this.pid = pid;
            this.point = point;
        }
        internal static WheelTarget? Pick(Rectangle bounds)
        {
            var point = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            var leaf = WindowFromPoint(point);
            var root = GetAncestor(leaf, 2);
            if (leaf == IntPtr.Zero || root == IntPtr.Zero)
            {
                return null;
            }
            GetWindowThreadProcessId(leaf, out uint pid);
            GetWindowThreadProcessId(root, out uint rootPid);
            if (pid == 0 || rootPid != pid || pid == Environment.ProcessId || !IsWindowVisible(root))
            {
                return null;
            }
            var cls = new System.Text.StringBuilder(80);
            GetClassName(root, cls, cls.Capacity);
            if (cls.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            {
                return null;
            }
            return new WheelTarget(leaf, root, pid, point);
        }
        internal bool IsCurrent(bool exactLeaf = true)
        {
            if (!IsWindow(root) || !IsWindowVisible(root) || IsIconic(root))
            {
                return false;
            }
            var current = WindowFromPoint(point);
            GetWindowThreadProcessId(root, out uint owner);
            if (current == IntPtr.Zero || owner != pid || GetAncestor(current, 2) != root)
            {
                return false;
            }
            if (!exactLeaf)
            {
                return true;
            }
            GetWindowThreadProcessId(leaf, out uint leafOwner);
            return current == leaf && leafOwner == pid;
        }
        internal bool Step(bool horizontal)
        {
            // 只向选区中心最初命中的窗口发标准滚轮消息。窗口被遮挡、切换或销毁时停止，不能把滚动转发给新窗口。
            if (!IsCurrent() || point.X < short.MinValue || point.X > short.MaxValue || point.Y < short.MinValue || point.Y > short.MaxValue)
            {
                return false;
            }
            long coords = (ushort)point.X | ((long)(ushort)point.Y << 16);
            var delta = new IntPtr((horizontal ? 120 : -120) << 16);
            return SendMessageTimeout(leaf, horizontal ? 0x020Eu : 0x020Au, delta, new IntPtr(coords), 2, 180, out _) != IntPtr.Zero;
        }
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flag);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, System.Text.StringBuilder txt, int length);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr wp, IntPtr lp, uint flags, uint timeout, out IntPtr result);
    }

    private class FloatingLayer : Form
    {
        internal FloatingLayer(bool clickable = false)
        {
            AllowsInput = clickable;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
        }
        private bool AllowsInput
        {
            get;
        }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x80 | 0x08000000;
                if (!AllowsInput)
                {
                    p.ExStyle |= 0x20 | 0x80000;
                }
                return p;
            }
        }
        protected void Shape(Region next)
        {
            var prior = Region;
            Region = next;
            prior?.Dispose();
        }
    }

    private sealed class CaptionLayer : FloatingLayer
    {
        internal CaptionLayer()
        {
            BackColor = Color.Black;
            ForeColor = Color.White;
        }
        internal void Place(string caption, Rectangle selection, bool middle)
        {
            Text = caption;
            var work = Screen.FromRectangle(selection).Bounds;
            int pad = LogicalToDeviceUnits(middle ? 15 : 10);
            var size = TextRenderer.MeasureText(Text, Font, new Size(Math.Max(100, work.Width - 2 * pad), 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
            Size = new Size(Math.Min(work.Width, size.Width + 2 * pad), size.Height + LogicalToDeviceUnits(middle ? 15 : 8));
            int x = middle ? selection.Left + (selection.Width - Width) / 2 : selection.Left;
            int y = middle ? selection.Top + (selection.Height - Height) / 2 : selection.Top - Height - LogicalToDeviceUnits(6);
            if (!middle && y < work.Top)
            {
                y = selection.Top + LogicalToDeviceUnits(6);
            }
            Location = new Point(Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - Width)), Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - Height)));
            using var outline = CaptureStyle.Rounded(new RectangleF(0, 0, Width, Height), Math.Min(Height / 2, LogicalToDeviceUnits(middle ? 14 : 7)));
            Shape(new Region(outline));
            Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
        }
    }

    private sealed class RangeFrame : FloatingLayer
    {
        private readonly List<(int X, int Y, Rectangle Hit)> grips = new();
        private Rectangle selection, start;
        private Point anchor;
        private int sideX, sideY;
        private bool dragging;
        internal bool CanResize { get; set; } = true;
        internal event Action<Rectangle>? Resizing, Resized;
        internal RangeFrame() : base(true) { Cursor = Cursors.Default; }
        internal void Place(Rectangle bounds)
        {
            selection = bounds;
            int r = LogicalToDeviceUnits(5);
            Bounds = Rectangle.Inflate(bounds, r, r);
            var local = new Rectangle(r, r, bounds.Width, bounds.Height);
            var mask = new Region(Rectangle.Inflate(local, 1, 1));
            mask.Exclude(local);
            grips.Clear();
            foreach (var (dx, dy) in new[] { (-1, -1), (0, -1), (1, -1), (-1, 0), (1, 0), (-1, 1), (0, 1), (1, 1) })
            {
                var h = new Rectangle((dx + 1) * bounds.Width / 2, (dy + 1) * bounds.Height / 2, r * 2, r * 2);
                using var dot = new GraphicsPath();
                dot.AddEllipse(h);
                mask.Union(dot);
                grips.Add((dx, dy, h));
            }
            Shape(mask);
            Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Color.DodgerBlue);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var edge = new Pen(Color.DodgerBlue, Math.Max(1, DeviceDpi / 96f));
            foreach (var grip in grips)
            {
                var h = grip.Hit;
                h.Inflate(-1, -1);
                g.FillEllipse(Brushes.White, h);
                g.DrawEllipse(edge, h);
            }
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!CanResize || e.Button != MouseButtons.Left)
            {
                return;
            }
            var grip = grips.FirstOrDefault(g => g.Hit.Contains(e.Location));
            if (grip.Hit.IsEmpty)
            {
                return;
            }
            dragging = true;
            sideX = grip.X;
            sideY = grip.Y;
            start = selection;
            anchor = MousePosition;
            Capture = true;
            Resizing?.Invoke(start);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging)
            {
                var g = grips.FirstOrDefault(h => h.Hit.Contains(e.Location));
                Cursor = (!CanResize || g.Hit.IsEmpty) ? Cursors.Default : g.X == 0 ? Cursors.SizeNS : g.Y == 0 ? Cursors.SizeWE : g.X == g.Y ? Cursors.SizeNWSE : Cursors.SizeNESW;
                return;
            }
            var d = MousePosition - new Size(anchor);
            var screen = Screen.FromRectangle(start).Bounds;
            int l = start.Left, t = start.Top, r = start.Right, b = start.Bottom;
            if (sideX < 0)
            {
                l = Math.Clamp(l + d.X, screen.Left, r - 16);
            }
            if (sideX > 0)
            {
                r = Math.Clamp(r + d.X, l + 16, screen.Right);
            }
            if (sideY < 0)
            {
                t = Math.Clamp(t + d.Y, screen.Top, b - 16);
            }
            if (sideY > 0)
            {
                b = Math.Clamp(b + d.Y, t + 16, screen.Bottom);
            }
            var next = Rectangle.FromLTRB(l, t, r, b);
            if (Math.Max(next.Width, next.Height) < 32) { return; }
            Place(next);
            Resizing?.Invoke(next);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!dragging || e.Button != MouseButtons.Left)
            {
                return;
            }
            dragging = false;
            Capture = false;
            if (start != selection)
            {
                Resized?.Invoke(selection);
            }
        }
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            if (dragging && !Capture)
            {
                dragging = false;
                Place(start);
                Resizing?.Invoke(start);
            }
            base.OnMouseCaptureChanged(e);
        }
    }
}
