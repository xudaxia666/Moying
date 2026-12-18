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
    private static readonly Color Blue = Color.FromArgb(28, 96, 204), Muted = Color.FromArgb(83, 99, 122);
    private const TextFormatFlags Format = TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter |
        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
    public event Action? SelectionChanged;
    public event Action? OpenRequested;
    public event Action<FileHit, Point>? MenuRequested;
    public FileHit? Selected => current >= 0 && rows != null && current < rows.Count ? rows[current] : null;
    public int ResultCount => rows?.Count ?? 0;
    public int NameCount => rows?.NameCount ?? 0;
    internal int PageSize => Math.Max(1, (Height - Heading) / LineHeight);
    private int Heading => LogicalToDeviceUnits(28);
    private bool Narrow => ClientSize.Width < LogicalToDeviceUnits(520);
    private int LineHeight => Math.Max(LogicalToDeviceUnits(Narrow ? 70 : 53),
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
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        int P(int n) => LogicalToDeviceUnits(n);
        int right = Width - (scroll.Visible ? scroll.Width : 0) - P(14), line = LineHeight;
        int dateWidth = TextRenderer.MeasureText(g, "0000-00-00 00:00:00", fonts.Secondary, Size.Empty, Format).Width + P(10);
        void Draw(string text, Font font, Rectangle rect, Color color, TextFormatFlags extra = 0) =>
            TextRenderer.DrawText(g, text, font, rect, color, Format | extra | TextFormatFlags.EndEllipsis);
        string header = !Narrow && NameCount < ResultCount ? $"名称与位置    名称匹配 {NameCount:N0} · 路径匹配 {ResultCount - NameCount:N0}" : "名称与位置";
        Draw(header, fonts.Compact, new(P(14), 0, right - (Narrow ? P(14) : dateWidth), Heading), Muted);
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
            if (i == current)
            {
                LauncherStyle.Box(g, new RectangleF(P(5), top, right + P(4), line), P(5), Color.FromArgb(232, 241, 255), Color.Empty, 0);
                using var bar = new SolidBrush(Blue);
                g.FillRectangle(bar, P(5), top + P(3), P(3), line - P(6));
            }
            var file = hit.Entry;
            string stamp = file.Ticks == 0 ? "—" : new DateTime(file.Ticks, DateTimeKind.Utc).ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            int left = P(52), width = Math.Max(1, right - left - (Narrow ? 0 : dateWidth + P(8)));
            int rowY = top + P(5);
            if (file.IsDirectory)
            {
                LauncherStyle.Icon(g, LauncherStyle.Glyph.Folder, P(29), top + line / 2f, P(22), Color.DarkGoldenrod);
            }
            else
            {
                var suffix = Path.GetExtension(file.Name).TrimStart('.').ToUpperInvariant();
                var ink = suffix switch { "PDF" => Color.Firebrick, "XLS" or "XLSX" => Color.SeaGreen, _ => Blue };
                string tag = suffix.Length == 0 ? "文件" : suffix[..Math.Min(3, suffix.Length)];
                LauncherStyle.Box(g, new RectangleF(P(13), top + (line - P(30)) / 2, P(33), P(30)), P(4), Color.FromArgb(22, ink), Color.Empty, 0);
                Draw(tag, fonts.Compact, new(P(13), top, P(33), line), ink, TextFormatFlags.HorizontalCenter);
            }
            DrawMatch(g, file.Name, new(left, rowY, width, fonts.Body.Height + P(1)), fonts.Body, CaptureStyle.Ink);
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
            TextRenderer.DrawText(g, text, font, area, Blue, Format | TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping);
            g.Restore(state);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { rows?.Dispose(); rows = null; tips.Dispose(); }
        base.Dispose(disposing);
    }
}
