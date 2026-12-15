namespace NTLauncher;

// 四档各复用一套字体，由 WinForms 按显示器 DPI 换算点数。控件只借用字体，切换档位无需释放旧窗口的字体。
internal sealed class UiFonts(UiFontSize size)
{
    private static readonly Dictionary<UiFontSize, UiFonts> Sets =
        Enum.GetValues<UiFontSize>().ToDictionary(value => value, value => new UiFonts(value));

    public static UiFonts For(UiFontSize size) => Sets[size];
    public const float PointsPerPixel = 72f / 96f;

    private static Font Create(int pixels, FontStyle style = FontStyle.Regular) =>
        new("Microsoft YaHei UI", pixels * PointsPerPixel, style);

    public Font Body { get; } = Create((int)size);
    public Font Secondary { get; } = Create((int)size - 1);
    public Font Heading { get; } = Create((int)size + 2, FontStyle.Bold);
    public Font Reading { get; } = Create((int)size + 2);
    // 悬浮工具条和辅助提示的文字较密，保留比正文小一档的层级。
    public Font Compact { get; } = Create(size switch
    {
        UiFontSize.Small => 11,
        UiFontSize.Large => 13,
        UiFontSize.ExtraLarge => 14,
        _ => 12
    });
}
