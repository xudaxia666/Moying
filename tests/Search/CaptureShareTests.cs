using NTLauncher;

internal static partial class Program
{
    private static void CaptureShareTests(string work, string? images)
    {
        int Pack(Point p) => p.Y << 16 | (p.X & 0xffff);
        var folder = Directory.CreateDirectory(Path.Combine(work, "截图")).FullName;
        var outputs = new List<byte[]>();
        void Copy(DataObject data)
        {
            if (data.TryGetData("PNG", false, out MemoryStream? png)) { outputs.Add(png.ToArray()); }
        }
        var settings = new ScreenshotSettings { Shadow = true, CornerRadius = 9 };
        RecordingAreaForm Select(bool enabled, bool save)
        {
            var form = new RecordingAreaForm(CaptureMode.Screenshot, settings: settings with { DoubleClickToFinish = enabled })
            {
                Opacity = 0, WriteClipboard = Copy, Archive = save ? new ScreenshotArchive(folder, ArchiveGrouping.Direct) : null
            };
            // 只输出合成像素，真实桌面不进入剪贴板、归档文件和测试预览。
            using (var g = Graphics.FromImage(Field<Bitmap>(form, "backdrop"))) { g.Clear(Color.CornflowerBlue); }
            form.Show();
            var origin = form.PointToClient(Screen.FromControl(form).WorkingArea.Location);
            SendMouse(form.Handle, 0x201, 1, Pack(origin + new Size(140, 160)));
            SendMouse(form.Handle, 0x202, 0, Pack(origin + new Size(500, 350)));
            var canvas = Field<ScreenshotCanvas>(form, "editing");
            canvas.Redact([new Rectangle(30, 30, 65, 40)], canvas.ContentVersion);
            return form;
        }
        void Click(Control canvas, bool second = false)
        {
            int pos = Pack(new Point(100, 90));
            SendMouse(canvas.Handle, second ? 0x203 : 0x201, 1, pos);
            SendMouse(canvas.Handle, 0x202, 0, pos);
        }
        void DoubleClick(Control canvas) { Click(canvas); Click(canvas, true); }
        void Done(RecordingAreaForm editor) =>
            Field<Dictionary<CaptureIcon, CaptureIconButton>>(editor, "iconButtons")[CaptureIcon.Done].PerformClick();

        using (var editor = Select(false, false))
        {
            var canvas = Field<ScreenshotCanvas>(editor, "editing");
            DoubleClick(canvas);
            Check(editor.Enabled && !editor.IsDisposed && outputs.Count == 0, "关闭双击完成时留在编辑状态");
            Done(editor);
            Until(() => editor.IsDisposed, "绿勾未完成");
            Check(outputs.Count == 1 && editor.ActionTaken == ImageAction.Copy && !Directory.EnumerateFiles(folder).Any(),
                "关闭开关后绿勾仍然只复制普通截图");
        }
        using (var editor = Select(true, true))
        {
            var canvas = Field<ScreenshotCanvas>(editor, "editing");
            Click(canvas, true);
            Check(editor.Enabled && canvas.Visible, "没有完整第一击时不穿透菜单完成截图");
            Click(canvas);
            Check(editor.Enabled && canvas.Visible && !Field<bool>(editor, "adjusting"), "选区单击不隐藏画布或开始移动");
            Click(canvas, true);
            Until(() => editor.IsDisposed, "双击未完成");
            var saved = File.ReadAllBytes(Directory.EnumerateFiles(folder, "*.png").Single());
            Check(editor.ActionTaken == ImageAction.Copy && editor.FinishedSettings == settings && outputs.Count == 2 &&
                outputs[0].SequenceEqual(outputs[1]) && saved.SequenceEqual(outputs[1]),
                "双击与绿勾输出完全一致，专用入口同时复制并且只保存一份");
            using var decoded = new Bitmap(new MemoryStream(saved));
            Check(decoded.Size == new Size(392, 222) && decoded.GetPixel(60, 60).ToArgb() == Color.Black.ToArgb(),
                "保留圆角、阴影和合成后的隐私遮盖");
        }
        using (var editor = Select(true, false))
        {
            var canvas = Field<ScreenshotCanvas>(editor, "editing");
            var original = canvas.Location;
            Click(canvas);
            SendMouse(canvas.Handle, 0x203, 1, Pack(new Point(100, 90)));
            SendMouse(canvas.Handle, 0x200, 1, Pack(new Point(115, 100)));
            Check(editor.Capture && !canvas.Visible && Field<bool>(editor, "adjusting"), "第二击拖动时转交工作区移动");
            SendMouse(editor.Handle, 0x202, 0, Pack(original + new Size(115, 100)));
            Check(canvas.Visible && canvas.Location == original + new Size(15, 10), "松手后精确移动选区");
            canvas.Tool = ScreenshotTool.Pen;
            DoubleClick(canvas);
            canvas.Tool = ScreenshotTool.Select;
            SendMouse(canvas.Handle, 0x206, 2, Pack(new Point(60, 75)));
            SendMouse(canvas.Handle, 0x205, 0, Pack(new Point(60, 75)));
            Check(outputs.Count == 2 && editor.Enabled && !editor.IsDisposed, "画笔操作和右键双击不完成");
            DoubleClick(canvas);
            Until(() => editor.IsDisposed, "移动后的双击未完成");
            Check(outputs.Count == 3 && Directory.GetFiles(folder).Length == 1, "移动后可双击完成，普通入口无额外保存");
        }
        using var sample = new Bitmap(new MemoryStream(outputs[0]));
        using (var document = new RecordingAreaForm(sample) { Opacity = 0, WriteClipboard = Copy })
        {
            document.Show();
            var canvas = Field<ScreenshotCanvas>(document, "editing");
            DoubleClick(canvas);
            Until(() => document.IsDisposed, "长图双击未完成");
            Check(outputs.Count == 4, "长图编辑器共用开关及完成逻辑");
        }
        VerifyShareHandoff(work, images, sample);
    }

    private static void VerifyShareHandoff(string work, string? images, Bitmap sample)
    {
        using var receiver = new Form { Text = "墨影模拟会话", Opacity = 0 };
        using var button = new Button { Font = UiFonts.For(UiFontSize.Standard).Compact };
        receiver.Controls.Add(button);
        receiver.Show();
        foreach (var client in ShareClient.All)
        {
            string path = Path.Combine(work, client.Programs[0] + ".exe");
            File.WriteAllBytes(path, []);
            Check(client.FromIcon($"\"{path}\",0") == path && client.FromIcon(path + " /open") == null &&
                client.FromIcon(Path.Combine(work, "Uninstall.exe")) == null, client.Name + " 只接受目标程序路径");
            string? notice = null;
            ImageShare? picked = null;
            using var menu = ImageShare.Menu(button, target => picked = target, s => notice = s);
            var row = menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "发送到" + client.Name);
            row.PerformClick();
            Check(picked?.Client == client && notice == null || picked == null && notice?.Contains("未找到" + client.Name) == true,
                client.Name + (picked != null ? " 交给选定的客户端" : " 不可用时保留选区并提示"));
        }
        var target = new ShareClient(receiver.Text, [Path.GetFileNameWithoutExtension(Environment.ProcessPath!)], [], []);
        Check(target.FindWindow() == receiver.Handle, "准确定位隔离会话主窗口");
        var archive = Directory.CreateDirectory(Path.Combine(work, "分享")).FullName;
        byte[]? clipboard = null;
        using var document = new RecordingAreaForm(sample)
        {
            Opacity = 0, Archive = new ScreenshotArchive(archive, ArchiveGrouping.Direct),
            WriteClipboard = data =>
            {
                if (data.TryGetData("PNG", false, out MemoryStream? png)) { clipboard = png.ToArray(); }
            }
        };
        document.Show();
        // 交接到本进程的测试窗口，不操作真实聊天或剪贴板。
        typeof(RecordingAreaForm).GetMethod("RunImageAction", Hidden)!.Invoke(document,
            [ImageAction.Copy, new ImageShare(target, null, button.Font)]);
        Until(() => Application.OpenForms.OfType<ShareCard>().Any(), "分享浮窗没有显示");
        using var card = Application.OpenForms.OfType<ShareCard>().Single();
        var bytes = Field<ReadOnlyMemory<byte>>(card, "png");
        SaveImage(card, images, "share-card");
        Check(document.IsDisposed && card.Visible && !card.ContainsFocus && SendMouse(card.Handle, 0x21, receiver.Handle, 0x02010001) == 3 &&
            Screen.FromControl(card).WorkingArea.Contains(card.Bounds) && !card.Text.Contains("未能打开"),
            "关闭编辑器后唤起测试会话，分享浮窗不抢焦点");
        Check(clipboard != null && bytes.Span.SequenceEqual(clipboard) &&
            File.ReadAllBytes(Directory.GetFiles(archive, "*.png").Single()).SequenceEqual(clipboard),
            "分享、剪贴板与自动保存复用同一份成图");
        using var decoded = new Bitmap(new MemoryStream(clipboard!));
        Check(decoded.Size == sample.Size && decoded.GetPixel(60, 60).ToArgb() == Color.Black.ToArgb(), "编辑长图后分享保留遮盖和原始尺寸");
        string? attachment = null;
        bool copied = ShareCard.DragPng(bytes, data =>
        {
            attachment = ((DataObject)data).GetFileDropList()[0];
            Check(attachment != null && File.ReadAllBytes(attachment).SequenceEqual(clipboard!), "会话拖放按文件列表交接同一份 PNG");
            return DragDropEffects.None;
        });
        Check(!copied && attachment != null && !File.Exists(attachment), "取消拖放立即移除临时附件");
        ShareCard.Dismiss();
        Check(card.IsDisposed, "下次截图前关闭分享浮窗");
        using (var changed = new ShareCard("会话", button.Font, sample, bytes, ImageShare.GetClipboardSequenceNumber() ^ 0x80000000))
        {
            Check(changed.Text.Contains("剪贴板已更新") && !changed.AccessibleDescription!.Contains("Ctrl+V"),
                "剪贴板变化后只提示拖放原图");
        }
        receiver.Close();
        using var lifetime = new Form { Opacity = 0, ShowInTaskbar = false };
        try
        {
            copied = ShareCard.DragPng(bytes, data =>
            {
                attachment = ((DataObject)data).GetFileDropList()[0];
                return DragDropEffects.Copy;
            });
            Check(copied && File.Exists(attachment), "接收拖放后保留附件供客户端异步读取");
            lifetime.Shown += (_, _) => lifetime.Close();
            Application.Run(lifetime);
            Check(!File.Exists(attachment), "程序正常退出时清理本次拖放附件");
        }
        finally { if (attachment != null && File.Exists(attachment)) { File.Delete(attachment); } }
    }
}
