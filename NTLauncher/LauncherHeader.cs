using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using static NTLauncher.LauncherStyle;

namespace NTLauncher;

internal enum LauncherPage { Home = 0, Settings = 1, About = 2, IndexSettings = 3 }

internal sealed class LauncherHeader : Panel
{
    private readonly Bitmap home = LoadPainting("InkHome"), settings = LoadPainting("InkSettings");
    internal Bitmap Logo { get; } = LoadLogo();
    private readonly WindowButton back = new("返回快捷操作", Glyph.Back);
    private readonly WindowButton minimize = new("最小化", Glyph.Minimize), close = new("关闭到托盘", Glyph.Close);
    private LauncherPage page;

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, int msg, IntPtr wParam, IntPtr lParam);

    private static Bitmap LoadPainting(string name)
    {
        using var stream = typeof(LauncherHeader).Assembly.GetManifestResourceStream($"NTLauncher.Resources.{name}.png")!;
        using var image = Image.FromStream(stream);
        return new Bitmap(image);
    }

    private static Bitmap LoadLogo()
    {
        using var stream = typeof(LauncherHeader).Assembly.GetManifestResourceStream("NTLauncher.Resources.NTLauncher.ico")!;
        using var icon = new Icon(stream, 256, 256);
        return icon.ToBitmap();
    }

    public LauncherHeader(Action goBack)
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Color.White;
        back.Click += (_, _) => goBack();
        minimize.Click += (_, _) => FindForm()!.WindowState = FormWindowState.Minimized;
        close.Click += (_, _) => FindForm()!.Close();
        Controls.AddRange([back, minimize, close]);
    }

    public void Arrange(LauncherPage current)
    {
        page = current;
        int P(int v) => LogicalToDeviceUnits(v);
        back.Visible = page != LauncherPage.Home;
        back.AccessibleName = back.Text = page switch
        {
            LauncherPage.IndexSettings => "返回文件搜索",
            LauncherPage.About => "返回通用设置",
            _ => "返回快捷操作"
        };
        minimize.Visible = page != LauncherPage.IndexSettings;
        close.AccessibleName = close.Text = page == LauncherPage.IndexSettings ? "关闭索引设置" : "关闭到托盘";
        back.SetBounds(P(9), 0, P(41), Height);
        minimize.SetBounds(Width - P(79), 0, P(36), P(41));
        close.SetBounds(Width - P(43), 0, P(36), P(41));
        Invalidate(true);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && FindForm() is { } window)
        {
            // 将标题区域的拖动交给系统，避免跨屏时自行换算缩放后的鼠标坐标。
            Capture = false;
            const int WM_NCLBUTTONDOWN = 0xA1, HTCAPTION = 2;
            SendMessage(window.Handle, WM_NCLBUTTONDOWN, HTCAPTION, 0);
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Color.White);
        bool general = page != LauncherPage.Home;
        var image = general ? settings : home;
        // 画稿按原比例从底边对齐。设置页画稿上部留白被裁去，山脊不与返回按钮重叠。
        float w = general ? Math.Min(Width * .65f, Height * 5.3f) : Math.Min(Width, Height * 2.65f);
        float h = w * image.Height / image.Width;
        float x = general ? Width * .655f - w / 2 : Width - w;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(image, new RectangleF(x, Height - h, w, h));
        using var border = new Pen(Divider);
        g.DrawLine(border, 0, Height - 1, Width, Height - 1);
        if (!general)
        {
            int side = Math.Min(LogicalToDeviceUnits(54), Height / 2);
            g.DrawImage(Logo, new Rectangle(LogicalToDeviceUnits(20), (Height - side) / 2, side, side));
        }
        int left = LogicalToDeviceUnits(general ? 60 : 81);
        using var font = this.Typeface(general ? 4 : 12, true);
        string title = page switch
        {
            LauncherPage.About => "关于墨影",
            LauncherPage.Settings => "通用设置",
            LauncherPage.IndexSettings => "索引设置",
            _ => AppIdentity.Name
        };
        TextRenderer.DrawText(g, title, font,
            new Rectangle(left, 0, Width - left, Height), Ink, Line);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            home.Dispose();
            settings.Dispose();
            Logo.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class WindowButton : LauncherButton
    {
        private readonly Glyph symbol;

        public WindowButton(string name, Glyph symbol) : base(name)
        {
            this.symbol = symbol;
            // 平面按钮默认跳过背景绘制。图标未覆盖的部分必须先重绘父级山水图，避免复用其它按钮的残影。
            SetStyle(ControlStyles.Opaque, false);
            BackColor = Color.Transparent;
        }

        protected override void PaintButton(Graphics g, float d)
        {
            if (Hot)
            {
                LauncherStyle.Box(g, new RectangleF(2 * d, (Height - 30 * d) / 2, Width - 4 * d, 30 * d),
                    5 * d, symbol == Glyph.Close ? Red : Hover, Color.Empty, 0);
            }
            LauncherStyle.Icon(g, symbol, Width / 2f, Height / 2f, (symbol == Glyph.Back ? 19 : 12) * d,
                symbol == Glyph.Close && Hot ? Color.White : Ink);
        }
    }
}

internal enum LaunchAction { Screenshot = 1, Record = 2, Folder = 3, Settings = 4, History = 5, Search = 6 }

internal sealed class LaunchTile(string title, LaunchAction action) : LauncherButton(title)
{
    public string Detail { get; set; } = "";
    public string Subtitle { get; set; } = "";

    protected override void PaintButton(Graphics g, float d)
    {
        bool settings = action == LaunchAction.Settings, folder = action == LaunchAction.Folder;
        var ink = settings ? Color.White : Enabled ? Ink : Muted;
        g.Clear(settings ? Hot ? Color.FromArgb(55, 53, 53) : Dark : Hot ? Hover : Paper);
        float cy = Height / 2f;
        using var divider = new Pen(Divider);
        if (action is LaunchAction.History or LaunchAction.Search)
        {
            bool history = action == LaunchAction.History;
            LauncherStyle.Icon(g, history ? Glyph.Picture : Glyph.Search, Px(33), cy, Px(21), ink);
            using var titleFont = this.Typeface(1, true);
            using var small = this.Typeface(-2);
            TextRenderer.DrawText(g, Text, titleFont, new Rectangle(Px(57), 0, Width - Px(65), Height / 2),
                ink, (Line & ~TextFormatFlags.VerticalCenter) | TextFormatFlags.Bottom);
            TextRenderer.DrawText(g, Detail, small, new Rectangle(Px(57), Height / 2 + Px(3), Width - Px(65), Height / 2),
                Muted, (Line & ~TextFormatFlags.VerticalCenter) | TextFormatFlags.EndEllipsis);
            if (history) { g.DrawLine(divider, Width - 1, Px(16), Width - 1, Height - Px(16)); }
            g.DrawLine(divider, 0, Height - 1, Width, Height - 1);
            return;
        }
        using var font = this.Typeface(settings || folder ? 0 : 3, !settings && !folder);
        if (settings || folder)
        {
            LauncherStyle.Icon(g, settings ? Glyph.Settings : Glyph.Folder, 34 * d, cy, (settings ? 22 : 20) * d, ink);
        }
        else
        {
            PaintCaptureIcon(g, 34 * d, cy, d * .88f, ink);
        }
        int x = Px(60);
        bool caption = Subtitle.Length > 0 && Height >= Px(54);
        TextRenderer.DrawText(g, Text, font, new Rectangle(x, caption ? -Px(10) : 0, Width - x, Height), ink, Line);
        if (settings)
        {
            LauncherStyle.Icon(g, Glyph.Next, Width - Px(25), cy, Px(14), Color.White);
            return;
        }
        g.DrawLine(divider, action == LaunchAction.Screenshot ? Px(20) : 0, Height - 1,
            Width - (action == LaunchAction.Screenshot ? Px(20) : 0), Height - 1);
        if (folder)
        {
            int start = x + TextRenderer.MeasureText(g, Text, font, Size.Empty, Line).Width + Px(16);
            int open = Width - Px(38) - TextRenderer.MeasureText(g, "打开", font, Size.Empty, Line).Width;
            using var path = this.Typeface(-1);
            TextRenderer.DrawText(g, Detail, path, new Rectangle(start, 0, Math.Max(1, open - Px(10) - start), Height),
                Muted, Line | TextFormatFlags.PathEllipsis);
            TextRenderer.DrawText(g, "打开", font, new Rectangle(open, 0, Width - open, Height), ink, Line);
            LauncherStyle.Icon(g, Glyph.Forward, Width - Px(26), cy, Px(16), ink);
            return;
        }
        int keys = x + TextRenderer.MeasureText(g, Text, font, Size.Empty, Line).Width + Px(12);
        if (caption)
        {
            using var sub = this.Typeface(-2);
            TextRenderer.DrawText(g, Subtitle, sub, new Rectangle(x, Px(13), Width - x - Px(198), Height),
                Muted, Line | TextFormatFlags.EndEllipsis);
        }
        this.DrawKeys(g, Detail, new Rectangle(keys, 0, Width - keys - Px(19), Height), d, true, false, Enabled);
    }

    private void PaintCaptureIcon(Graphics g, float x, float y, float d, Color ink)
    {
        // 延用原启动器的取景框和录制圆点，避免和文档扫描、摄像头入口混淆。
        if (action == LaunchAction.Record)
        {
            using var ring = new Pen(Red, 2 * d);
            using var dot = new SolidBrush(Red);
            g.DrawEllipse(ring, x - 14 * d, y - 14 * d, 28 * d, 28 * d);
            g.FillEllipse(dot, x - 6 * d, y - 6 * d, 12 * d, 12 * d);
            return;
        }
        using var pen = new Pen(ink, 3 * d) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        foreach (var (dx, dy) in new[] { (-d, -d), (d, -d), (-d, d), (d, d) })
        {
            g.DrawLines(pen, new PointF[] { new(x + 6 * dx, y + 12 * dy), new(x + 12 * dx, y + 12 * dy), new(x + 12 * dx, y + 6 * dy) });
        }
    }
}
