using System.Drawing.Drawing2D;

namespace NTLauncher;

internal static partial class LongScreenshot
{
    private sealed class StitchPreview : FloatingLayer
    {
        private ScrollDocument? source;
        private bool resuming;
        internal StitchPreview()
        {
            BackColor = Color.FromArgb(36, 38, 42);
            AccessibleName = "长截图拼接预览";
        }

        internal void UpdateImage(ScrollDocument doc, Rectangle region, Rectangle bar, bool editing)
        {
            source = doc;
            resuming = editing;
            var screen = Screen.FromRectangle(region).WorkingArea;
            int U(int n) => LogicalToDeviceUnits(n);
            int gap = U(9);
            bool across = doc.Size.Width > doc.Size.Height;
            var dimensions = new Size(across ? U(270) : U(134), across ? U(116) : U(270));
            dimensions.Width = Math.Min(dimensions.Width, screen.Width / 2);
            dimensions.Height = Math.Min(dimensions.Height, screen.Height / 2);
            int w = dimensions.Width, h = dimensions.Height;
            int y = Math.Clamp(region.Top, screen.Top, screen.Bottom - h);
            int x = Math.Clamp(region.Left, screen.Left, screen.Right - w);
            var choices = new Point[] { new(region.Right + gap, y), new(region.Left - w - gap, y),
                new(x, region.Top - h - gap), new(x, region.Bottom + gap),
                new(screen.Right - w - gap, screen.Top + gap), new(screen.Left + gap, screen.Top + gap),
                new(screen.Left + gap, screen.Bottom - h - gap) };
            var candidate = choices.Select(p => new Rectangle(p, dimensions))
                .FirstOrDefault(r => screen.Contains(r) && !r.IntersectsWith(bar) && !r.Contains(new Point(region.Left + region.Width / 2, region.Top + region.Height / 2)));
            if (candidate.IsEmpty) { Hide(); return; }
            Bounds = candidate;
            using var path = CaptureStyle.Rounded(ClientRectangle, U(8));
            Shape(new Region(path));
            if (!Visible) { Show(); }
            BringToFront();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (source == null || source.Size.IsEmpty) { return; }
            int pad = LogicalToDeviceUnits(7);
            int top = Font.Height + pad * 2;
            string caption = resuming ? $"采集原图 · {source.Count} 段" : $"拼接预览 · {source.Count} 段";
            TextRenderer.DrawText(e.Graphics, caption, Font, new Rectangle(0, 0, Width, top), Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            double ratio = Math.Min((Width - 2 * pad) / (double)source.Size.Width, (Height - top - pad) / (double)source.Size.Height);
            int w = Math.Max(1, (int)(source.Size.Width * ratio)), h = Math.Max(1, (int)(source.Size.Height * ratio));
            source.DrawPreview(e.Graphics, new Rectangle((Width - w) / 2, top + (Height - top - pad - h) / 2, w, h));
        }
    }

    private sealed class SeamDialog : Form
    {
        private readonly NumericUpDown shift = new(), seam = new();
        internal int Shift => (int)shift.Value;
        internal int Seam => (int)seam.Value;

        internal SeamDialog(Form owner, Bitmap previous, Bitmap next, bool across, int start, int distance, int cut, bool manual)
        {
            Font = owner.Font;
            Text = manual ? "手动拼接当前画面" : "调整最后一处接缝";
            StartPosition = FormStartPosition.CenterScreen;
            MinimizeBox = MaximizeBox = ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            int U(int n) => owner.LogicalToDeviceUnits(n);
            var screen = Screen.FromControl(owner).WorkingArea;
            ClientSize = new Size(Math.Min(U(740), screen.Width - U(30)), Math.Min(U(516), screen.Height - U(56)));
            BackColor = Color.White;
            int pad = U(16);
            var preview = new PictureBox
            {
                BackColor = CaptureStyle.Hud, Bounds = new Rectangle(pad, U(46), ClientSize.Width - pad * 2, ClientSize.Height - U(128))
            };
            int length = across ? next.Width : next.Height;
            var hint = CaptureStyle.Label(across ? "左侧为已截画面，右侧为新画面。调整新增宽度和蓝色接缝位置。" :
                "上方为已截画面，下方为新画面。调整新增高度和蓝色接缝位置。");
            hint.Location = new Point(pad, U(14));
            Controls.AddRange([hint, preview]);
            void Add(NumericUpDown value, int x, string title)
            {
                var label = CaptureStyle.Label(title);
                label.Location = new Point(U(x), preview.Bottom + U(25));
                value.SetBounds(U(x + 85), preview.Bottom + U(22), U(80), U(28));
                value.AccessibleName = title;
                Controls.AddRange([label, value]);
            }
            Add(shift, 16, across ? "新增宽度" : "新增高度");
            Add(seam, 200, "接缝偏移");
            shift.Minimum = 1;
            shift.Maximum = length;
            shift.Value = distance;
            void Limit()
            {
                seam.Maximum = length;
                seam.Minimum = Math.Max(0, start + 1 - Shift);
                seam.Maximum = length - Shift;
                preview.Invalidate();
            }
            Limit();
            seam.Value = Math.Clamp(cut, (int)seam.Minimum, (int)seam.Maximum);
            shift.ValueChanged += (_, _) => Limit();
            seam.ValueChanged += (_, _) => preview.Invalidate();
            var ok = CaptureStyle.Button("应用", () => DialogResult = DialogResult.OK, true);
            var cancel = CaptureStyle.Button("取消", () => DialogResult = DialogResult.Cancel);
            ok.Location = new Point(ClientSize.Width - U(93), preview.Bottom + U(18));
            cancel.Location = new Point(ClientSize.Width - U(174), preview.Bottom + U(18));
            Controls.AddRange([cancel, ok]);
            AcceptButton = ok;
            CancelButton = cancel;
            preview.Paint += (_, e) =>
            {
                var g = e.Graphics;
                int w = preview.Width, h = preview.Height;
                float ratio = Math.Min(1f, across ? h / (float)next.Height : w / (float)next.Width);
                int line = across ? w / 2 : h / 2;
                int x = (w - (int)(next.Width * ratio)) / 2, y = (h - (int)(next.Height * ratio)) / 2;
                void Part(Bitmap bitmap, int edge, bool before)
                {
                    var clip = across ? new Rectangle(before ? 0 : line, 0, before ? line : w - line, h)
                        : new Rectangle(0, before ? 0 : line, w, before ? line : h - line);
                    var state = g.Save();
                    g.SetClip(clip);
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.InterpolationMode = ratio >= 1 ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBilinear;
                    g.DrawImage(bitmap, new RectangleF(across ? line - edge * ratio : x, across ? y : line - edge * ratio,
                        bitmap.Width * ratio, bitmap.Height * ratio), new RectangleF(0, 0, bitmap.Width, bitmap.Height), GraphicsUnit.Pixel);
                    g.Restore(state);
                }
                Part(previous, Shift + Seam, true);
                Part(next, Seam, false);
                using var guide = new Pen(Color.DodgerBlue, U(1)) { DashStyle = DashStyle.Dot };
                if (across) { g.DrawLine(guide, line, 0, line, h); } else { g.DrawLine(guide, 0, line, w, line); }
            };
        }
    }
}
