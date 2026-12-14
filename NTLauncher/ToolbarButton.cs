using System.Drawing.Drawing2D;

namespace NTLauncher;

internal enum ToolGlyph
{
    None, Area, Sound, Mic, Options, Record, Stop, Pause, Play, Pen, Close, Copy
}

internal sealed class ToolbarButton : Button
{
    public ToolGlyph Glyph
    {
        get; set;
    }
    public bool Muted
    {
        get; set;
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        float scale = DeviceDpi / 96f;
        var width = Text.Length == 0 ? 0 : TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        var icon = Glyph == ToolGlyph.None ? 0 : 17 * scale;
        return new Size((int)Math.Ceiling(Math.Max(30 * scale, width + icon + (width > 0 && icon > 0 ? 5 * scale : 0) + 16 * scale)), (int)Math.Ceiling(31 * scale));
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float d = DeviceDpi / 96f;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(CaptureStyle.Hud);
        float inset = Math.Max(1, d / 2);
        using var bg = CaptureStyle.Rounded(new RectangleF(inset, inset, Width - 2 * inset, Height - 2 * inset), 6 * d);
        bool hot = ClientRectangle.Contains(PointToClient(Cursor.Position));
        using var brush = new SolidBrush(hot ? ControlPaint.Light(BackColor, .13f) : BackColor);
        g.FillPath(brush, bg);
        if (Focused && ShowFocusCues)
        {
            using var focus = new Pen(Color.Silver, d);
            g.DrawPath(focus, bg);
        }
        var color = Muted ? Color.FromArgb(198, 204, 211) : Color.White;
        float x = 8 * d;
        if (Glyph != ToolGlyph.None)
        {
            if (Text.Length == 0)
            {
                x = (Width - 16 * d) / 2;
            }
            var state = g.Save();
            g.TranslateTransform(x, (Height - 16 * d) / 2);
            g.ScaleTransform(d, d);
            DrawGlyph(g, color);
            g.Restore(state);
            x += 21 * d;
        }
        if (Text.Length > 0)
        {
            var rect = new Rectangle((int)x, 0, Math.Max(1, Width - (int)x - 3), Height);
            TextRenderer.DrawText(g, Text, Font, rect, color, TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }
    private void DrawGlyph(Graphics g, Color color)
    {
        using var pen = new Pen(color, 1.55f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var fill = new SolidBrush(color);
        switch (Glyph)
        {
            case ToolGlyph.Area:
                g.DrawRectangle(pen, 1, 3, 14, 10);
                break;
            case ToolGlyph.Sound:
                g.DrawPolygon(pen, new[] { new PointF(1, 6), new PointF(4, 6), new PointF(8, 2.5f), new PointF(8, 13.5f), new PointF(4, 10), new PointF(1, 10) });
                if (Muted)
                {
                    g.DrawLine(pen, 11, 6, 15, 10);
                    g.DrawLine(pen, 15, 6, 11, 10);
                }
                else
                {
                    g.DrawArc(pen, 6, 3, 7, 10, 300, 120);
                    g.DrawArc(pen, 5, 1, 10, 14, 300, 120);
                }
                break;
            case ToolGlyph.Mic:
                using (var capsule = CaptureStyle.Rounded(new RectangleF(6, 1, 4, 8), 2))
                {
                    g.DrawPath(pen, capsule);
                }
                g.DrawArc(pen, 3, 5, 10, 7, 0, 180);
                g.DrawLine(pen, 8, 12, 8, 15);
                g.DrawLine(pen, 5, 15, 11, 15);
                if (Muted)
                {
                    g.DrawLine(pen, 1, 2, 14, 14);
                }
                break;
            case ToolGlyph.Options:
                g.DrawLine(pen, 2, 4, 14, 4);
                g.DrawLine(pen, 2, 12, 14, 12);
                g.FillEllipse(fill, 4, 1.5f, 5, 5);
                g.FillEllipse(fill, 9, 9.5f, 5, 5);
                break;
            case ToolGlyph.Record:
                g.DrawEllipse(pen, 1, 1, 14, 14);
                g.FillEllipse(fill, 5, 5, 6, 6);
                break;
            case ToolGlyph.Stop:
                g.FillRectangle(fill, 3, 3, 10, 10);
                break;
            case ToolGlyph.Pause:
                g.FillRectangle(fill, 3, 2, 3, 12);
                g.FillRectangle(fill, 10, 2, 3, 12);
                break;
            case ToolGlyph.Play:
                g.FillPolygon(fill, new[] { new Point(4, 2), new Point(14, 8), new Point(4, 14) });
                break;
            case ToolGlyph.Pen:
                g.DrawLine(pen, 3, 12, 12, 3);
                g.DrawLine(pen, 5, 14, 14, 5);
                g.DrawLine(pen, 2, 14, 5, 14);
                break;
            case ToolGlyph.Close:
                g.DrawLine(pen, 4, 4, 12, 12);
                g.DrawLine(pen, 12, 4, 4, 12);
                break;
            case ToolGlyph.Copy:
                g.DrawLines(pen, new[] { new Point(3, 11), new Point(2, 11), new Point(2, 2), new Point(10, 2), new Point(10, 3) });
                g.DrawRectangle(pen, 5, 5, 9, 10);
                break;
        }
    }
}
