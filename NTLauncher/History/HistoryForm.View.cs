using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using static NTLauncher.LauncherStyle;

namespace NTLauncher.History;

internal sealed partial class HistoryForm
{
    // TextRenderer 使用原生 GDI，必须显式继承列表的 GDI+ 裁剪区，避免滚动文字越过固定标题栏。
    private const TextFormatFlags ContentLine = Line | TextFormatFlags.PreserveGraphicsClipping;
    private enum Command { None, Close, Folder, Vertical, Horizontal, Day, Copy, Pin, Delete }
    private readonly record struct Target(Command Action, HistoryEntry? Image = null, int Day = -1);
    private readonly List<(Rectangle Area, Target Item, string Hint)> hits = [];
    private readonly Dictionary<(Glyph, bool), Bitmap> icons = [];
    private readonly Dictionary<HistoryEntry, (string Stamp, int Width)> stamps = [];
    private Target hover, pressed;
    private Point? pointer;

    private void ClearIcons()
    {
        foreach (var icon in icons.Values) { icon.Dispose(); }
        icons.Clear();
    }

    private void DrawButton(Graphics g, Rectangle area, Glyph glyph, Target target, string label)
    {
        bool hot = hover == target;
        bool floating = target.Action is Command.Delete or Command.Pin;
        if (floating)
        {
            // 缩小可见底板，保留原来的点击范围。底板和图标都带透明度，悬停时仍能看见底图。
            var plate = Rectangle.Inflate(area, -P(2), -P(2));
            var tint = hot && target.Action == Command.Delete ? Red : Dark;
            Box(g, plate, plate.Height / 2f, Color.FromArgb(hot ? 188 : 132, tint),
                Color.FromArgb(65, Color.White), DeviceDpi / 96f * .7f);
        }
        else if (hot)
        {
            Box(g, area, P(7), target.Action == Command.Close ? Color.FromArgb(254, 235, 232) : Hover,
                Color.Empty, 0);
        }
        // 图标外形和大小只依赖 DPI，不必在每个滚动帧重复解析字体轮廓。
        if (!icons.TryGetValue((glyph, hot), out var icon))
        {
            int side = P(18);
            icon = new Bitmap(side, side, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using var canvas = Graphics.FromImage(icon);
            canvas.SmoothingMode = SmoothingMode.AntiAlias;
            var ink = floating ? Color.FromArgb(hot ? 240 : 222, Color.White) : hot ? Red : Ink;
            LauncherStyle.Icon(canvas, glyph, side / 2f, side / 2f, P(floating ? 14 : 15), ink);
            icons.Add((glyph, hot), icon);
        }
        g.DrawImageUnscaled(icon, area.X + (area.Width - icon.Width) / 2, area.Y + (area.Height - icon.Height) / 2);
        hits.Add((area, target, label));
    }

    private void DrawHeader(Graphics g)
    {
        g.FillRectangle(Brushes.White, 0, 0, Width, Head);
        using var line = new Pen(Divider);
        g.DrawLine(line, 0, Head - 1, Width, Head - 1);
        int start = Width - P(174);
        var title = new Rectangle(P(13), P(5), start - P(14), P(25));
        if (presetButton == null)
        {
            TextRenderer.DrawText(g, Preset.Name.Length == 0 ? "历史图片组" : Preset.Name, fonts.Heading, title, Ink,
                Line | TextFormatFlags.EndEllipsis);
        }
        if (ActiveDay >= 0)
        {
            var day = days[ActiveDay];
            string stamp = day.DateLabel;
            string subtitle = day.Items == null ? stamp : stamp + $"  ·  {day.Items.Count:N0} 张";
            if (TextRenderer.MeasureText(g, subtitle, fonts.Compact, Size.Empty, Line).Width > title.Width) { subtitle = stamp; }
            TextRenderer.DrawText(g, subtitle, fonts.Compact, new Rectangle(title.X, P(29), title.Width, P(21)), Muted, Line);
        }

        var group = new Rectangle(start, P(12), P(100), P(32));
        Box(g, group, P(8), Hover, Color.Empty, 0);
        for (int i = 0; i < 2; i++)
        {
            bool horizontal = i == 1, active = horizontal == Horizontal;
            var target = new Target(horizontal ? Command.Horizontal : Command.Vertical);
            var button = new Rectangle(start + P(2 + i * 48), P(14), P(48), P(28));
            if (active) { Box(g, button, P(6), Color.White, Color.Empty, 0); }
            string label = horizontal ? "横向" : "纵向";
            hits.Add((button, target, label + "排版"));
            TextRenderer.DrawText(g, label, fonts.Secondary, button, active || hover == target ? Red : Ink,
                Line | TextFormatFlags.HorizontalCenter);
        }
        string folderHint = ActiveDay >= 0 && days[ActiveDay].Error is string issue ? $"打开截图目录（{issue}）" : "打开截图目录";
        DrawButton(g, new Rectangle(Width - P(69), P(12), P(31), P(32)), Glyph.Folder, new(Command.Folder), folderHint);
        DrawButton(g, new Rectangle(Width - P(36), P(12), P(31), P(32)), Glyph.Close, new(Command.Close), "关闭（Esc）");
    }

    private void DrawTimeline(Graphics g)
    {
        int active = ActiveDay, step = DateStep, length = DateSlots;
        double cursor = Math.Clamp(timeline, 0, days.Count - 1);
        double origin = DateStart;
        int first = (int)origin;
        bool pinned = length > 2;
        int skip = pinned ? 1 : 0;
        Point Dot(double slot)
        {
            int along = P(6) + step / 2 + (int)Math.Round(slot * step);
            return Horizontal ? new(along, Head + Rail - P(6)) : new(Rail - P(8), Head + along);
        }
        using var rule = new Pen(Divider, P(1));
        g.DrawLine(rule, Dot(0), Dot(length - 1));

        void DrawDay(int index, double slot, Rectangle clip)
        {
            var day = days[index];
            var target = new Target(Command.Day, Day: index);
            var point = Dot(slot);
            var area = Horizontal ? new Rectangle(point.X - step / 2, Head, step, Rail) :
                new Rectangle(0, point.Y - step / 2, Rail, step);
            var hit = Rectangle.Intersect(area, clip);
            if (hit.Width <= 0 || hit.Height <= 0) { return; }
            hits.Add((hit, target, day.DateLabel));
            if (Horizontal) { area.Height -= P(10); }
            else { area.Width -= P(19); }
            var color = index == active ? Red : target == hover ? Ink : Muted;
            string label = day.Date == today ? "今天" : day.Date == today.AddDays(-1) ? "昨天" : day.ShortLabel;
            if (day.Date.Year != today.Year && label == day.ShortLabel)
            {
                // 窄竖栏只在可见年份的起点标年，跨年时可直接区分同月同日。
                if (Horizontal) { label = day.Date.ToString("yy.MM.dd"); }
                else if (index == first + skip || index == 0 || days[index - 1].Date.Year != day.Date.Year)
                {
                    var year = new Rectangle(area.X, area.Y, area.Width, P(17));
                    TextRenderer.DrawText(g, day.Date.Year.ToString(), UiFonts.For(UiFontSize.Small).Compact, year, color,
                        ContentLine | TextFormatFlags.Right);
                    area.Y += year.Height;
                    area.Height -= year.Height;
                }
            }
            TextRenderer.DrawText(g, label, fonts.Compact, area, color, ContentLine |
                (Horizontal ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Right));
            using var dot = new SolidBrush(target == hover ? Muted : Edge);
            int r = P(3);
            g.FillEllipse(dot, point.X - r, point.Y - r, 2 * r, 2 * r);
        }

        // 固定“今天”，余下的日期连续平移。按钮与文字使用同一个裁剪区，避免点到被遮挡的日期。
        if (pinned) { DrawDay(0, 0, ClientRectangle); }
        int begin = P(6) + step * skip, span = (length - skip) * step;
        var clip = Horizontal ? new Rectangle(begin, Head, span, Rail) : new Rectangle(0, Head + begin, Rail, span);
        var saved = g.Save();
        g.SetClip(clip);
        for (int i = first + skip; i < Math.Min(days.Count, first + length + 1); i++)
        {
            DrawDay(i, i - origin, clip);
        }
        g.Restore(saved);
        // 当前日期滚出可见范围时不把选中标记贴到其它日期。“今天”固定在第一个位置。
        double markerSlot = pinned && cursor == 0 ? 0 : cursor - origin;
        if (dateOffset.HasValue && !(pinned && active == 0) && (markerSlot < skip || markerSlot > length - 1)) { return; }
        var marker = Dot(markerSlot);
        using var halo = new SolidBrush(Color.FromArgb(30, Red));
        using var center = new SolidBrush(Red);
        int radius = P(4);
        g.FillEllipse(halo, marker.X - 2 * radius, marker.Y - 2 * radius, 4 * radius, 4 * radius);
        g.FillEllipse(center, marker.X - radius, marker.Y - radius, 2 * radius, 2 * radius);
    }

    private void DrawRow(Graphics g, HistoryEntry item, int position)
    {
        var card = CardAt(position);
        var area = ThumbnailAt(position);
        bool hovered = hover.Image == item;
        Box(g, card, P(9), Color.White, hovered ? Edge : Divider, P(1) * .8f);
        bool loaded = thumbnails.TryGetValue(item, out var thumbnail);
        if (thumbnail == null)
        {
            Box(g, area, P(6), Hover, Color.Empty, 0);
            if (loaded) { TextRenderer.DrawText(g, "图片无法读取", fonts.Compact, area, Muted, ContentLine | TextFormatFlags.HorizontalCenter); }
        }
        else
        {
            int x = area.X + (area.Width - thumbnail.Width) / 2;
            int y = area.Y + (area.Height - thumbnail.Height) / 2;
            g.DrawImageUnscaled(thumbnail, x, y);
            bool isToday = DateOnly.FromDateTime(item.Time) == today;
            if (hovered || TimeDisplay == HistoryTimeDisplay.Always || (TimeDisplay == HistoryTimeDisplay.PastDays && !isToday))
            {
                // 日期由标题和时间轴展示，缩略图统一只显示时分秒。图钉和删除的热区仍然只在悬停时出现。
                if (!stamps.TryGetValue(item, out var stamp))
                {
                    string text = item.Time.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
                    stamp = (text, TextRenderer.MeasureText(g, text, fonts.Compact, Size.Empty, Line).Width + P(10));
                    stamps.Add(item, stamp);
                }
                int h = fonts.Compact.Height + P(3);
                var chip = new Rectangle(area.Left + P(2), area.Bottom - h - P(2), stamp.Width, h);
                Box(g, chip, P(5), Color.FromArgb(164, 24, 23, 22), Color.Empty, 0);
                TextRenderer.DrawText(g, stamp.Stamp, fonts.Compact, chip, Color.White, ContentLine | TextFormatFlags.HorizontalCenter);
            }
        }
        // 只为鼠标所在的缩略图绘制并登记按钮。隐藏时整张图都能复制，不留下删除热区。
        if (hovered)
        {
            int side = P(29), right = area.Right - side;
            DrawButton(g, new Rectangle(right, area.Top, side, side), Glyph.Delete, new(Command.Delete, item), "删除图片（移至回收站）");
            DrawButton(g, new Rectangle(right, area.Bottom - side, side, side), Glyph.Pin, new(Command.Pin, item), "钉在桌面");
        }
        hits.Add((area, new Target(Command.Copy, item), "复制图片"));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (days.Count > 0 && hits.Count > 0 && DateArea.Contains(e.ClipRectangle))
        {
            // 独立滚动只更新日期及其命中区域，保留图片按钮，避免每一帧都重画缩略图。
            hits.RemoveAll(h => h.Item.Action == Command.Day);
            DrawTimeline(g);
            if (pointer is Point current && !scrolling) { UpdateHover(current); }
            return;
        }
        hits.Clear();
        DrawHeader(g);
        if (days.Count == 0)
        {
            TextRenderer.DrawText(g, notice, fonts.Secondary,
                new Rectangle(P(16), Head, Width - P(32), Height - Head), Muted,
                TextFormatFlags.WordBreak | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            return;
        }
        DrawTimeline(g);
        var saved = g.Save();
        var view = Viewport;
        g.SetClip(view);
        using var line = new Pen(Divider, P(1));
        for (int i = DayAt(offset); i < days.Count && days[i].Top < offset + ViewLength; i++)
        {
            var day = days[i];
            int pos = day.Top - offset;
            if (i > 0)
            {
                int boundary = pos + DayGap / 2;
                if (Horizontal) { g.DrawLine(line, view.X + boundary, view.Top + P(9), view.X + boundary, view.Bottom - P(9)); }
                else { g.DrawLine(line, view.Left + P(9), view.Y + boundary, view.Right - P(9), view.Y + boundary); }
            }
            if (day.Items is { Count: > 0 }) { continue; }
            var placeholder = CardAt(pos + DayGap);
            Box(g, placeholder, P(8), Hover, Color.Empty, 0);
            if (day.Items != null)
            {
                TextRenderer.DrawText(g, day.Error ?? (day.Date == today ? "今天还没有截图" : "暂无图片"),
                    fonts.Secondary, placeholder, Muted, ContentLine | TextFormatFlags.HorizontalCenter);
            }
        }
        foreach (var row in VisibleRows()) { DrawRow(g, row.Item, row.Position); }
        g.Restore(saved);
        // 首次加载、滚动停下或鼠标直接从右边移入时，用刚绘制的位置同步悬停目标和提示。
        if (pointer is Point p && !scrolling) { UpdateHover(p); }
        if (Limit > 0)
        {
            int thumb = Math.Max(P(24), (int)((long)ViewLength * ViewLength / (Limit + ViewLength)));
            int start = (int)((long)offset * (ViewLength - thumb) / Limit);
            var bar = Horizontal ? new Rectangle(view.Left + start, Height - P(6), thumb, P(3)) :
                new Rectangle(Width - P(7), view.Top + start, P(3), thumb);
            Box(g, bar, P(2), Edge, Color.Empty, 0);
        }
    }

    private (Rectangle Area, Target Item, string Hint) Hit(Point p) =>
        hits.FirstOrDefault(h => h.Area.Contains(p) && (h.Item.Image == null || Viewport.Contains(p)));

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);
    protected override void OnMouseDown(MouseEventArgs e)
    {
        CancelPreview();
        if (busy || e.Button != MouseButtons.Left) { return; }
        // 滚动和异步展开日期后，先重绘本帧的命中区，禁止沿用上一个位置的删除目标。
        Update();
        pressed = Hit(e.Location).Item;
        if (pressed != default && scrolling)
        {
            // 按下时即冻结点击目标，不能让下一帧挪动日期或把鼠标按下状态清空。
            StopMotion();
            destination = offset;
            if (dateOffset.HasValue) { dateDestination = dateOffset.Value; }
        }
        if (pressed == default && e.Y < Head)
        {
            Capture = false;
            SendMessage(Handle, 0xA1, 2, 0); // WM_NCLBUTTONDOWN / HTCAPTION
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        pointer = e.Location;
        // 横向列表上方有时间轴和标题栏，经过这段区域时给鼠标留出跨窗时间。
        if (previewExit.Enabled) { DelayPreviewExit(); }
        // 独立滚动时间轴时图片并未移动，光标转入缩略图应立即显示按钮。
        if (!scrolling || dateOffset.HasValue) { UpdateHover(e.Location); }
    }

    private void UpdateHover(Point location)
    {
        var hit = Hit(location);
        if (hit.Item == hover) { return; }
        CancelPendingPreview();
        hover = hit.Item;
        Cursor = hover == default ? Cursors.Default : Cursors.Hand;
        // 只在图片上等待预览，按钮仍显示操作提示。避免“复制图片”气泡同时遮住缩略图。
        tips.SetToolTip(this, hover.Action == Command.Copy ? null : hit.Hint);
        if (preview != null && hover.Image == preview.Item)
        {
            // 返回原缩略图（含浮动按钮）时保留大图的缩放和拖动位置。
            previewExit.Stop();
        }
        else
        {
            DelayPreviewExit();
            if (hover.Action == Command.Copy && !busy && pressed == default) { previewDelay.Start(); }
        }
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        pointer = null;
        ResetPointer(crossing: true);
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        Update();
        var target = pressed;
        pressed = default;
        if (busy || e.Button != MouseButtons.Left || target != Hit(e.Location).Item) { return; }
        switch (target.Action)
        {
            case Command.Close: Close(); break;
            case Command.Vertical: SelectLayout(HistoryLayout.Vertical); break;
            case Command.Horizontal: SelectLayout(HistoryLayout.Horizontal); break;
            case Command.Day: Jump(target.Day); break;
            case Command.Folder:
                try
                {
                    if (!Directory.Exists(Folder)) { throw new DirectoryNotFoundException("截图目录不可用。"); }
                    Process.Start(new ProcessStartInfo(Folder) { UseShellExecute = true })?.Dispose();
                }
                catch (Exception ex) { MessageBox.Show(ex.GetBaseException().Message, "打开截图目录"); }
                break;
            case Command.Pin or Command.Copy or Command.Delete:
                if (target.Image != null) { _ = ActAsync(target.Image, target.Action); }
                break;
        }
    }

    private async Task ActAsync(HistoryEntry item, Command action)
    {
        busy = true;
        try
        {
            if (action == Command.Delete)
            {
                // Shell 回收操作在 STA 上完成，成功后才更新行和时间轴。
                var day = days.FirstOrDefault(d => d.Items?.Contains(item) == true);
                if (day == null) { return; }
                item.Recycle(RecycleFile);
                if (IsDisposed) { return; }
                day.Items!.Remove(item);
                DropThumbnail(item);
                if (day.Items.Count == 0 && day.Date != today) { days.Remove(day); }
                ArrangeDays();
                ScrollTo(offset, false);
                return;
            }
            using var image = await Task.Run(() => item.Read());
            if (IsDisposed) { return; }
            if (action == Command.Pin)
            {
                var area = Screen.FromControl(this).WorkingArea;
                var size = HistoryEntry.Fit(image.Size, new Size(area.Width * 9 / 10, area.Height * 9 / 10));
                var bounds = new Rectangle(area.Left + (area.Width - size.Width) / 2, area.Top + (area.Height - size.Height) / 2,
                    size.Width, size.Height);
                ShowPin(image, bounds);
            }
            else if (!await ImageFinish.CopyAsync(this, image)) { return; }
            Close();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!IsDisposed) { MessageBox.Show(this, ex.GetBaseException().Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }
        finally { busy = false; }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (busy) { return; }
        // Windows 关闭“悬停时滚动非活动窗口”时，滚轮会发给仍有焦点的历史窗。
        if (preview != null)
        {
            var at = preview.PointToClient(PointToScreen(e.Location));
            if (preview.ClientRectangle.Contains(at) || preview.Capture)
            {
                preview.ZoomAt(at, e.Delta);
                if (e is HandledMouseEventArgs handled) { handled.Handled = true; }
                return;
            }
        }
        pointer = e.Location;
        if (DateArea.Contains(e.Location)) { ScrollDates(e.Delta); }
        else { ScrollTo(destination - e.Delta * Row / 240, true); }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (busy) { return true; }
        if (presetButton != null && keyData is (Keys.Control | Keys.Tab) or (Keys.Control | Keys.Shift | Keys.Tab))
        {
            int step = keyData.HasFlag(Keys.Shift) ? -1 : 1;
            SelectPreset(presets[(Array.IndexOf(presets, Preset) + step + presets.Length) % presets.Length]);
            return true;
        }
        if (presetButton != null && keyData == (Keys.Alt | Keys.Down))
        {
            presetButton.PerformClick();
            return true;
        }
        switch (keyData)
        {
            case Keys.Escape: Close(); return true;
            case Keys.Home: ScrollTo(0, false); return true;
            case Keys.End: ScrollTo(Limit, false); return true;
            case Keys.Up or Keys.Left: ScrollTo(destination - Row, true); return true;
            case Keys.Down or Keys.Right: ScrollTo(destination + Row, true); return true;
            case Keys.PageUp: ScrollTo(destination - ViewLength, true); return true;
            case Keys.PageDown: ScrollTo(destination + ViewLength, true); return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
