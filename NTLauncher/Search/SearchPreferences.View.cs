using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using static NTLauncher.LauncherStyle;

namespace NTLauncher.Search;

internal sealed partial class SearchPreferences
{
    private readonly LauncherHeader header;
    private readonly SettingsSection pathsTab = new("排除路径", Glyph.Folder),
        disksTab = new("磁盘范围", Glyph.Storage), updateTab = new("更新与加速", Glyph.Refresh);
    private readonly Panel scrolling = new() { AutoScroll = true }, paths = new(), storage = new(), update = new();
    private readonly Panel steps = new() { BackColor = Color.White }, number = new() { BackColor = Color.White };
    private readonly Button minus = SearchForm.ActionButton("−"), plus = SearchForm.ActionButton("+");
    private readonly Label caption = Caption("排除路径"), empty = Caption(""),
        diskTitle = Caption("磁盘索引"), diskHint = Caption("本机磁盘自动收录。移动存储按设备单独选择。"),
        portableTitle = Caption("移动存储"), noDevices = Caption("未连接移动存储"),
        updateTitle = Caption("索引更新"), updateHint = Caption("定时合并文件变更，最长 24 小时。权限变化优先处理。"),
        serviceTitle = Caption("索引加速"), serviceHint = Caption("关闭加速后继续使用普通搜索。\n要卸载服务，请前往 Windows「已安装的应用」。"),
        repairHint = Caption("安装或修复需要管理员许可。"), info = Caption("");
    private readonly Panel details = new() { AccessibleName = "磁盘索引状态" };
    private SearchSession.VolumeStatus[] volumeRows = [];
    private readonly ToolTip tips = new();
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 1500 };
    private bool hasFeedback;
    private int P(int value) => LogicalToDeviceUnits(value);
    private (SettingsSection Tab, Panel Panel)[] Pages => [(pathsTab, paths), (disksTab, storage), (updateTab, update)];

    private static Label Caption(string text) => new()
    {
        Text = text, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Ink, AutoEllipsis = true, UseMnemonic = false
    };

    protected override CreateParams CreateParams
    {
        get
        {
            var style = base.CreateParams;
            style.ClassStyle |= 0x20000; // CS_DROPSHADOW
            return style;
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            int round = 2;
            DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
        }
    }

    private void BuildView()
    {
        ClientSize = new Size(P(672), P(550));
        foreach (var label in new[] { caption, diskTitle, portableTitle, updateTitle, serviceTitle }) { label.Font = fonts.Heading; }
        foreach (var hint in new[] { info, diskHint, noDevices, empty, updateHint, serviceHint, repairHint })
        {
            hint.Font = fonts.Compact;
            hint.ForeColor = Muted;
        }
        filter.Font = excluded.Font = fonts.Secondary;
        empty.TextAlign = ContentAlignment.MiddleCenter;
        empty.BackColor = Color.White;
        foreach (var (tab, panel) in Pages)
        {
            tab.Click += (_, _) => SwitchTo(tab);
            Controls.Add(tab);
            scrolling.Controls.Add(panel);
        }
        Controls.AddRange([scrolling, header, rebuild, info, cancel, save]);
        paths.Controls.AddRange([filterBox, caption, empty, excluded, add, remove, restore]);
        paths.Paint += PaintPaths;
        excluded.DrawItem += PaintPath;
        excluded.GotFocus += (_, _) => paths.Invalidate();
        excluded.LostFocus += (_, _) => paths.Invalidate();
        excluded.MouseMove += (_, e) =>
        {
            int index = excluded.IndexFromPoint(e.Location);
            string path = index >= 0 ? (string)excluded.Items[index]! : "";
            if (tips.GetToolTip(excluded) != path) { tips.SetToolTip(excluded, path); }
        };
        tips.SetToolTip(excluded, "按 Ctrl 或 Shift 多选，Delete 移除。");
        tips.SetToolTip(restore, "补回默认排除路径，同时保留自定义规则。");
        tips.SetToolTip(rebuild, "保存当前设置并重新建立索引。");
        storage.Controls.AddRange([diskTitle, diskHint, details, portableTitle, noDevices]);
        details.Paint += PaintDisks;
        storage.Controls.AddRange(disks);
        noDevices.Visible = disks.Length == 0;
        storage.Paint += (_, e) => DividerAt(e.Graphics, storage, portableTitle.Top - P(14));
        update.Controls.AddRange([updateTitle, mode, steps, unit, updateHint, serviceTitle, fast, serviceHint, repairHint, repair]);
        update.Paint += (_, e) =>
        {
            DividerAt(e.Graphics, update, P(112));
            DrawStepper(e.Graphics);
        };
        minus.AccessibleName = "减小周期";
        plus.AccessibleName = "增大周期";
        minus.Click += (_, _) => interval.DownButton();
        plus.Click += (_, _) => interval.UpButton();
        interval.GotFocus += (_, _) => update.Invalidate();
        interval.LostFocus += (_, _) => update.Invalidate();
        number.Controls.Add(interval);
        steps.Controls.AddRange([minus, number, plus]);
        refresh.Tick += (_, _) => UpdateStatus();
        SwitchTo(pathsTab);
        Shown += (_, _) =>
        {
            FitWindow();
            UpdateStatus();
            refresh.Start();
            filter.Focus();
        };
        DpiChanged += (_, _) => BeginInvoke(new Action(() => { FitWindow(); MeasurePaths(); }));
    }

    private void FitWindow()
    {
        var area = Screen.FromControl(this).WorkingArea;
        int w = Math.Min(P(672), area.Width - P(16)), h = Math.Min(P(550), area.Height - P(16));
        Bounds = new Rectangle(Math.Clamp(Left, area.Left, area.Right - w), Math.Clamp(Top, area.Top, area.Bottom - h), w, h);
        ArrangeView();
    }

    private void SwitchTo(SettingsSection current)
    {
        scrolling.AutoScrollPosition = Point.Empty;
        foreach (var (tab, panel) in Pages)
        {
            tab.Expanded = current == tab;
            tab.AccessibleDescription = tab.Expanded ? "当前分组" : "切换分组";
            panel.Visible = tab.Expanded;
            tab.Invalidate();
        }
        ArrangeView();
    }

    private void ArrangeView()
    {
        int body = P(78), footer = Height - P(72);
        header.SetBounds(0, 0, Width, P(62));
        header.Arrange(LauncherPage.IndexSettings);
        int i = 0;
        foreach (var (tab, _) in Pages) { tab.SetBounds(P(16), body + P(i++ * 50), P(148), P(44)); }
        scrolling.SetBounds(P(208), body, Math.Max(1, Width - P(228)), Math.Max(1, footer - body - P(14)));
        int w = Math.Max(P(384), scrolling.Width - (scrolling.Height < P(384) ? SystemInformation.VerticalScrollBarWidth : 0));
        paths.SetBounds(0, 0, w, P(384));
        caption.SetBounds(0, 0, w - P(214), P(36));
        filterBox.SetBounds(w - P(210), 0, P(210), P(36));
        excluded.SetBounds(P(5), P(54), w - P(10), P(272));
        ArrangeRows();
        empty.Bounds = excluded.Bounds;
        add.SetBounds(0, P(348), P(88), P(35));
        remove.SetBounds(P(96), P(348), P(72), P(35));
        restore.SetBounds(w - P(102), P(348), P(102), P(35));
        update.SetBounds(0, 0, w, P(340));
        ArrangeUpdate();
        UpdateStatus();
        rebuild.SetBounds(P(20), footer + P(18), P(108), P(36));
        save.SetBounds(Width - P(132), rebuild.Top, P(112), P(36));
        cancel.SetBounds(save.Left - P(85), rebuild.Top, P(75), P(36));
        info.SetBounds(rebuild.Right + P(16), footer + P(5), Math.Max(1, cancel.Left - rebuild.Right - P(28)), P(62));
        Invalidate();
    }

    private void ArrangeUpdate()
    {
        bool timed = mode.Value == UpdateMode.Periodic;
        int w = update.Width;
        updateTitle.SetBounds(0, 0, P(102), P(38));
        steps.Visible = unit.Visible = timed;
        int modeWidth = P(timed ? 95 : 130);
        unit.SetBounds(w - P(89), 0, P(89), P(36));
        steps.SetBounds(unit.Left - P(126), P(3), P(114), P(30));
        // 只露出原数值框的编辑区，保留键盘输入和上下限校验，避免系统箭头与加减按钮重叠。
        minus.SetBounds(0, 0, P(28), steps.Height);
        plus.SetBounds(steps.Width - P(28), 0, P(28), steps.Height);
        number.SetBounds(minus.Right, 0, plus.Left - minus.Right, steps.Height);
        interval.SetBounds(0, (number.Height - interval.PreferredHeight) / 2, number.Width + P(18), interval.PreferredHeight);
        mode.SetBounds((timed ? steps.Left - P(10) : w) - modeWidth, 0, modeWidth, P(36));
        updateHint.SetBounds(0, P(43), w, P(46));
        serviceTitle.SetBounds(0, P(132), w, P(36));
        fast.SetBounds(0, P(174), w, P(39));
        serviceHint.SetBounds(0, P(215), w, P(54));
        repairHint.SetBounds(0, P(281), w - P(134), P(36));
        repair.SetBounds(w - P(124), P(281), P(124), P(36));
        update.Invalidate();
    }

    private void UpdateStatus()
    {
        if (!hasFeedback && info.Text != session.Status)
        {
            info.Text = session.Status;
            tips.SetToolTip(info, info.Text);
        }
        if (!disksTab.Expanded) { return; }
        var current = session.VolumeStatuses.ToArray();
        int w = Math.Max(P(360), scrolling.Width - SystemInformation.VerticalScrollBarWidth);
        string text = current.Length == 0 ? session.Status : string.Join(Environment.NewLine, current);
        if (details.AccessibleDescription == text && storage.Width == w) { return; }
        volumeRows = current;
        details.AccessibleDescription = text;
        tips.SetToolTip(details, text);
        diskTitle.SetBounds(0, 0, w, P(36));
        diskHint.SetBounds(0, P(37), w, P(36));
        details.SetBounds(0, P(82), w, Math.Max(1, current.Length) * P(63));
        details.Invalidate();
        portableTitle.SetBounds(0, details.Bottom + P(30), w, P(36));
        int top = portableTitle.Bottom + P(8);
        noDevices.SetBounds(0, top, w, P(38));
        for (int i = 0; i < disks.Length; i++) { disks[i].SetBounds(0, top + i * P(43), w, P(41)); }
        storage.SetBounds(0, scrolling.AutoScrollPosition.Y, w, top + Math.Max(1, disks.Length) * P(43));
        storage.Invalidate();
    }

    private void PaintDisks(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (volumeRows.Length == 0)
        {
            TextRenderer.DrawText(g, details.AccessibleDescription, fonts.Secondary, details.ClientRectangle, Muted, Line | TextFormatFlags.EndEllipsis);
            return;
        }
        int row = P(63), width = details.Width;
        using var line = new Pen(Divider);
        for (int i = 0; i < volumeRows.Length; i++)
        {
            int y = row * i;
            var disk = volumeRows[i];
            if (i > 0) { g.DrawLine(line, P(46), y, width, y); }
            Box(g, new Rectangle(0, y + P(13), P(36), P(36)), P(8), Hover, Color.Empty, 0);
            LauncherStyle.Icon(g, Glyph.Storage, P(18), y + P(31), P(20), Ink);
            string count = $"{disk.Count:N0} 项";
            int top = y + P(6), left = P(48), right = width - P(3);
            int countWidth = TextRenderer.MeasureText(g, count, fonts.Body, Size.Empty, Line).Width;
            TextRenderer.DrawText(g, disk.Root, fonts.Body, new Rectangle(left, top, right - left - countWidth - P(10), P(26)),
                Ink, Line | TextFormatFlags.PathEllipsis);
            TextRenderer.DrawText(g, count, fonts.Body, new Rectangle(right - countWidth, top, countWidth, P(26)), Ink, Line);
            int engineWidth = TextRenderer.MeasureText(g, disk.Engine, fonts.Compact, Size.Empty, Line).Width + P(12);
            TextRenderer.DrawText(g, disk.Engine, fonts.Compact, new Rectangle(left, y + P(32), engineWidth, P(22)), Muted, Line);
            TextRenderer.DrawText(g, disk.State, fonts.Compact,
                new Rectangle(left + engineWidth, y + P(32), right - left - engineWidth, P(22)),
                disk.Ready ? CaptureStyle.Teal : Muted, Line | TextFormatFlags.Right | TextFormatFlags.EndEllipsis);
        }
    }

    private void Feedback(string message, bool error = false)
    {
        hasFeedback = true;
        info.ForeColor = error ? Red : CaptureStyle.Teal;
        info.Text = message;
        tips.SetToolTip(info, message);
    }

    private void MeasurePaths()
    {
        int longest = 0;
        foreach (string path in excluded.Items)
        {
            longest = Math.Max(longest, TextRenderer.MeasureText(path, excluded.Font).Width);
        }
        excluded.HorizontalExtent = longest + P(38);
        ArrangeRows();
        tips.SetToolTip(caption, caption.Text);
    }

    private void ArrangeRows()
    {
        // 给长路径的横向滚动条留出高度，最末一行也完整显示。
        int scroll = excluded.HorizontalExtent > excluded.Width - SystemInformation.VerticalScrollBarWidth ?
            SystemInformation.HorizontalScrollBarHeight : 0;
        excluded.ItemHeight = Math.Max(1, (P(272) - scroll) / 8);
        excluded.Height = 8 * excluded.ItemHeight + scroll;
    }

    private void PaintPaths(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Box(g, Rectangle.Inflate(excluded.Bounds, P(4), P(5)), P(8), Color.White, excluded.Focused ? Red : Divider, DeviceDpi / 96f);
    }

    private void PaintPath(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= excluded.Items.Count) { return; }
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        string path = (string)excluded.Items[e.Index]!;
        var area = e.Bounds;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        g.FillRectangle(Brushes.White, area);
        if (selected) { Box(g, Rectangle.Inflate(area, 0, -P(1)), P(6), Color.FromArgb(250, 235, 230), Color.Empty, 0); }
        LauncherStyle.Icon(g, SearchExclusions.Pattern(path) ? Glyph.Search : Glyph.Folder,
            area.X + P(17), area.Y + area.Height / 2f, P(15), selected ? Red : Muted);
        TextRenderer.DrawText(g, path, excluded.Font, new Rectangle(area.X + P(34), area.Y, area.Width - P(34), area.Height),
            selected ? Red : Ink, Line);
        if ((e.State & DrawItemState.Focus) != 0 && ShowFocusCues) { e.DrawFocusRectangle(); }
    }

    private void DrawStepper(Graphics g)
    {
        if (!steps.Visible) { return; }
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Box(g, Rectangle.Inflate(steps.Bounds, P(2), P(2)), P(5), Color.White, steps.ContainsFocus ? Red : Edge, DeviceDpi / 96f);
    }

    private static void DividerAt(Graphics g, Control parent, int y)
    {
        using var line = new Pen(Divider);
        g.DrawLine(line, 0, y, parent.Width, y);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var line = new Pen(Divider);
        e.Graphics.DrawLine(line, P(180), P(78), P(180), Height - P(88));
        e.Graphics.DrawLine(line, P(20), Height - P(72), Width - P(20), Height - P(72));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { refresh.Dispose(); tips.Dispose(); }
        base.Dispose(disposing);
    }
}
