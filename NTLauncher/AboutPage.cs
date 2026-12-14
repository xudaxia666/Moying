using System.Diagnostics;
using System.Drawing.Drawing2D;
using static NTLauncher.LauncherStyle;

namespace NTLauncher;

internal sealed class AboutButton() : LauncherButton("关于墨影")
{
    protected override void PaintButton(Graphics g, float d)
    {
        g.Clear(Paper);
        var color = Hot ? Red : Muted;
        LauncherStyle.Icon(g, Glyph.Info, Px(10), Height / 2f, Px(15), color);
        using var font = Typeface(14 * d);
        TextRenderer.DrawText(g, Text, font, new Rectangle(Px(24), 0, Width - Px(24), Height), color, Line);
    }
}

internal sealed class AboutPage : Panel
{
    public const int LogicalHeight = 244;
    // 与标题栏共用同一份图标，由标题栏释放。
    private readonly Image logo;
    private readonly ProjectLink author = new("原作者", AppIdentity.Author, AppIdentity.AuthorUrl);
    private readonly ProjectLink repository = new("项目仓库", AppIdentity.RepositoryUrl, AppIdentity.RepositoryUrl);

    public AboutPage(Image icon)
    {
        logo = icon;
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Paper;
        AccessibleName = $"关于{AppIdentity.Name}，版本 {AppIdentity.Version}";
        AutoScroll = true;
        Controls.AddRange([author, repository]);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        int P(int value) => LogicalToDeviceUnits(value);
        int width = Math.Max(P(330), ClientSize.Width - P(40));
        var origin = AutoScrollPosition;
        author.SetBounds(origin.X + P(20), origin.Y + P(110), width, P(56));
        repository.SetBounds(author.Left, author.Bottom, width, P(56));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        int P(int value) => LogicalToDeviceUnits(value);
        float d = DeviceDpi / 96f;
        int x = author.Left + P(12), y = author.Top - P(110);
        g.DrawImage(logo, new Rectangle(x, y + P(26), P(58), P(58)));
        using var heading = Typeface(24 * d, true);
        using var body = Typeface(14 * d);
        using var version = Typeface(16 * d, family: "Segoe UI");
        TextRenderer.DrawText(g, AppIdentity.Name, heading, new Rectangle(x + P(72), y + P(24), P(126), P(35)), Ink, Line);
        TextRenderer.DrawText(g, "截图与录屏", body, new Rectangle(x + P(72), y + P(60), P(126), P(24)), Muted, Line);
        TextRenderer.DrawText(g, "v" + AppIdentity.Version, version,
            new Rectangle(author.Right - P(128), y, P(116), P(110)), Muted, Line | TextFormatFlags.Right);
    }

    private sealed class ProjectLink : LauncherButton
    {
        private readonly string caption;
        public string Url { get; }

        public ProjectLink(string caption, string value, string url) : base(value)
        {
            this.caption = caption;
            Url = url;
            AccessibleRole = AccessibleRole.Link;
            AccessibleName = $"{caption} {value}";
            AccessibleDescription = url;
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            // 只在用户点击时由系统浏览器打开固定的公开链接。失败时保留关于页和设置草稿。
            try
            {
                using var browser = Process.Start(new ProcessStartInfo(Url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(FindForm(), ex.GetBaseException().Message, "无法打开" + caption,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        protected override void PaintButton(Graphics g, float d)
        {
            g.Clear(Hot ? Hover : Paper);
            using var rule = new Pen(Divider);
            g.DrawLine(rule, 0, 0, Width, 0);
            using var label = Typeface(15 * d);
            using var link = Typeface(15 * d, family: "Segoe UI");
            TextRenderer.DrawText(g, caption, label, new Rectangle(Px(12), 0, Px(70), Height), Ink, Line);
            var area = new Rectangle(Px(84), 0, Width - Px(122), Height);
            TextRenderer.DrawText(g, Text, link, area, Hot ? Red : Ink, Line | TextFormatFlags.Right | TextFormatFlags.EndEllipsis);
            LauncherStyle.Icon(g, Glyph.Forward, Width - Px(19), Height / 2f, Px(14), Hot ? Red : Muted);
        }
    }
}
