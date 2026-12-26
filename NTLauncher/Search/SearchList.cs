using System.Globalization;

namespace NTLauncher.Search;

// 只绘制可见行，命中几十万项时也不创建同等数量的控件或完整路径字符串。
internal sealed class SearchList : Control
{
    private readonly VScrollBar scroll = new();
    private readonly UiFonts fonts;
    private readonly ToolTip tips = new();
    private ISearchRows? rows;
    private FileHit? rightPressed;
    private int current = -1, hovered = -1;
    private string[] words = [];
    private string empty = "正在检索…";
    private static readonly Color Accent = LauncherStyle.Red, Muted = LauncherStyle.Muted;
    private const TextFormatFlags Format = TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter |
        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
    public event Action? SelectionChanged;
    public event Action? OpenRequested;
    public event Action<FileHit, Point>? MenuRequested;
    public FileHit? Selected => current >= 0 && rows != null && current < rows.Count ? rows[current] : null;
    public int ResultCount => rows?.Count ?? 0;
    public int NameCount => rows?.NameCount ?? 0;
    internal int PageSize => Math.Max(1, (Height - Heading) / LineHeight);
    private int Heading => LogicalToDeviceUnits(32);
    private bool Narrow => ClientSize.Width < LogicalToDeviceUnits(520);
    private int LineHeight => Math.Max(LogicalToDeviceUnits(Narrow ? 74 : 56),
        fonts.Body.Height + fonts.Compact.Height * (Narrow ? 2 : 1) + LogicalToDeviceUnits(12));

    public SearchList(UiFonts fonts)
    {
        this.fonts = fonts;
        BackColor = Color.White;
        DoubleBuffered = true;
        ResizeRedraw = true;
        AccessibleName = "文件搜索结果";
        AccessibleRole = AccessibleRole.List;
        Controls.Add(scroll);
        scroll.ValueChanged += (_, _) => Invalidate();
    }

    public void SetItems(ISearchRows? next, string text, string message, bool preserve)
    {
        if (next == null)
        {
            // 新查询期间立刻作废旧选中项，但不反复增删滚动条，避免输入闪烁。
            rows?.Dispose();
            rows = null;
            current = hovered = -1;
            scroll.Value = 0;
            empty = message;
            words = [];
            NotifySelection();
            return;
        }
        string? selected = preserve ? Selected?.FullPath : null;
        int old = current;
        if (!ReferenceEquals(next, rows)) { rows?.Dispose(); }
        rows = next;
        empty = message;
        words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        current = next.Count == 0 ? -1 : selected == null ? 0 : next.Locate(selected, old);
        hovered = -1;
        if (!preserve) { scroll.Value = 0; }
        else if (selected != null && current >= 0) { scroll.Value = Math.Clamp(scroll.Value + current - old, 0, scroll.Maximum); }
        ArrangeScroll();
        NotifySelection();
    }

    private void NotifySelection()
    {
        AccessibleDescription = Selected?.FullPath ?? empty;
        SelectionChanged?.Invoke();
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (fonts != null) { ArrangeScroll(); }
    }

    private void ArrangeScroll()
    {
        scroll.SetBounds(Width - SystemInformation.VerticalScrollBarWidth, Heading, SystemInformation.VerticalScrollBarWidth, Math.Max(1, Height - Heading));
        scroll.Maximum = Math.Max(0, ResultCount - 1);
        scroll.LargeChange = PageSize;
        scroll.SmallChange = 1;
        scroll.Value = Math.Min(scroll.Value, Math.Max(0, ResultCount - PageSize));
        scroll.Visible = ResultCount > PageSize;
    }

    public void MoveBy(int delta)
    {
        if (ResultCount == 0) { return; }
        current = Math.Clamp(current + delta, 0, ResultCount - 1);
        if (current < scroll.Value) { scroll.Value = current; }
        if (current >= scroll.Value + PageSize) { scroll.Value = current - PageSize + 1; }
        NotifySelection();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        scroll.Value = Math.Clamp(scroll.Value - 3 * Math.Sign(e.Delta), 0, Math.Max(0, ResultCount - PageSize));
    }

    private int At(int y) => y < Heading ? -1 : scroll.Value + (y - Heading) / LineHeight;
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        rightPressed = null;
        int index = At(e.Y);
        if (ClientRectangle.Contains(e.Location) && index >= 0 && index < ResultCount)
        {
            current = index;
            if (e.Button == MouseButtons.Right) { rightPressed = Selected; }
            NotifySelection();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Right) { return; }
        var pressed = rightPressed;
        rightPressed = null;
        // 索引可能在按下和松开之间更新。空白处、表头和跨行拖动都不能沿用上一次的选中项。
        if (pressed is FileHit item && ClientRectangle.Contains(e.Location) && At(e.Y) == current && Selected == item)
        {
            tips.Hide(this);
            MenuRequested?.Invoke(item, e.Location);
        }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button == MouseButtons.Left && At(e.Y) == current && Selected.HasValue) { OpenRequested?.Invoke(); }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int row = At(e.Y);
        if (hovered != row)
        {
            hovered = row;
            tips.SetToolTip(this, rows != null && row >= 0 && row < rows.Count ? rows[row].FullPath : "");
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        hovered = -1;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int P(int n) => LogicalToDeviceUnits(n);
        int right = Width - (scroll.Visible ? scroll.Width : 0) - P(21), line = LineHeight;
        int dateWidth = TextRenderer.MeasureText(g, "0000-00-00 00:00:00", fonts.Secondary, Size.Empty, Format).Width + P(10);
        void Draw(string text, Font font, Rectangle rect, Color color, TextFormatFlags extra = 0) =>
            TextRenderer.DrawText(g, text, font, rect, color, Format | extra | TextFormatFlags.EndEllipsis);
        string header = !Narrow && NameCount < ResultCount ? $"名称与位置    名称匹配 {NameCount:N0} · 路径匹配 {ResultCount - NameCount:N0}" : "名称与位置";
        using var heading = new SolidBrush(LauncherStyle.Hover);
        g.FillRectangle(heading, 0, 0, Width, Heading);
        Draw(header, fonts.Compact, new(P(20), 0, right - P(20) - (Narrow ? 0 : dateWidth), Heading), Muted);
        if (!Narrow) { Draw("修改日期", fonts.Compact, new(right - dateWidth, 0, dateWidth, Heading), Muted, TextFormatFlags.Right); }
        if (rows == null || rows.Count == 0)
        {
            Draw(empty, fonts.Body, new(P(8), Heading, Width - P(16), Math.Max(0, Height - Heading)), Muted, TextFormatFlags.HorizontalCenter);
            return;
        }
        for (int i = scroll.Value, top = Heading; i < rows.Count && top < Height; i++, top += line)
        {
            if (top + line < e.ClipRectangle.Top || top > e.ClipRectangle.Bottom) { continue; }
            var hit = rows[i];
            if (i == current || i == hovered)
            {
                LauncherStyle.Box(g, new RectangleF(P(7), top + P(1), right + P(7), line - P(2)), P(8),
                    i == current ? Color.FromArgb(252, 238, 232) : LauncherStyle.Paper, Color.Empty, 0);
                if (i == current)
                {
                    LauncherStyle.Box(g, new Rectangle(P(8), top + P(12), P(3), line - P(24)), P(2), Accent, Color.Empty, 0);
                }
            }
            var file = hit.Entry;
            string stamp = file.Ticks == 0 ? "—" : new DateTime(file.Ticks, DateTimeKind.Utc).ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            int left = P(65), width = Math.Max(1, right - left - (Narrow ? 0 : dateWidth + P(8)));
            int rowY = top + (line - fonts.Body.Height - fonts.Compact.Height * (Narrow ? 2 : 1) - P(Narrow ? 6 : 3)) / 2;
            if (file.IsDirectory)
            {
                LauncherStyle.Icon(g, LauncherStyle.Glyph.Folder, P(37), top + line / 2f, P(23), Color.DarkGoldenrod);
            }
            else
            {
                var ext = Path.GetExtension(file.Name.AsSpan());
                LauncherStyle.Glyph? icon = FileQuery.IsVideo(ext) ? LauncherStyle.Glyph.Video :
                    FileQuery.IsAudio(ext) ? LauncherStyle.Glyph.Audio :
                    FileQuery.IsArchive(file.Name, ext) ? LauncherStyle.Glyph.Archive : null;
                string suffix = icon == null ? ext.TrimStart('.').ToString().ToUpperInvariant() : "";
                var ink = icon switch
                {
                    LauncherStyle.Glyph.Video => Accent,
                    LauncherStyle.Glyph.Audio => Color.Teal,
                    LauncherStyle.Glyph.Archive => Color.DarkGoldenrod,
                    _ => suffix switch
                    {
                        "PDF" or "PPT" or "PPTX" => Accent, "XLS" or "XLSX" or "CSV" => Color.SeaGreen,
                        "DOC" or "DOCX" => Color.SteelBlue, "PNG" or "JPG" or "JPEG" or "BMP" => Color.Teal, _ => Muted
                    }
                };
                LauncherStyle.Box(g, new RectangleF(P(18), top + (line - P(32)) / 2, P(38), P(32)), P(7), Color.FromArgb(22, ink), Color.Empty, 0);
                if (icon.HasValue)
                {
                    LauncherStyle.Icon(g, icon.Value, P(37), top + line / 2f, P(20), ink);
                }
                else
                {
                    string tag = suffix.Length == 0 ? "文件" : suffix[..Math.Min(3, suffix.Length)];
                    Draw(tag, fonts.Compact, new(P(18), top, P(38), line), ink, TextFormatFlags.HorizontalCenter);
                }
            }
            DrawMatch(g, file.Name, new(left, rowY, width, fonts.Body.Height + P(1)), fonts.Body, LauncherStyle.Ink);
            var folderArea = new Rectangle(left, rowY + fonts.Body.Height + P(3), width, fonts.Compact.Height);
            if (TextRenderer.MeasureText(g, hit.Folder, fonts.Compact, Size.Empty, Format).Width > width)
            {
                TextRenderer.DrawText(g, hit.Folder, fonts.Compact, folderArea, Muted, Format | TextFormatFlags.PathEllipsis);
            }
            else { DrawMatch(g, hit.Folder, folderArea, fonts.Compact, Muted); }
            if (Narrow)
            {
                Draw("修改日期  " + stamp, fonts.Compact, new(left, top + line - fonts.Compact.Height - P(5), width, fonts.Compact.Height), Muted);
            }
            else { Draw(stamp, fonts.Secondary, new(right - dateWidth, top, dateWidth, line), Muted, TextFormatFlags.Right); }
        }
    }

    private void DrawMatch(Graphics g, string text, Rectangle area, Font font, Color color)
    {
        TextRenderer.DrawText(g, text, font, area, color, Format | TextFormatFlags.EndEllipsis);
        foreach (string word in words)
        {
            int pos = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
            if (pos < 0) { continue; }
            int start = TextRenderer.MeasureText(g, text[..pos], font, Size.Empty, Format).Width;
            int end = TextRenderer.MeasureText(g, text[..(pos + word.Length)], font, Size.Empty, Format).Width;
            if (end > area.Width - 4) { continue; }
            var state = g.Save();
            g.SetClip(new Rectangle(area.Left + start, area.Top, end - start, area.Height));
            TextRenderer.DrawText(g, text, font, area, Accent, Format | TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping);
            g.Restore(state);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { rows?.Dispose(); rows = null; tips.Dispose(); }
        base.Dispose(disposing);
    }
}
