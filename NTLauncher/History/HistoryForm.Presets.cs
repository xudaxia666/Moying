using static NTLauncher.LauncherStyle;

namespace NTLauncher.History;

internal sealed partial class HistoryForm
{
    private PresetButton? presetButton;
    private ToolbarPopup? presetMenu;

    // 首页和历史窗共用同一份菜单；重名时补上序号，选择始终绑定预设本身。
    internal static ToolbarPopup CreatePresetMenu(Control anchor, ArchivePreset[] presets, Action<ArchivePreset> select,
        ArchivePreset? current = null)
    {
        var menu = new ToolbarPopup(anchor, 164) { ShowItemToolTips = true, Font = anchor.Parent?.Font ?? anchor.Font };
        var names = presets.Select(p => p.DisplayName).ToArray();
        var duplicates = names.GroupBy(n => n).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        for (int i = 0; i < presets.Length; i++)
        {
            var preset = presets[i];
            string title = names[i];
            if (duplicates.Contains(title)) { title += $"  ·  预设 {i + 1}"; }
            if (preset.HistoryKey.Length > 0) { title += "  ·  " + preset.HistoryKey; }
            menu.AddChoice(title.Replace("&", "&&"), () => select(preset), current == preset);
            menu.Items[^1].ToolTipText = preset.Folder;
        }
        return menu;
    }

    private void InitializePresetButton()
    {
        if (presets.Length < 2) { return; }
        presetButton = new PresetButton { Font = fonts.Heading, UseMnemonic = false, AccessibleRole = AccessibleRole.ButtonDropDown };
        presetButton.Click += (_, _) =>
        {
            if (busy || presetMenu != null) { return; }
            CancelPreview();
            presetMenu = CreatePresetMenu(presetButton, presets, SelectPreset, Preset);
            presetMenu.Closed += (_, _) => presetMenu = null;
            presetMenu.Open(preferBelow: true);
        };
        Controls.Add(presetButton);
    }

    private void ArrangePresetButton()
    {
        if (presetButton == null) { return; }
        string title = Preset.DisplayName;
        presetButton.Text = title;
        presetButton.AccessibleName = "切换图片组预设，当前为" + title;
        tips.SetToolTip(presetButton, $"{title}  ·  {Folder}\n点击选择预设，Ctrl+Tab 切换下一组");
        int width = TextRenderer.MeasureText(title, fonts.Heading, Size.Empty, Line).Width + P(35);
        presetButton.SetBounds(P(6), P(3), Math.Clamp(width, P(66), Math.Max(P(66), Width - P(185))), P(28));
    }

    internal void SelectPreset(ArchivePreset next)
    {
        if (busy || IsDisposed || Disposing || next == Preset || !presets.Contains(next)) { return; }
        presetMenu?.Close();
        // 先结束旧组的预览、滚动与点击，再换目录。保留窗口位置、方向和显示偏好。
        ReleasePictures();
        lifetime = new();
        Preset = next;
        offset = destination = extent = 0;
        timeline = dateDestination = 0;
        dateOffset = null;
        notice = "正在读取截图目录…";
        ArrangePresetButton();
        Invalidate();
        _ = DiscoverAsync();
    }

    private sealed class PresetButton() : LauncherButton("切换图片组预设")
    {
        protected override void PaintButton(Graphics g, float d)
        {
            g.Clear(Color.White);
            if (Hot) { Box(g, ClientRectangle, Px(6), Hover, Color.Empty, 0); }
            var label = new Rectangle(Px(7), 0, Width - Px(30), Height);
            TextRenderer.DrawText(g, Text, Font, label, Hot ? Red : Ink, Line | TextFormatFlags.EndEllipsis);
            LauncherStyle.Icon(g, Glyph.Down, Width - Px(13), Height / 2f, Px(12), Red);
        }
    }
}
