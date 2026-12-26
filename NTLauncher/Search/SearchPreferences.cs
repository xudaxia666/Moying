using System.ComponentModel;

namespace NTLauncher.Search;

// 范围变更只在保存时生效。移动设备记卷标识，拔出后不把偏好转给占用原盘符的另一台设备。
internal sealed partial class SearchPreferences : Form
{
    private readonly SearchSession session;
    private readonly UiFonts fonts;
    private readonly SearchVolume[] volumes;
    private readonly List<string> draftPaths;
    private readonly FolderField filterBox = new() { ShowSearchIcon = true };
    private readonly TextBox filter;
    private readonly LauncherSwitch[] disks;
    private readonly ListBox excluded = new()
    {
        IntegralHeight = false, BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawFixed,
        AccessibleName = "排除路径", SelectionMode = SelectionMode.MultiExtended, HorizontalScrollbar = true
    };
    private readonly LauncherSwitch fast = new("启用 NTFS 快速索引服务");
    internal enum UpdateMode { Realtime = 0, Periodic = 1 }
    internal enum IntervalUnit { Seconds = 1, Minutes = 60, Hours = 3600 }
    private readonly SettingsChoice<UpdateMode> mode = new("索引更新方式", Enum.GetValues<UpdateMode>(),
        value => value == UpdateMode.Realtime ? "实时更新" : "每隔");
    private readonly NumericUpDown interval = new()
    {
        Minimum = 1, AccessibleName = "索引更新周期", BorderStyle = BorderStyle.None, TextAlign = HorizontalAlignment.Center
    };
    private readonly SettingsChoice<IntervalUnit> unit = new("更新周期单位", Enum.GetValues<IntervalUnit>(), value =>
        value switch { IntervalUnit.Seconds => "秒", IntervalUnit.Minutes => "分钟", _ => "小时" });
    internal bool ScopeChanged { get; private set; }
    private readonly LauncherButton save = new("保存设置") { Primary = true }, cancel = new("取消"),
        rebuild = new("重新建库"), repair = new("安装 / 修复"), add = new("添加…");
    private readonly Button remove = SearchForm.ActionButton("移除"), restore = SearchForm.ActionButton("补回默认");
    private bool busy;

    public SearchPreferences(SearchSession session, UiFonts fonts)
    {
        this.session = session;
        this.fonts = fonts;
        Text = AccessibleName = AppIdentity.Caption("文件索引设置");
        BackColor = LauncherStyle.Paper;
        Font = fonts.Body;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        DoubleBuffered = ResizeRedraw = true;
        AutoScaleMode = AutoScaleMode.None;
        header = new LauncherHeader(Close);
        filter = filterBox.Editor;
        filter.AccessibleName = "筛选排除路径";
        filter.PlaceholderText = "筛选名称或路径";
        tips.SetToolTip(filter, "按名称或路径筛选，** 表示任意层级。");
        volumes = session.Available.Where(d => d.Portable).ToArray();
        disks = volumes.Select(v => new LauncherSwitch(v.Root + (v.Ntfs ? "   NTFS" : ""))
            { Checked = session.Options.Includes(v) }).ToArray();
        draftPaths = session.Options.ExclusionPaths().ToList();
        filter.TextChanged += (_, _) => RefreshPaths();
        excluded.SelectedIndexChanged += (_, _) => remove.Enabled = excluded.SelectedIndices.Count > 0;
        add.Click += (_, _) =>
        {
            using var picker = new FolderBrowserDialog { Description = "选择不参与搜索的本地目录", UseDescriptionForTitle = true };
            if (picker.ShowDialog(this) != DialogResult.OK) { return; }
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picker.SelectedPath));
            if (!session.Available.Any(d => SearchOptions.Under(path, d.Root)))
            {
                Feedback("请选择本机磁盘或已连接的移动存储。", true);
                return;
            }
            if (!draftPaths.Contains(path, StringComparer.OrdinalIgnoreCase)) { draftPaths.Add(path); }
            filter.Clear();
            RefreshPaths();
            excluded.SelectedIndex = draftPaths.FindIndex(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
        };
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

        int seconds = session.Options.UpdateIntervalSeconds;
        unit.Value = seconds == 0 ? IntervalUnit.Seconds : Enum.GetValues<IntervalUnit>().Last(u => seconds % (int)u == 0);
        interval.Maximum = SearchOptions.MaxIntervalSeconds / (int)unit.Value;
        interval.Value = seconds == 0 ? 5 : seconds / (int)unit.Value;
        mode.Value = seconds == 0 ? UpdateMode.Realtime : UpdateMode.Periodic;
        unit.TextChanged += (_, _) => interval.Maximum = SearchOptions.MaxIntervalSeconds / (int)unit.Value;
        mode.TextChanged += (_, _) => ArrangeUpdate();
        fast.Checked = session.Options.Fast;
        CancelButton = cancel;
        cancel.DialogResult = DialogResult.Cancel;
        save.Click += async (_, _) => await Commit(false, false);
        repair.Click += async (_, _) => await Commit(false, true);
        rebuild.Click += async (_, _) => await Commit(true, false);
        FormClosing += (_, e) => { if (busy && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; } };
        BuildView();
        RefreshPaths();
    }

    private void RefreshPaths()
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
            remove.Enabled = false;
            empty.Text = term.Length == 0 ? "还没有排除路径" : "没有匹配的路径";
            empty.Visible = excluded.Items.Count == 0;
            MeasurePaths();
        }
        finally { excluded.EndUpdate(); }
    }

    private void RemoveSelected()
    {
        foreach (string path in excluded.SelectedItems.Cast<string>()) { draftPaths.Remove(path); }
        RefreshPaths();
    }

    private async Task Commit(bool reset, bool setup)
    {
        if (busy) { return; }
        var ids = session.Options.PortableIds.Where(id => !volumes.Any(v => v.Id == id))
            .Concat(volumes.Where((_, i) => disks[i].Checked).Select(v => v.Id)).ToArray();
        // 筛选只控制可见行。保存完整草稿，防止把当前隐藏的规则误删。
        var next = session.Options.WithExclusions(draftPaths) with
        {
            PortableIds = ids, Fast = fast.Checked,
            UpdateIntervalSeconds = mode.Value == UpdateMode.Realtime ? 0 : (int)interval.Value * (int)unit.Value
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
                if (setup) { Feedback("服务已安装。勾选加速并保存即可使用。"); return; }
            }
            ScopeChanged = reset || !session.Options.SameScope(next);
            session.Configure(next, reset);
            busy = false;
            DialogResult = DialogResult.OK;
        }
        catch (Exception e)
        {
            Feedback(e is Win32Exception { NativeErrorCode: 1223 } ? "已取消授权，可继续普通搜索。" : e.GetBaseException().Message, true);
        }
        finally { busy = false; if (!IsDisposed) { Enabled = true; } }
    }
}
