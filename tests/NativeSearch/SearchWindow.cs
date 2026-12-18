using NTLauncher.Search;

namespace NativeSearch;

// 与 Everything 采用相同的跨进程 Edit / SysListView32 检查点。
// 此窗口仅供基准；同步提交，首屏读取 64 行，没有注册托盘、热键或启动全盘监听器。
internal static class SearchWindow
{
    public static void Run(string work, IEngine engine)
    {
        using var owner = engine;
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();
        using var form = new Form { ShowInTaskbar = false, Opacity = 0, Width = 700, Height = 420, Text = "Moying benchmark" };
        var input = new TextBox { Dock = DockStyle.Top };
        var list = new ListView { VirtualMode = true, Dock = DockStyle.Fill, View = View.Details };
        list.Columns.Add("名称", 280);
        list.Columns.Add("目录", 350);
        form.Controls.Add(list); form.Controls.Add(input);
        var page = new FileHit[64];
        int first = -1, read = 0;
        void Fill(int start)
        {
            first = start;
            read = engine.Read(first, page);
        }
        list.RetrieveVirtualItem += (_, e) =>
        {
            if (e.ItemIndex < first || e.ItemIndex >= first + read) { Fill(e.ItemIndex); }
            var hit = page[e.ItemIndex - first];
            e.Item = new ListViewItem(new[] { hit.Entry.Name, hit.Folder });
        };
        Program.Load(work, engine);
        Fill(0);
        list.VirtualListSize = engine.Count;
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        input.TextChanged += (_, _) =>
        {
            var text = input.Text;
            bool namesOnly = text.StartsWith("name|", StringComparison.Ordinal);
            if (engine is Native native) { native.NamesOnly = namesOnly; }
            engine.Search(text[(text.IndexOf('|') + 1)..], SearchKind.All);
            Fill(0);
            list.VirtualListSize = engine.Count;
            list.Invalidate();
        };
        // DPI 初始化时 WinForms 可能重建子控件，等消息队列就绪后才允许外部计时。
        form.Shown += (_, _) => form.BeginInvoke(() => form.Text = "Moying search ready");
        Application.Run(form);
    }
}
