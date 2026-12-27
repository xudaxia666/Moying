using System.Diagnostics;
using System.Runtime.InteropServices;
using static NTLauncher.LauncherStyle;

namespace NTLauncher.History;

internal sealed partial class HistoryForm : Form
{
    private readonly ArchivePreset[] presets;
    internal ArchivePreset Preset { get; private set; }
    internal string Folder => Preset.Folder;
    private readonly UiFonts fonts;
    internal Action<string>? RecycleFile { get; init; }
    internal Action<Bitmap, Rectangle> ShowPin { get; init; } = (image, bounds) => new PinnedCaptureForm(image, bounds).Show();
    internal Func<int> ReadZoomStep { get; init; } = static () => ImageZoom.DefaultStep;
    internal HistoryTimeDisplay TimeDisplay { get; set; } = HistoryTimeDisplay.PastDays;
    internal event Action<HistoryLayout>? LayoutSelected;
    private HistoryLayout layout;
    private bool Horizontal => layout == HistoryLayout.Horizontal;
    private readonly ToolTip tips = new() { InitialDelay = 450, ReshowDelay = 120 };
    private CancellationTokenSource lifetime = new();
    private bool scrolling;
    private int motion;
    private double timeline;
    // 单独浏览时间轴时只移动日期窗口。图片位置、标题和高亮都以实际正在看的图片为准。
    private double? dateOffset;
    private double dateDestination;
    private readonly DateOnly today = DateOnly.FromDateTime(DateTime.Today);
    private List<HistoryDay> days = [];
    private readonly Dictionary<HistoryEntry, Bitmap?> thumbnails = [];
    private readonly LinkedList<HistoryEntry> recent = new();
    private long memory;
    private bool pumping, busy;
    private int offset, destination, extent;
    private string notice = "正在读取截图目录…";
    private int P(int value) => LogicalToDeviceUnits(value);
    private int Head => P(56);
    private int DayGap => P(6);
    private int Row => P(Horizontal ? 193 : 126);
    private int Rail => P(Horizontal ? 42 : 66);
    private Rectangle DateArea => Horizontal ? new(0, Head, Width, Rail) : new(0, Head, Rail, Height - Head);
    private int DateStep => P(Horizontal ? 66 : 39);
    private int DateSlots => Math.Min(days.Count, Math.Max(1, ViewLength / DateStep));
    private int LastDateOffset => days.Count - DateSlots;
    private double DateStart => dateOffset ?? Math.Clamp(timeline - DateSlots / 2, 0, LastDateOffset);
    // 两种排版共用一条滚动轴，只有绘制和命中时才把轴上的距离换成屏幕坐标。
    private Rectangle Viewport => Horizontal
        ? new(P(6), Head + Rail, ClientSize.Width - P(12), ClientSize.Height - Head - Rail - P(10))
        : new(Rail, Head, ClientSize.Width - Rail - P(10), ClientSize.Height - Head - P(7));
    private int ViewLength => Math.Max(1, Horizontal ? Viewport.Width : Viewport.Height);
    // 允许最后一天也停在视口起点。定位只看当前可见内容，后台补齐其它日期不会导致高亮倒跳。
    private int Limit => days.Count == 0 ? 0 : Math.Max(days[^1].Top, extent - ViewLength);
    private int FocusPosition => offset + Row / 3;
    private int ActiveDay => days.Count == 0 ? -1 : DayAt(FocusPosition);
    private Rectangle CardAt(int position)
    {
        var area = Viewport;
        if (Horizontal) { area.X += position; area.Width = Row; }
        else { area.Y += position; area.Height = Row; }
        area.Inflate(-P(3), -P(3));
        return area;
    }
    // 浮动操作不占列。解码和绘制共用四周等宽的内边距，横竖排都按完整可用区域等比缩放。
    private Rectangle ThumbnailAt(int position) => Rectangle.Inflate(CardAt(position), -P(4), -P(4));
    private Size ThumbnailSize => ThumbnailAt(0).Size;

    internal HistoryForm(string folder, UiFontSize size, HistoryLayout layout = HistoryLayout.Vertical)
        : this([], new(Folder: folder), size, layout) { }

    internal HistoryForm(ArchivePreset[] presets, ArchivePreset preset, UiFontSize size, HistoryLayout layout)
    {
        this.presets = presets;
        Preset = preset;
        this.layout = layout;
        fonts = UiFonts.For(size);
        Text = AccessibleName = AppIdentity.Caption("历史图片组");
        DoubleBuffered = ResizeRedraw = true;
        AutoScaleMode = AutoScaleMode.None;
        Font = fonts.Body;
        BackColor = Paper;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true;
        ShowInTaskbar = false;
        InitializePresetButton();
        previewDelay.Tick += PreviewReady;
        previewExit.Tick += (_, _) =>
        {
            previewExit.Stop();
            if (preview != null && !preview.Interacting && hover.Image != preview.Item) { ClosePreview(); }
        };
        var area = Screen.FromPoint(MousePosition).WorkingArea;
        Place(area, new Point(area.Left + area.Width / 2, area.Top + area.Height / 2));
        Shown += async (_, _) => await DiscoverAsync();
        Deactivate += (_, _) => { if (!busy && !Disposing && Visible) { Close(); } };
    }

    private void Place(Rectangle area, Point center)
    {
        int w = Math.Min(P(Horizontal ? 610 : 308), area.Width - P(16));
        int h = Math.Min(P(Horizontal ? 232 : 506), area.Height - P(24));
        Bounds = new Rectangle(Math.Clamp(center.X - w / 2, area.Left, area.Right - w),
            Math.Clamp(center.Y - h / 2, area.Top, area.Bottom - h), w, h);
        ArrangePresetButton();
    }

    private void SelectLayout(HistoryLayout next)
    {
        if (layout == next) { return; }
        busy = true;
        try
        {
            LayoutSelected?.Invoke(next);
            if (IsDisposed) { return; }
            // 尺寸变化时按正在浏览的图片定位，不能直接把纵向像素距离套到横向列表。
            int index = ActiveDay;
            int item = index < 0 ? 0 : Math.Max(0, (FocusPosition - days[index].Top - DayGap) / Row);
            layout = next;
            Place(Screen.FromControl(this).WorkingArea, new Point(Left + Width / 2, Top + Height / 2));
            foreach (var entry in recent.ToArray()) { DropThumbnail(entry); }
            ArrangeDays();
            ScrollTo(index < 0 ? 0 : days[index].Top + item * Row, false);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.GetBaseException().Message, "切换图片排版"); }
        finally { busy = false; }
    }

    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(nint window, ref Margins margins);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
    [StructLayout(LayoutKind.Sequential)]
    private struct Margins { public int Left, Right, Top, Bottom; }

    // 保留系统合成的窗外阴影，客户区自行画满整个窗口，不使用会占用点击区域的透明外框。
    protected override CreateParams CreateParams
    {
        get
        {
            var style = base.CreateParams;
            style.ClassStyle |= 0x20000; // CS_DROPSHADOW
            return style;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyFloatingFrame(Handle);
    }

    private static void ApplyFloatingFrame(nint window)
    {
        var margins = new Margins { Bottom = 1 };
        DwmExtendFrameIntoClientArea(window, ref margins);
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            int round = 2, noBorder = -2;
            DwmSetWindowAttribute(window, 33, ref round, sizeof(int));
            DwmSetWindowAttribute(window, 34, ref noBorder, sizeof(int));
        }
    }

    private async Task DiscoverAsync()
    {
        if (IsDisposed) { return; }
        // 目录与取消令牌必须来自同一次选择，后台开始执行时窗口可能已经切到下一组。
        string folder = Folder;
        var token = lifetime.Token;
        try
        {
            var found = await Task.Run(() => HistoryDay.Discover(folder, today, token), token);
            if (token.IsCancellationRequested) { return; }
            days = found;
            notice = "";
            ArrangeDays();
            Jump(0);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) { notice = "无法读取截图目录，请检查位置和访问权限。"; Invalidate(); }
        }
    }

    private void ArrangeDays()
    {
        extent = 0;
        foreach (var day in days)
        {
            day.Top = extent;
            extent += DayGap + Math.Max(1, day.Items?.Count ?? 1) * Row;
        }
        offset = Math.Min(offset, Limit);
        destination = Math.Min(destination, Limit);
    }

    private int DayAt(int position)
    {
        int lo = 0, hi = days.Count - 1;
        while (lo < hi)
        {
            int mid = lo + (hi - lo + 1) / 2;
            if (days[mid].Top <= position) { lo = mid; }
            else { hi = mid - 1; }
        }
        return lo;
    }

    private void Jump(int index)
    {
        if (index < 0 || index >= days.Count) { return; }
        // 浏览旧日期后定位图片时，保留相邻日期的位置。点“今天”同时重置时间轴。
        var keep = index == 0 ? null : dateOffset;
        ScrollTo(days[index].Top, false);
        dateOffset = keep;
    }

    private void ScrollDates(int delta)
    {
        if (days.Count == 0 || delta == 0) { return; }
        if (!dateOffset.HasValue)
        {
            // 停止图片惯性。即使所有日期都能显示，日期区的滚轮也不能穿透到图片列表。
            StopMotion();
            destination = offset;
            dateOffset = DateStart;
            dateDestination = Math.Round(dateOffset.Value);
            timeline = ActiveDay;
        }
        ResetPointer();
        dateDestination = Math.Clamp(dateDestination - delta * 3.0 / SystemInformation.MouseWheelScrollDelta, 0, LastDateOffset);
        if (!SystemInformation.IsMenuAnimationEnabled || dateOffset == dateDestination)
        {
            StopMotion();
            dateOffset = dateDestination;
            Invalidate(DateArea);
        }
        else if (!scrolling)
        {
            StartMotion();
        }
    }

    private void ScrollTo(int value, bool smooth)
    {
        CancelPreview();
        if (dateOffset.HasValue)
        {
            StopMotion();
            dateOffset = null;
            timeline = ActiveDay;
            Invalidate(DateArea);
        }
        destination = Math.Clamp(value, 0, Limit);
        if (!smooth || !SystemInformation.IsMenuAnimationEnabled)
        {
            StopMotion();
            MoveTo(destination);
            return;
        }
        if (scrolling || destination == offset) { return; }
        StartMotion();
    }

    private void StopMotion()
    {
        motion++;
        scrolling = false;
    }

    private void StartMotion()
    {
        // 仅滚动期间等待桌面合成帧，滚轮连发更新同一个目标。
        scrolling = true;
        int id = ++motion;
        long last = Stopwatch.GetTimestamp();
        _ = WindowVisibility.PostFrameAsync(this, last, () => AnimateFrame(id, last));
    }

    private void AnimateFrame(int id, long last)
    {
        if (id != motion || IsDisposed) { return; }
        long now = Stopwatch.GetTimestamp();
        double elapsed = Math.Min(50, Stopwatch.GetElapsedTime(last, now).TotalMilliseconds);
        if (dateOffset is double start)
        {
            double distanceToDate = dateDestination - start;
            dateOffset = Math.Abs(distanceToDate) < .01 ? dateDestination :
                start + distanceToDate * (1 - Math.Exp(-elapsed / 38));
            Invalidate(DateArea);
            if (dateOffset == dateDestination) { scrolling = false; return; }
        }
        else
        {
            int remaining = destination - offset;
            double blend = 1 - Math.Exp(-elapsed / 42);
            int distance = Math.Max(1, (int)Math.Round(Math.Abs(remaining) * blend));
            int next = Math.Abs(remaining) <= 3 ? destination : offset + Math.Sign(remaining) * distance;
            if (offset != next) { MoveTo(next); }
            double gap = ActiveDay - timeline;
            timeline = Math.Abs(gap) < .015 ? ActiveDay : timeline + gap * (1 - Math.Exp(-elapsed / 30));
            Invalidate();
            if (offset == destination && timeline == ActiveDay) { scrolling = false; return; }
        }
        _ = WindowVisibility.PostFrameAsync(this, now, () => AnimateFrame(id, now));
    }

    private void MoveTo(int value)
    {
        offset = Math.Clamp(value, 0, Limit);
        hits.Clear();
        ResetPointer();
        if (!scrolling) { timeline = ActiveDay; Invalidate(); }
        _ = PumpAsync();
    }

    private void ResetPointer(bool crossing = false)
    {
        if (crossing)
        {
            CancelPendingPreview();
            DelayPreviewExit();
        }
        else { CancelPreview(); }
        pressed = default;
        if (hover != default)
        {
            if (hover.Image != null) { Invalidate(); }
            hover = default;
            Cursor = Cursors.Default;
            tips.SetToolTip(this, null);
        }
    }

    // 只枚举窗口内的行。快速滚动时，每次后台任务返回后重新计算需求，不把途中经过的图片排满队列。
    private IEnumerable<(HistoryEntry Item, int Position)> VisibleRows(int preload = 0)
    {
        for (int i = DayAt(offset - preload); i < days.Count && days[i].Top < offset + ViewLength + preload; i++)
        {
            if (days[i].Items is not { } items) { continue; }
            int start = days[i].Top + DayGap - offset;
            int first = Math.Max(0, (-start - preload) / Row);
            for (int j = first; j < items.Count && start + j * Row < ViewLength + preload; j++)
            {
                yield return (items[j], start + j * Row);
            }
        }
    }

    private async Task PumpAsync()
    {
        if (pumping || IsDisposed || days.Count == 0) { return; }
        pumping = true;
        var token = lifetime.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                int first = DayAt(offset);
                int last = DayAt(offset + ViewLength + Row);
                int index = days.FindIndex(first, last - first + 1, d => d.Items == null);
                if (index >= 0)
                {
                    var day = days[index];
                    List<HistoryEntry> items;
                    try { items = await Task.Run(() => day.Load(token), token); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        items = [];
                        day.Error = "无法读取这一天的图片";
                    }
                    if (token.IsCancellationRequested) { return; }
                    // 占位区在可视区域上方展开时，锁住用户正在看的日期和相对位置。
                    var anchor = days[DayAt(offset)];
                    int old = anchor.Top;
                    day.Items = items;
                    if (items.Count > 1)
                    {
                        ArrangeDays();
                        hits.Clear();
                        offset = Math.Clamp(offset + anchor.Top - old, 0, Limit);
                        destination = Math.Clamp(destination + anchor.Top - old, 0, Limit);
                    }
                    if (!scrolling || dateOffset.HasValue) { Invalidate(); }
                    continue;
                }
                var item = VisibleRows().Concat(VisibleRows(Row)).Select(r => r.Item)
                    .FirstOrDefault(row => !thumbnails.ContainsKey(row));
                if (item == null) { break; }
                Size size = ThumbnailSize;
                Bitmap? image;
                try { image = await Task.Run(() => item.Read(size), token); }
                catch (Exception ex) when (ex is not OperationCanceledException) { image = null; }
                if (token.IsCancellationRequested) { image?.Dispose(); return; }
                if (size != ThumbnailSize || !VisibleRows(Row).Any(row => row.Item == item)) { image?.Dispose(); continue; }
                thumbnails.Add(item, image);
                recent.AddLast(item);
                memory += Bytes(image);
                // 仅缓存缩略图，不将敏感截图再复制到磁盘；损坏图片也占一个名额，避免反复解码。
                while (recent.Count > 40 || memory > 32 * 1024 * 1024 && recent.Count > 10)
                {
                    DropThumbnail(recent.First!.Value);
                }
                if (!scrolling || dateOffset.HasValue) { Invalidate(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            // 旧组的读取可能晚于新组才结束，不能在这里解开新组的加载保护。
            if (!token.IsCancellationRequested) { pumping = false; }
        }
    }

    private static long Bytes(Bitmap? bitmap) => bitmap == null ? 0 : (long)bitmap.Width * bitmap.Height * 4;
    private void DropThumbnail(HistoryEntry item)
    {
        if (thumbnails.Remove(item, out var image))
        {
            recent.Remove(item);
            stamps.Remove(item);
            memory -= Bytes(image);
            image?.Dispose();
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        int next = (int)Math.Round(offset * (double)e.DeviceDpiNew / e.DeviceDpiOld);
        base.OnDpiChanged(e);
        ArrangePresetButton();
        ClearIcons();
        foreach (var item in recent.ToArray()) { DropThumbnail(item); }
        ArrangeDays();
        ScrollTo(next, false);
    }

    private void ReleasePictures()
    {
        lifetime.Cancel();
        lifetime.Dispose();
        StopMotion();
        pointer = null;
        ResetPointer();
        hits.Clear();
        foreach (var image in thumbnails.Values) { image?.Dispose(); }
        thumbnails.Clear();
        stamps.Clear();
        recent.Clear();
        days.Clear();
        memory = 0;
        pumping = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !lifetime.IsCancellationRequested)
        {
            presetMenu?.Close();
            ReleasePictures();
            previewDelay.Dispose();
            previewExit.Dispose();
            tips.Dispose();
            ClearIcons();
        }
        base.Dispose(disposing);
    }
}
