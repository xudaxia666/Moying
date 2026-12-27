using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace NTLauncher;

internal sealed class ImageShare(ShareClient client, string? executable, Font font)
{
    internal ShareClient Client => client;
    private ReadOnlyMemory<byte> png;
    private uint clipboardVersion;
    [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();

    internal void Copied(ReadOnlyMemory<byte> content)
    {
        png = content;
        clipboardVersion = GetClipboardSequenceNumber();
    }

    internal static ToolbarPopup Menu(Control owner, Action<ImageShare> share, Action<string> notify)
    {
        var menu = new ToolbarPopup(owner, 188, annotation: true);
        foreach (var client in ShareClient.All)
        {
            var path = client.FindExecutable();
            bool missing = false;
            if (path == null)
            {
                try { missing = client.FindWindow() == 0; }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { missing = true; }
            }
            menu.AddChoice("发送到" + client.Name, () =>
            {
                if (missing)
                {
                    notify($"未找到{client.Name}客户端。请先打开客户端，再重新展开分享菜单。");
                    return;
                }
                share(new ImageShare(client, path, owner.Font));
            }, icon: CaptureIcon.Share, hint: missing ? "未找到" : null);
            if (path != null) { LoadLogo(menu.Items[^1], path); }
        }
        return menu;
    }

    private static void LoadLogo(ToolStripItem item, string path)
    {
        try
        {
            using var icon = Icon.ExtractIcon(path, 0, 48);
            if (icon == null) { return; }
            var logo = icon.ToBitmap();
            item.Image = logo;
            item.Disposed += (_, _) => logo.Dispose();
        }
        catch (Exception ex) when (ex is ExternalException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            // 部分便携版不携带图标，仍可使用通用分享图标。
        }
    }

    internal void Open(Bitmap image)
    {
        string title;
        try
        {
            title = Client.Activate(executable) ? Client.Name : $"请切换到{Client.Name}";
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            title = $"未能打开{Client.Name}";
        }
        try
        {
            // 剪贴板和可选的自动保存都已完成。只保留缩略图和原编码缓冲区，不持有整张长图。
            ShareCard.Dismiss();
            var card = new ShareCard(title, font, image, png, clipboardVersion);
            try { card.Show(); }
            catch { card.Dispose(); throw; }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"{title}，图片已复制。可在会话中按 Ctrl+V 粘贴。\n" + ex.GetBaseException().Message, "分享图片");
        }
    }
}

// 不抢聊天窗口的焦点。用户选定会话后，可直接拖入图片，也可以保留剪贴板稍后粘贴。
internal sealed class ShareCard : Form
{
    private readonly System.Windows.Forms.Timer dismiss = new() { Interval = 400 };
    private long dismissAt = Environment.TickCount64 + 20000;
    private readonly Bitmap preview;
    private readonly ReadOnlyMemory<byte> png;
    private readonly CaptureIconButton close;
    private Point? pressed;
    private string instruction = "拖图到会话，或按 Ctrl+V 粘贴";
    private int P(int value) => LogicalToDeviceUnits(value);
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            // 同历史预览，在创建时指定置顶。设置 WinForms 的 TopMost 会短暂抢走会话焦点。
            parameters.ExStyle |= 0x08000000 | 0x80 | 0x08; // WS_EX_NOACTIVATE | TOOLWINDOW | TOPMOST
            return parameters;
        }
    }

    internal ShareCard(string title, Font font, Bitmap image, ReadOnlyMemory<byte> content, uint clipboardVersion)
    {
        png = content;
        Font = font;
        Text = AccessibleName = title + " · 图片已复制";
        AccessibleDescription = instruction;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None;
        SetStyle(ControlStyles.Selectable, false);
        ShowInTaskbar = false;
        BackColor = AnnotationMenuRenderer.Surface;
        ForeColor = Color.White;
        Cursor = Cursors.Hand;
        DoubleBuffered = true;
        close = new CaptureIconButton(CaptureIcon.Cancel, "关闭分享提示", P(26)) { TabStop = false };
        close.Click += (_, _) => Close();
        Controls.Add(close);
        var work = Screen.FromPoint(MousePosition).WorkingArea;
        int width = Math.Max(TextRenderer.MeasureText(instruction, font).Width, TextRenderer.MeasureText(title + " · 剪贴板已更新", font).Width);
        ClientSize = new Size(Math.Min(work.Width, P(130) + width), P(82));
        Location = new Point(Math.Max(work.Left, work.Right - Width - P(16)), work.Top + P(16));
        close.Location = new Point(Width - close.Width - P(6), P(5));
        using var shape = CaptureStyle.Rounded(ClientRectangle, P(10));
        Region = new Region(shape);
        double scale = Math.Min(P(64) / (double)image.Width, P(58) / (double)image.Height);
        preview = new Bitmap(Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale)));
        using var g = Graphics.FromImage(preview);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(image, 0, 0, preview.Width, preview.Height);
        // 等待启动或选择会话期间用户可能复制了其它内容，不再提示粘贴已经被替换的截图。
        void RefreshClipboardHint()
        {
            if (clipboardVersion == 0 || clipboardVersion == ImageShare.GetClipboardSequenceNumber()) { return; }
            clipboardVersion = 0;
            Text = AccessibleName = title + " · 剪贴板已更新";
            instruction = AccessibleDescription = "请将缩略图拖到目标会话";
            Invalidate();
        }
        RefreshClipboardHint();
        dismiss.Tick += (_, _) =>
        {
            RefreshClipboardHint();
            if (Environment.TickCount64 >= dismissAt && !ClientRectangle.Contains(PointToClient(MousePosition))) { Close(); }
        };
        dismiss.Start();
    }

    internal static void Dismiss()
    {
        foreach (var card in Application.OpenForms.OfType<ShareCard>().ToArray()) { card.Close(); }
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3;
        if (m.Msg == WM_MOUSEACTIVATE) { m.Result = MA_NOACTIVATE; return; }
        base.WndProc(ref m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.DrawImageUnscaled(preview, P(44) - preview.Width / 2, (Height - preview.Height) / 2);
        const TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        TextRenderer.DrawText(g, Text, Font, new Rectangle(P(86), P(12), close.Left - P(86), P(28)), ForeColor, flags);
        TextRenderer.DrawText(g, instruction, Font, new Rectangle(P(86), P(40), Width - P(96), P(27)), Color.Silver, flags);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) { pressed = e.Location; }
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) { pressed = null; }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (pressed is not Point start || e.Button != MouseButtons.Left) { return; }
        var size = SystemInformation.DragSize;
        if (new Rectangle(start.X - size.Width / 2, start.Y - size.Height / 2, size.Width, size.Height).Contains(e.Location)) { return; }
        pressed = null;
        dismiss.Stop();
        try
        {
            if (DragPng(png, data => DoDragDrop(data, DragDropEffects.Copy))) { Close(); }
        }
        catch (Exception)
        {
            instruction = "拖动失败，请重新拖入会话";
            Invalidate();
        }
        finally { if (!IsDisposed) { dismissAt = Environment.TickCount64 + 20000; dismiss.Start(); } }
    }

    internal static bool DragPng(ReadOnlyMemory<byte> content, Func<object, DragDropEffects> drag)
    {
        // 聊天客户端通常按文件列表接收拖放。仅在实际拖动时落盘，取消立即删除，
        // 接收后为确认框异步读取留出时间，退出墨影时提前清理。
        string path = Path.Combine(Path.GetTempPath(), $"墨影-{Guid.NewGuid():N}.png");
        bool accepted = false;
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file) { file.Write(content.Span); }
            ClipboardTransfer.CopyFile(path, data => accepted = drag(data) == DragDropEffects.Copy);
            return accepted;
        }
        finally
        {
            if (accepted) { ScheduleRemoval(path); }
            else { Remove(path); }
        }
    }

    // 延迟清理只保留文件名，避免计时器引用拖动回调而使完整 PNG 和窗口持续驻留。
    private static void ScheduleRemoval(string path)
    {
        var expiry = new System.Windows.Forms.Timer { Interval = 10 * 60 * 1000 };
        void Cleanup(object? sender, EventArgs args)
        {
            Application.ApplicationExit -= Cleanup;
            expiry.Dispose();
            Remove(path);
        }
        Application.ApplicationExit += Cleanup;
        expiry.Tick += Cleanup;
        expiry.Start();
    }

    private static void Remove(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { dismiss.Dispose(); preview?.Dispose(); }
        base.Dispose(disposing);
    }
}
