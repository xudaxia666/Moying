using System.ComponentModel;

namespace NTLauncher.Search;

// 范围变更只在保存时生效。移动设备记卷标识，拔出后不把偏好转给占用原盘符的另一台设备。
internal sealed class SearchPreferences : Form
{
    private readonly SearchSession session;
    private readonly SearchVolume[] volumes;
    private readonly List<string> draftPaths;
    private readonly TextBox filter = new() { AccessibleName = "筛选排除路径", PlaceholderText = "筛选路径（** 表示任意层级）" };
    private readonly CheckedListBox disks = new() { CheckOnClick = true, IntegralHeight = false, AccessibleName = "可选移动存储" };
    private readonly ListBox excluded = new()
    {
        IntegralHeight = false, HorizontalScrollbar = true, AccessibleName = "排除路径",
        SelectionMode = SelectionMode.MultiExtended
    };
    private readonly CheckBox fast = new() { Text = "启用 NTFS 快速索引服务", AutoSize = true };
    private readonly ComboBox mode = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "索引更新方式" };
    private readonly NumericUpDown interval = new() { Minimum = 1, AccessibleName = "索引更新周期" };
    private readonly ComboBox unit = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "更新周期单位" };
    private enum IntervalUnit { Seconds = 1, Minutes = 60, Hours = 3600 }
    private static readonly IntervalUnit[] Units = Enum.GetValues<IntervalUnit>();
    private int UnitSeconds => (int)Units[unit.SelectedIndex];
    internal bool ScopeChanged { get; private set; }
    private readonly Button save = SearchForm.ActionButton("保存设置", true);
    private readonly Button rebuild = SearchForm.ActionButton("重新建库");
    private readonly Button repair = SearchForm.ActionButton("安装 / 修复");
    private readonly Label info = new() { AutoSize = false, ForeColor = CaptureStyle.Muted, UseMnemonic = false };
    private bool busy;
    public SearchPreferences(SearchSession session, UiFonts fonts)
    {
        this.session = session;
        Text = AppIdentity.Caption("文件索引设置");
        BackColor = Color.White;
        Font = fonts.Secondary;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;
        int P(int v) => LogicalToDeviceUnits(v);
        ClientSize = new Size(P(492), P(588));
        var scroll = new Panel { AutoScroll = true, Dock = DockStyle.Fill };
        Controls.Add(scroll);
        void Place(Control c, int x, int y, int w, int h)
        {
            c.SetBounds(P(x), P(y), P(w), P(h));
            scroll.Controls.Add(c);
        }
        void Heading(string text, int top, int width = 452) => Place(new Label
        {
            Text = text,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = fonts.Body,
            ForeColor = CaptureStyle.Ink
        }, 18, top, width, 30);
        volumes = session.Available.Where(d => d.Portable).ToArray();
        Heading("本机磁盘自动收录 · 可选移动存储", 10);
        foreach (var volume in volumes) { disks.Items.Add(volume.Root + (volume.Ntfs ? "   NTFS" : ""), session.Options.Includes(volume)); }
        if (volumes.Length == 0) { disks.Items.Add("未连接移动存储"); disks.Enabled = false; }
        Place(disks, 18, 42, 448, 52);
        var caption = new Label { TextAlign = ContentAlignment.MiddleLeft, Font = fonts.Body, ForeColor = CaptureStyle.Ink };
        Place(caption, 18, 99, 170, 30);
        Place(filter, 190, 102, 276, 27);
        draftPaths = session.Options.ExclusionPaths().ToList();
        void RefreshPaths()
        {
            string term = filter.Text.Trim().Replace('/', '\\');
            excluded.BeginUpdate();
            try
            {
                excluded.Items.Clear();
                foreach (string path in draftPaths)
                {
                    if (path.Contains(term, StringComparison.OrdinalIgnoreCase)) { excluded.Items.Add(path); }
                }
                caption.Text = term.Length == 0 ? $"排除路径 · {draftPaths.Count}" :
                    $"排除路径 · {excluded.Items.Count}/{draftPaths.Count}";
            }
            finally { excluded.EndUpdate(); }
        }
        filter.TextChanged += (_, _) => RefreshPaths();
        RefreshPaths();
        Place(excluded, 18, 132, 350, 136);
        var add = SearchForm.ActionButton("添加…");
        var remove = SearchForm.ActionButton("移除");
        var restore = SearchForm.ActionButton("补回默认");
        Place(add, 374, 132, 92, 38);
        Place(remove, 374, 179, 92, 38);
        Place(restore, 374, 226, 92, 38);
        add.Click += (_, _) =>
        {
            using var picker = new FolderBrowserDialog { Description = "选择不参与搜索的本地目录", UseDescriptionForTitle = true };
            if (picker.ShowDialog(this) != DialogResult.OK) { return; }
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picker.SelectedPath));
            if (!session.Available.Any(d => SearchOptions.Under(path, d.Root))) { info.Text = "请选择本机磁盘或已连接的移动存储。"; return; }
            if (!draftPaths.Contains(path, StringComparer.OrdinalIgnoreCase)) { draftPaths.Add(path); }
            filter.Clear();
            RefreshPaths();
            excluded.SelectedIndex = draftPaths.FindIndex(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
        };
        void RemoveSelected()
        {
            foreach (string path in excluded.SelectedItems.Cast<string>()) { draftPaths.Remove(path); }
            RefreshPaths();
        }
        remove.Click += (_, _) => RemoveSelected();
        excluded.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Delete) { RemoveSelected(); e.SuppressKeyPress = true; }
        };
        restore.Click += (_, _) =>
        {
            var current = draftPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string path in SearchExclusions.Defaults())
            {
                if (current.Add(path)) { draftPaths.Add(path); }
            }
            filter.Clear();
            RefreshPaths();
        };
        Heading("索引更新", 279, 100);
        mode.Items.AddRange(["实时更新", "每隔"]);
        unit.Items.AddRange(["秒", "分钟", "小时"]);
        int seconds = session.Options.UpdateIntervalSeconds;
        unit.SelectedIndexChanged += (_, _) => interval.Maximum = SearchOptions.MaxIntervalSeconds / UnitSeconds;
        unit.SelectedIndex = seconds == 0 ? 0 : Array.FindLastIndex(Units, u => seconds % (int)u == 0);
        interval.Value = seconds == 0 ? 5 : seconds / UnitSeconds;
        mode.SelectedIndexChanged += (_, _) => interval.Visible = unit.Visible = mode.SelectedIndex == 1;
        mode.SelectedIndex = seconds == 0 ? 0 : 1;
        Place(mode, 125, 280, 120, 32);
        Place(interval, 256, 280, 105, 32);
        Place(unit, 371, 280, 95, 32);
        Place(new Label
        {
            Text = "定时合并文件变更，最长 24 小时。权限变化优先处理。",
            ForeColor = CaptureStyle.Muted, Font = fonts.Compact
        }, 18, 316, 448, 25);
        fast.Checked = session.Options.Fast;
        Place(fast, 18, 348, 315, 34);
        Place(repair, 341, 344, 125, 34);
        Place(new Label
        {
            Text = "安装或修复需要管理员许可。关闭加速后继续普通搜索，服务可在 Windows「已安装的应用」中单独卸载。",
            ForeColor = CaptureStyle.Muted,
            Font = fonts.Compact
        }, 18, 386, 448, 50);
        info.Font = fonts.Compact;
        info.Text = session.Details;
        info.AutoEllipsis = true;
        Place(info, 18, 439, 448, 86);
        var cancel = SearchForm.ActionButton("取消");
        Place(rebuild, 15, 535, 105, 35);
        Place(cancel, 264, 535, 80, 35);
        Place(save, 348, 535, 118, 35);
        CancelButton = cancel;
        cancel.DialogResult = DialogResult.Cancel;
        save.Click += async (_, _) => await Commit(false, false);
        repair.Click += async (_, _) => await Commit(false, true);
        rebuild.Click += async (_, _) => await Commit(true, false);
        FormClosing += (_, e) => { if (busy && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; } };
        Shown += (_, _) =>
        {
            var work = Screen.FromControl(this).WorkingArea;
            Size = new Size(Math.Min(Width, work.Width), Math.Min(Height, work.Height));
        };
    }

    private async Task Commit(bool reset, bool setup)
    {
        if (busy) { return; }
        var ids = session.Options.PortableIds.Where(id => !volumes.Any(v => v.Id == id))
            .Concat(disks.CheckedIndices.Cast<int>().Select(i => volumes[i].Id)).ToArray();
        // 筛选只控制可见行。保存完整草稿，防止把当前隐藏的规则误删。
        var next = session.Options.WithExclusions(draftPaths) with
        {
            PortableIds = ids, Fast = fast.Checked,
            UpdateIntervalSeconds = mode.SelectedIndex == 0 ? 0 : (int)interval.Value * UnitSeconds
        };
        busy = true;
        try
        {
            if (setup || next.Fast && !session.Options.Fast && !IndexClient.Running)
            {
                if (MessageBox.Show(this, "将安装或更新本机的墨影 NTFS 索引服务，需要管理员授权。继续吗？", Text,
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) { return; }
                Enabled = false;
                await IndexClient.Install();
                if (IsDisposed) { return; }
                if (setup) { info.Text = "服务已安装。勾选加速并保存即可使用。"; return; }
            }
            ScopeChanged = reset || !session.Options.SameScope(next);
            session.Configure(next, reset);
            busy = false;
            DialogResult = DialogResult.OK;
        }
        catch (Exception e)
        {
            info.ForeColor = CaptureStyle.Red;
            info.Text = e is Win32Exception { NativeErrorCode: 1223 } ? "已取消授权，可继续普通搜索。" : e.GetBaseException().Message;
        }
        finally { busy = false; if (!IsDisposed) { Enabled = true; } }
    }
}
