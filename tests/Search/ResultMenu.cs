using System.Diagnostics;
using System.Runtime.InteropServices;
using NTLauncher;
using NTLauncher.Search;

internal static partial class Program
{
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMouse(nint window, int message, nint buttons, nint position);

    private static void ResultMenu(string work, string? imageDir = null)
    {
        string root = Directory.CreateDirectory(Path.Combine(work, "菜单测试")).FullName;
        string first = Path.Combine(root, "甲 合同.pdf"), second = Path.Combine(root, "乙 合同.pdf");
        File.WriteAllText(first, "1");
        File.WriteAllText(second, "2");
        using var session = new SearchSession(new SearchStorage(Path.Combine(work, "menu-cache")),
            () => [new SearchVolume(root, "test-menu", false, false)]);
        session.Start();
        ProcessStartInfo? launched = null;
        string? address = null, copied = null;
        int effect = 0, writes = 0;
        bool busy = false;
        using var window = new SearchForm(session, UiFontSize.Standard)
        {
            // 在系统交接点检查真实文件列表和复制效果，测试不覆盖用户的剪贴板或打开资源管理器。
            Launch = info => launched = info,
            WriteClipboard = data =>
            {
                if (busy) { throw new ExternalException("剪贴板被占用"); }
                writes++;
                if (data is string path) { address = path; return; }
                var files = (DataObject)data;
                copied = files.GetFileDropList().Cast<string>().Single();
                if (!files.TryGetData<MemoryStream>("Preferred DropEffect", false, out var stream))
                {
                    throw new InvalidDataException("缺少文件复制标记");
                }
                effect = BitConverter.ToInt32(stream.ToArray());
            }
        };
        window.Reveal();
        var list = Field<SearchList>(window, "list");
        Until(() => list.ResultCount == 2 && !Field<bool>(window, "waiting"), "等待测试目录索引");
        var initial = list.Selected!.Value.FullPath;
        var target = initial == first ? second : first;
        int header = (int)typeof(SearchList).GetProperty("Heading", Hidden)!.GetValue(list)!;
        int height = (int)typeof(SearchList).GetProperty("LineHeight", Hidden)!.GetValue(list)!;
        void ClickAt(int y)
        {
            int point = (y << 16) | 40;
            SendMouse(list.Handle, 0x204, 2, point);
            SendMouse(list.Handle, 0x205, 0, point);
            Application.DoEvents();
        }
        void RightClick(int row) => ClickAt(header + row * height + height / 2);
        var menu = Field<ContextMenuStrip>(window, "resultMenu");
        void Choose(string caption)
        {
            Check(menu.Visible && IsWindowVisible(menu.Handle), "右键显示菜单 " + caption);
            menu.Items.Cast<ToolStripItem>().Single(item => item.Text == caption).PerformClick();
            menu.Close();
            Application.DoEvents();
        }

        ClickAt(header / 2);
        Check(!menu.Visible, "表头不弹出菜单");
        RightClick(2);
        Check(!menu.Visible, "空白处不操作此前选中行");
        RightClick(1);
        Check(list.Selected?.FullPath == target, "右键选中鼠标所在行");
        if (imageDir != null)
        {
            using var preview = new Bitmap(menu.Width, menu.Height);
            menu.DrawToBitmap(preview, menu.ClientRectangle);
            preview.Save(Path.Combine(imageDir, "menu.png"));
        }
        Choose("复制文件地址");
        Check(writes == 1 && address == target && copied == null, "完整地址含中文和空格，无额外引号");
        RightClick(1);
        Choose("复制文件");
        Check(writes == 2 && copied == target && effect == (int)DragDropEffects.Copy && File.Exists(target), "复制文件列表，保留原件");
        busy = true;
        RightClick(1);
        Choose("复制文件");
        busy = false;
        Check(writes == 2 && Field<Label>(window, "status").Text.Contains("复制失败"), "剪贴板占用时报告失败");
        RightClick(1);
        list.MoveBy(-1);
        Choose("复制文件地址");
        Check(writes == 2, "菜单打开后切换选中行不误复制");
        RightClick(1);
        Choose("打开所在位置");
        Check(launched != null && Path.GetFileName(launched.FileName) == "explorer.exe" &&
            launched.Arguments == "/select,\"" + target + "\"" && !window.Visible, "定位原行并选中文件");
        window.Reveal();
        Until(() => list.ResultCount == 2 && !Field<bool>(window, "waiting"), "重开搜索");
        RightClick(1);
        File.Delete(target);
        Choose("复制文件");
        Check(writes == 2, "文件删除后不复制其他行");
        string folder = Directory.CreateDirectory(Path.Combine(root, "测试子目录")).FullName;
        var input = Field<TextBox>(window, "input");
        input.Text = "测试子目录";
        Until(() => list.ResultCount == 1 && list.Selected?.FullPath == folder, "等待目录收录");
        RightClick(0);
        Choose("复制文件夹地址");
        Check(writes == 3 && address == folder, "复制文件夹完整路径");
        RightClick(0);
        Choose("复制文件夹");
        Check(writes == 4 && copied == folder && effect == (int)DragDropEffects.Copy, "复制文件夹对象");

        window.Width = window.MinimumSize.Width;
        for (int i = 0; i < 30; i++)
        {
            File.WriteAllText(Path.Combine(root, $"行测试{i:D2}.txt"), "sample");
        }
        input.Text = "行测试";
        Until(() => list.ResultCount == 30 && !Field<bool>(window, "waiting"), "等待滚动样本");
        var scroll = Field<VScrollBar>(list, "scroll");
        scroll.Value = 10;
        height = (int)typeof(SearchList).GetProperty("LineHeight", Hidden)!.GetValue(list)!;
        string expected = Field<ISearchRows>(list, "rows")[11].FullPath;
        RightClick(1);
        Choose("复制文件地址");
        Check(writes == 5 && address == expected, "窄窗口滚动后右键命中正确行");
    }
}
