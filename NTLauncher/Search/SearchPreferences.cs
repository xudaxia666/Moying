using System.ComponentModel;

namespace NTLauncher.Search;

// 范围变更只在保存时生效。移动设备记卷标识，拔出后不把偏好转给占用原盘符的另一台设备。
internal sealed class SearchPreferences : Form
{
    private readonly SearchSession session;
    private readonly SearchVolume[] volumes;
    private readonly CheckedListBox disks = new() { CheckOnClick = true, IntegralHeight = false, AccessibleName = "可选移动存储" };
    private readonly ListBox excluded = new() { IntegralHeight = false, HorizontalScrollbar = true, AccessibleName = "排除目录" };
    private readonly CheckBox fast = new() { Text = "启用 NTFS 快速索引服务", AutoSize = true };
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
        ClientSize = new Size(P(492), P(500));
        var scroll = new Panel { AutoScroll = true, Dock = DockStyle.Fill };
        Controls.Add(scroll);
        void Place(Control c, int x, int y, int w, int h)
        {
            c.SetBounds(P(x), P(y), P(w), P(h));
            scroll.Controls.Add(c);
        }
        void Heading(string text, int top) => Place(new Label
        {
            Text = text,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = fonts.Body,
            ForeColor = CaptureStyle.Ink
        }, 18, top, 452, 30);
        volumes = session.Available.Where(d => d.Portable).ToArray();
        Heading("本机磁盘自动收录 · 可选移动存储", 10);
        foreach (var volume in volumes) { disks.Items.Add(volume.Root + (volume.Ntfs ? "   NTFS" : ""), session.Options.Includes(volume)); }
        if (volumes.Length == 0) { disks.Items.Add("未连接移动存储"); disks.Enabled = false; }
        Place(disks, 18, 45, 448, 65);
        Heading("排除目录", 119);
        foreach (var path in session.Options.Excluded) { excluded.Items.Add(path); }
        Place(excluded, 18, 152, 350, 96);
        var add = SearchForm.ActionButton("添加…");
        var remove = SearchForm.ActionButton("移除");
        Place(add, 374, 152, 92, 38);
        Place(remove, 374, 195, 92, 38);
        add.Click += (_, _) =>
        {
            using var picker = new FolderBrowserDialog { Description = "选择不参与搜索的本地目录", UseDescriptionForTitle = true };
            if (picker.ShowDialog(this) != DialogResult.OK) { return; }
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picker.SelectedPath));
            if (!session.Available.Any(d => SearchOptions.Under(path, d.Root))) { info.Text = "请选择本机磁盘或已连接的移动存储。"; return; }
            if (!excluded.Items.Cast<string>().Contains(path, StringComparer.OrdinalIgnoreCase)) { excluded.Items.Add(path); }
        };
        remove.Click += (_, _) => { if (excluded.SelectedIndex >= 0) { excluded.Items.RemoveAt(excluded.SelectedIndex); } };
        fast.Checked = session.Options.Fast;
        Place(fast, 18, 267, 315, 34);
        Place(repair, 341, 260, 125, 34);
        Place(new Label
        {
            Text = "安装或修复需要管理员许可。关闭加速后继续普通搜索，服务可在 Windows「已安装的应用」中单独卸载。",
            ForeColor = CaptureStyle.Muted,
            Font = fonts.Compact
        }, 18, 300, 448, 50);
        info.Font = fonts.Compact;
        info.Text = session.Details;
        info.AutoEllipsis = true;
        Place(info, 18, 351, 448, 76);
        var cancel = SearchForm.ActionButton("取消");
        Place(rebuild, 15, 447, 105, 35);
        Place(cancel, 264, 447, 80, 35);
        Place(save, 348, 447, 118, 35);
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
        var next = new SearchOptions { PortableIds = ids, Excluded = excluded.Items.Cast<string>().ToArray(), Fast = fast.Checked };
        busy = true;
        try
        {
            if (setup || next.Fast && !IndexClient.Running)
            {
                if (MessageBox.Show(this, "将安装或更新本机的墨影 NTFS 索引服务，需要管理员授权。继续吗？", Text,
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) { return; }
                Enabled = false;
                await IndexClient.Install();
                if (IsDisposed) { return; }
                if (setup) { info.Text = "服务已安装。勾选加速并保存即可使用。"; return; }
            }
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
