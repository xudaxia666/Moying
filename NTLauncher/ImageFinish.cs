using System.Collections.Specialized;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace NTLauncher;

internal static class ImageFinish
{
    public const int ShadowPadding = 16;

    public static GraphicsPath Outline(Size size, int radius)
    {
        var path = new GraphicsPath();
        if (size.Width <= 0 || size.Height <= 0)
        {
            return path;
        }
        int r = Math.Clamp(radius, 0, Math.Min(size.Width, size.Height) / 2);
        if (r == 0)
        {
            path.AddRectangle(new Rectangle(Point.Empty, size));
            return path;
        }
        int diameter = r * 2;
        path.AddArc(0, 0, diameter, diameter, 180, 90);
        path.AddArc(size.Width - diameter, 0, diameter, diameter, 270, 90);
        path.AddArc(size.Width - diameter, size.Height - diameter, diameter, diameter, 0, 90);
        path.AddArc(0, size.Height - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void Shadow(Graphics graphics, Rectangle bounds, int radius)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }
        int r = Math.Clamp(radius, 0, Math.Min(bounds.Width, bounds.Height) / 2);
        var state = graphics.Save();
        try
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.CompositingMode = CompositingMode.SourceOver;
            // 阴影只需绘制边缘。跳过大截图实心区域，避免逐层覆盖数百万个不变像素。
            var inner = Rectangle.Inflate(bounds, -r - 1, -r - 1);
            if (inner.Width > 0 && inner.Height > 0)
            {
                graphics.ExcludeClip(inner);
            }
            bounds.Offset(0, 3);
            int previous = 0;
            for (int spread = 11; spread >= 0; spread--)
            {
                int target = (int)Math.Round(66 * Math.Exp(-(spread * spread) / 40.5));
                int alpha = (int)Math.Round((target - previous) * 255f / (255 - previous));
                previous = target;
                if (alpha <= 0)
                {
                    continue;
                }
                var layer = Rectangle.Inflate(bounds, spread, spread);
                using var path = Outline(layer.Size, r + spread);
                using var offset = new Matrix();
                offset.Translate(layer.X, layer.Y);
                path.Transform(offset);
                using var fill = new SolidBrush(Color.FromArgb(alpha, Color.Black));
                graphics.FillPath(fill, path);
            }
        }
        finally { graphics.Restore(state); }
    }

    public static Bitmap Render(Bitmap source, int radius, bool shadow)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (radius <= 0 && !shadow)
        {
            return (Bitmap)source.Clone();
        }
        int pad = shadow ? ShadowPadding : 0;
        var result = new Bitmap(checked(source.Width + 2 * pad), checked(source.Height + 2 * pad), PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(result);
            g.Clear(Color.Transparent);
            var image = new Rectangle(pad, pad, source.Width, source.Height);
            if (shadow)
            {
                Shadow(g, image, radius);
            }
            if (radius <= 0)
            {
                g.DrawImage(source, image, new Rectangle(Point.Empty, source.Size), GraphicsUnit.Pixel);
            }
            else
            {
                g.TranslateTransform(pad, pad);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                using var outline = Outline(source.Size, radius);
                using var pixels = new TextureBrush(source, WrapMode.Clamp);
                g.FillPath(pixels, outline);
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private static readonly SemaphoreSlim ClipboardQueue = new(1, 1);
    private static int pending;
    internal static bool HasPendingOutput => pending != 0;

    // 调用方持有独立快照直至完成。编码在后台执行，剪贴板操作按请求顺序回到原 STA 线程。
    private static async Task<bool> ExportAsync(Form owner, Func<Task> encode, Action? publish)
    {
        if (owner.IsDisposed || owner.Disposing || !owner.Enabled) { return false; }
        pending++;
        var turn = publish == null ? null : ClipboardQueue.WaitAsync();
        try
        {
            owner.Enabled = false;
            await encode();
            if (turn != null) { await turn; }
            if (owner.IsDisposed || owner.Disposing) { return false; }
            publish?.Invoke();
            return true;
        }
        finally
        {
            if (turn != null)
            {
                // 编码失败也须交还自己的顺序，不能提前释放其他窗口正在使用的剪贴板。
                await turn;
                ClipboardQueue.Release();
            }
            pending--;
            if (!owner.IsDisposed && !owner.Disposing) { owner.Enabled = true; }
        }
    }

    public static async Task<bool> CopyAsync(Form owner, Bitmap image)
    {
        ArgumentNullException.ThrowIfNull(image);
        using var png = new MemoryStream();
        return await ExportAsync(owner, () => EncodePngAsync(image, png),
            () => Clipboard.SetDataObject(ImageData(image, png), true, 6, 80));
    }

    private static Task EncodePngAsync(Bitmap image, Stream stream) =>
        Task.Run(() => image.Save(stream, ImageFormat.Png));

    private static DataObject ImageData(Bitmap image, MemoryStream png)
    {
        png.Position = 0;
        var content = new DataObject();
        // 同时提供传统位图和保留 alpha 的 PNG；图像由系统持有，关闭截图或贴图窗口后仍可粘贴。
        content.SetImage(image);
        content.SetData("PNG", false, png);
        return content;
    }

    public static async Task<bool> SaveAsync(Form owner, Bitmap image, bool copyAttachment)
    {
        using var dialog = new SaveFileDialog
        {
            Title = copyAttachment ? "保存并复制图片文件" : "保存截图",
            Filter = "PNG 图片 (*.png)|*.png",
            DefaultExt = "png",
            AddExtension = true,
            FileName = $"截图_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png",
            OverwritePrompt = true,
            RestoreDirectory = true
        };
        if (dialog.ShowDialog(owner) != DialogResult.OK)
        {
            return false;
        }
        string destination = Path.GetFullPath(dialog.FileName);
        return await ExportAsync(owner, () => SavePngAsync(image, destination), copyAttachment ? CopyAttachment : null);

        void CopyAttachment()
        {
            try
            {
                var files = new DataObject();
                files.SetFileDropList(new StringCollection { destination });
                using var effect = new MemoryStream(BitConverter.GetBytes((int)DragDropEffects.Copy));
                files.SetData("Preferred DropEffect", false, effect);
                Clipboard.SetDataObject(files, true, 6, 80);
            }
            catch (Exception ex)
            {
                throw new IOException($"图片已保存到 {destination}，复制文件附件失败：{ex.GetBaseException().Message}");
            }
        }
    }

    internal static Task SavePngAsync(Bitmap image, string destination)
    {
        // 在对话框确认后立即记录文件版本，避免线程池排队期间的外部更改被覆盖。
        var existing = new FileInfo(destination);
        var previousTime = existing.Exists ? existing.LastWriteTimeUtc : (DateTime?)null;
        long previousSize = existing.Exists ? existing.Length : 0;
        return Task.Run(() => SavePng(image, existing, previousTime, previousSize));
    }

    private static void SavePng(Bitmap image, FileInfo existing, DateTime? previousTime, long previousSize)
    {
        string temporary = Path.Combine(existing.DirectoryName!, ".screenshot-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            // 先在同一目录完成 PNG 编码，再替换用户确认的文件。编码或写盘失败时保留原件。
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                image.Save(file, ImageFormat.Png);
                file.Flush(true);
            }
            existing.Refresh();
            if (previousTime.HasValue && (!existing.Exists || existing.LastWriteTimeUtc != previousTime || existing.Length != previousSize))
            {
                throw new IOException("保存过程中原文件已变化，请换一个文件名。");
            }
            File.Move(temporary, existing.FullName, previousTime.HasValue);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}

internal sealed class PinnedCaptureForm : Form
{
    private readonly Bitmap image;
    private readonly ContextMenuStrip menu = new();
    private Point? grab;

    public PinnedCaptureForm(Bitmap source)
    {
        ArgumentNullException.ThrowIfNull(source);
        image = (Bitmap)source.Clone();
        Text = AppIdentity.Caption("截图贴图");
        AccessibleName = Text;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(39, 42, 49);
        DoubleBuffered = true;
        Cursor = Cursors.SizeAll;
        var screen = Screen.FromPoint(MousePosition).WorkingArea;
        double scale = Math.Min(1, Math.Min(screen.Width / (double)image.Width, screen.Height / (double)image.Height));
        ClientSize = new Size(Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale)));
        Location = new Point(Math.Clamp(MousePosition.X + 10, screen.Left, Math.Max(screen.Left, screen.Right - Width)),
            Math.Clamp(MousePosition.Y + 10, screen.Top, Math.Max(screen.Top, screen.Bottom - Height)));
        menu.Items.Add("复制图片", null, (_, _) => Run(false));
        menu.Items.Add("另存为…", null, (_, _) => Run(true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("关闭贴图", null, (_, _) => Close());
        ContextMenuStrip = menu;
    }
    private async void Run(bool save)
    {
        if (!Enabled || IsDisposed) { return; }
        try
        {
            // 贴图仍会被 WM_PAINT 读取，后台编码不能和窗体共用同一个 GDI+ 对象。
            using var snapshot = (Bitmap)image.Clone();
            if (save) { await ImageFinish.SaveAsync(this, snapshot, false); }
            else { await ImageFinish.CopyAsync(this, snapshot); }
        }
        catch (Exception ex)
        {
            if (!IsDisposed) { MessageBox.Show(this, ex.GetBaseException().Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Information); }
        }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
        e.Graphics.DrawImage(image, ClientRectangle, new Rectangle(Point.Empty, image.Size), GraphicsUnit.Pixel);
        base.OnPaint(e);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            grab = e.Location;
            Capture = true;
        }
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (grab is Point p)
        {
            var cursor = MousePosition;
            Location = new Point(cursor.X - p.X, cursor.Y - p.Y);
        }
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
        {
            grab = null;
            Capture = false;
        }
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture)
        {
            grab = null;
        }
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            Close();
            return true;
        }
        if (keyData == (Keys.Control | Keys.C))
        {
            Run(false);
            return true;
        }
        if (keyData == (Keys.Control | Keys.S))
        {
            Run(true);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            menu.Dispose();
            image.Dispose();
        }
        base.Dispose(disposing);
    }
}
