using System.Drawing.Drawing2D;
using System.Diagnostics;

namespace NTLauncher;

// 两个窗口的 100% 都以刚打开时的显示尺寸为准，预览缩放内容，贴图缩放整个窗口。
internal sealed class ImageZoom : IDisposable
{
    internal const int MinStep = 1, MaxStep = 30, DefaultStep = 8;
    private readonly Control owner;
    private readonly Font font;
    private readonly Action<double> apply;
    private readonly System.Windows.Forms.Timer timeout = new() { Interval = 1000 };
    private int generation;
    private double displayed;
    internal double Target { get; private set; } = 1;
    internal bool Moving { get; private set; }
    public string Text { get; private set; } = "";

    internal ImageZoom(Control owner, Font font, Action<double> apply)
    {
        this.owner = owner;
        this.font = font;
        this.apply = apply;
        timeout.Tick += (_, _) => Clear();
    }

    internal void Wheel(double current, int delta, double maximum, int stepPercent)
    {
        if (delta == 0) { return; }
        // 同向输入累加到目标倍率，保留触控板的小于一格的增量。反向时丢弃仍会把画面推向旧方向的余量。
        double factor = Math.Pow(1 + stepPercent / 100d, (double)delta / SystemInformation.MouseWheelScrollDelta);
        double next = (Moving ? Target : current) * factor;
        if ((next - current) * delta < 0) { next = current * factor; }
        Target = Math.Abs(next - 1) < .000001 ? 1 : Math.Clamp(next, .25, maximum);
        if (Target == current || !SystemInformation.IsMenuAnimationEnabled)
        {
            Stop();
            apply(Target);
            return;
        }
        if (Moving) { return; }
        displayed = current;
        Moving = true;
        Advance(++generation, 0);
    }

    private void Advance(int id, long last)
    {
        if (id != generation || owner.IsDisposed || owner.Disposing) { return; }
        long now = Stopwatch.GetTimestamp();
        // 输入当下就给一小步反馈，后续每次只等待一帧。新的滚轮消息更新同一目标，不排队播放。
        double elapsed = last == 0 ? 4 : Stopwatch.GetElapsedTime(last, now).TotalMilliseconds;
        double gap = Math.Log(Target / displayed);
        double step = gap * (1 - Math.Exp(-elapsed / 32));
        // 在对数尺度上缓出，限制慢帧的单次跳幅，最后精确停到目标而不累计误差。
        Moving = Math.Abs(gap) > .0005;
        displayed = Moving ? displayed * Math.Exp(Math.Clamp(step, -.028, .028)) : Target;
        apply(displayed);
        if (Moving && id == generation)
        {
            // 大图重采样可能超过一个刷新周期。先提交当前画面，再等下一帧，避免消息队列挤压绘制和滚轮。
            owner.Update();
            _ = WindowVisibility.PostFrameAsync(owner, now, () => Advance(id, now));
        }
    }

    internal bool Stop()
    {
        if (!Moving) { return false; }
        generation++;
        Moving = false;
        return true;
    }

    internal void Show(double ratio, bool persistent = false)
    {
        Text = $"{Math.Round(ratio * 100)}%";
        timeout.Stop();
        if (!persistent && !Moving) { timeout.Start(); }
        owner.Invalidate();
    }

    internal void Clear()
    {
        Stop();
        timeout.Stop();
        Text = "";
        owner.Invalidate();
    }

    internal void Draw(Graphics g, Rectangle area)
    {
        if (Text.Length == 0 || area.IsEmpty) { return; }
        int P(int n) => owner.LogicalToDeviceUnits(n);
        int width = TextRenderer.MeasureText(g, Text, font, Size.Empty, LauncherStyle.Line).Width + P(20);
        int height = font.Height + P(8);
        int x = Math.Max(area.Left, area.Right - width - P(10));
        int y = Math.Max(area.Top, area.Bottom - height - P(10));
        var chip = Rectangle.Intersect(area, new Rectangle(x, y, width, height));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        LauncherStyle.Box(g, chip, P(7), Color.FromArgb(184, 24, 23, 22), Color.Empty, 0);
        TextRenderer.DrawText(g, Text, font, chip, Color.White, LauncherStyle.Line | TextFormatFlags.HorizontalCenter);
    }

    public void Dispose()
    {
        Stop();
        timeout.Dispose();
    }
}
