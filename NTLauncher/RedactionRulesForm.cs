namespace NTLauncher;

internal sealed class RedactionRulesForm : Form
{
    private readonly ListView list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true,
        HideSelection = false, MultiSelect = false, HeaderStyle = ColumnHeaderStyle.Nonclickable,
        BorderStyle = BorderStyle.None, ShowItemToolTips = true, ForeColor = CaptureStyle.Ink,
        AccessibleName = "一键打码规则", Margin = new Padding(0, 8, 0, 8)
    };
    private readonly Label status = new()
    {
        AutoSize = true, Dock = DockStyle.Fill, ForeColor = CaptureStyle.Muted, UseMnemonic = false,
        Text = "勾选「一键打码」使用的规则。识别和匹配均在本机完成。"
    };
    private readonly TextBox keyword = new()
    {
        PlaceholderText = "输入要完整遮盖的关键词", AccessibleName = "打码关键词", MaxLength = 64,
        Dock = DockStyle.Fill, Margin = new Padding(0, 8, 8, 0)
    };

    internal RedactionRulesForm(Font font)
    {
        SuspendLayout();
        Text = AppIdentity.Caption("打码规则");
        BackColor = CaptureStyle.Paper;
        Font = font;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = MinimizeBox = false;
        ClientSize = new Size(560, 374);
        MinimumSize = new Size(480, 330);
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(16, 14, 16, 12)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        list.Columns.Add("启用规则");
        list.Columns.Add("打码范围");
        // 原生列表按图标高度计算行高，留出复选框附近的点击空间。
        var rows = new ImageList { ImageSize = new Size(1, LogicalToDeviceUnits(27)) };
        list.SmallImageList = rows;
        list.Disposed += (_, _) => rows.Dispose();
        list.Resize += (_, _) =>
        {
            list.Columns[0].Width = Math.Max(1, list.ClientSize.Width / 3);
            list.Columns[1].Width = Math.Max(1, list.ClientSize.Width - list.Columns[0].Width - SystemInformation.VerticalScrollBarWidth);
        };
        var remove = CaptureStyle.Button("移除", RemoveSelected);
        remove.Enabled = false;
        list.SelectedIndexChanged += (_, _) => remove.Enabled = list.SelectedItems.Count == 1 &&
            list.SelectedItems[0].Tag is RedactionRule { BuiltIn: false };
        keyword.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; AddKeyword(); }
        };
        var input = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Margin = Padding.Empty };
        input.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        input.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        input.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        input.Controls.AddRange([new Label { Text = "关键词", AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = CaptureStyle.Ink },
            keyword, CaptureStyle.Row(CaptureStyle.Button("添加", AddKeyword), remove)]);
        var cancel = CaptureStyle.Button("取消", Close);
        cancel.DialogResult = DialogResult.Cancel;
        CancelButton = cancel;
        var footer = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 12, 0, 0) };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.Controls.AddRange([CaptureStyle.Row(CaptureStyle.Button("导入规则…", Import), CaptureStyle.Button("导出…", Export)),
            CaptureStyle.Row(cancel, CaptureStyle.Button("保存规则", SaveRules, primary: true))]);
        layout.Controls.AddRange([status, list, input, footer]);
        Controls.Add(layout);
        ResumeLayout(true);
        Populate(RedactionRule.Defaults);
        TryChange(() => Populate(RedactionRules.Load()));
    }

    private RedactionRule[] Draft() => list.Items.Cast<ListViewItem>()
        .Select(item => ((RedactionRule)item.Tag!) with { Enabled = item.Checked }).ToArray();

    private void Populate(RedactionRule[] rules)
    {
        list.BeginUpdate();
        try
        {
            list.Items.Clear();
            foreach (var rule in rules)
            {
                var item = new ListViewItem(rule.Name) { Checked = rule.Enabled, Tag = rule, ToolTipText = rule.Hint };
                item.SubItems.Add(rule.Hint);
                list.Items.Add(item);
            }
        }
        finally { list.EndUpdate(); }
    }

    private void Feedback(string text, bool failure = false)
    {
        status.ForeColor = failure ? CaptureStyle.Red : CaptureStyle.Teal;
        status.Text = text;
    }

    private void TryChange(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            Feedback(ex.Message, true);
        }
    }

    private void AddKeyword()
    {
        var value = keyword.Text.Trim();
        if (value.Length == 0) { Feedback("请先输入要遮盖的关键词。", true); return; }
        var current = Draft();
        if (current.Any(r => r.Name == value)) { Feedback("已有同名规则。", true); return; }
        if (current.Length >= 128) { Feedback("最多支持 128 条规则。", true); return; }
        Populate([.. current, new RedactionRule(value, Keyword: value)]);
        list.Items[^1].EnsureVisible();
        keyword.Clear();
        Feedback("已添加关键词，保存后生效。");
    }

    private void RemoveSelected()
    {
        if (list.SelectedItems.Count == 1 && list.SelectedItems[0].Tag is RedactionRule { BuiltIn: false })
        {
            list.SelectedItems[0].Remove();
            Feedback("已移除自定义规则，保存后生效。");
        }
    }

    private void Import()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "导入打码规则", Filter = "JSON 规则或 TXT 关键词（每行一个）|*.json;*.txt", RestoreDirectory = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) { return; }
        TryChange(() =>
        {
            var before = Draft();
            var merged = RedactionRules.Import(dialog.FileName, before);
            int added = merged.Length - before.Length;
            Populate(merged);
            Feedback($"新增 {added} 条，更新 {merged.Except(before).Count() - added} 条同名规则。请核对后保存。");
        });
    }

    private void Export()
    {
        using var dialog = new SaveFileDialog
        {
            Title = "导出当前列表", Filter = "JSON 规则|*.json", FileName = "墨影打码规则.json", RestoreDirectory = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) { return; }
        if (dialog.FileName.Equals(RedactionRules.LocalPath, StringComparison.OrdinalIgnoreCase))
        {
            Feedback("请另选导出位置。要更新本机配置，请点「保存规则」。", true);
            return;
        }
        TryChange(() =>
        {
            RedactionRules.Save(dialog.FileName, Draft());
            Feedback("已导出当前列表，包含未保存的调整。");
        });
    }

    private void SaveRules() => TryChange(() =>
    {
        var rules = Draft();
        if (!rules.Any(r => r.Enabled)) { Feedback("请至少启用一条打码规则。", true); return; }
        RedactionRules.Save(RedactionRules.LocalPath, rules);
        DialogResult = DialogResult.OK;
    });
}
