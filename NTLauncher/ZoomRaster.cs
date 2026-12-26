using System.Runtime.InteropServices;

namespace NTLauncher;

// 滚动时复用一次展平的屏幕位图，让 GDI 直接缩放到窗口缓冲区，停止后仍由原图高质量绘制。
// 仅在界面线程访问，不能把这个合成了背景色的副本交给剪贴板或保存入口。
internal sealed class ZoomRaster : IDisposable
{
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint source);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint handle);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(nint dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(nint dc, int x, int y, out Point previous);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(nint target, int x, int y, int w, int h,
        nint source, int srcX, int srcY, int srcWidth, int srcHeight, uint operation);

    private nint bitmap;

    internal bool Draw(Graphics graphics, Bitmap image, Color background, Rectangle destination)
    {
        if (bitmap == 0)
        {
            // GetHbitmap 经过 Win32 COLORREF 转换，背景红、蓝通道与 GDI+ 绘制顺序相反。
            try { bitmap = image.GetHbitmap(Color.FromArgb(background.B, background.G, background.R)); }
            catch (Exception ex) when (ex is ExternalException or ArgumentException or OutOfMemoryException) { return false; }
        }
        nint target = graphics.GetHdc();
        try
        {
            nint source = CreateCompatibleDC(target);
            if (source == 0) { return false; }
            try
            {
                nint previous = SelectObject(source, bitmap);
                if (previous == 0 || previous == -1) { return false; }
                // 小图用半色调采样，大图逐帧这样处理代价过高。停止滚动后统一使用高质量插值。
                const int colorOnColor = 3, halftone = 4;
                bool smooth = (long)destination.Width * destination.Height <= 1_200_000;
                int mode = SetStretchBltMode(target, smooth ? halftone : colorOnColor);
                Point origin = default;
                bool restore = smooth && SetBrushOrgEx(target, 0, 0, out origin);
                try
                {
                    return StretchBlt(target, destination.X, destination.Y, destination.Width, destination.Height,
                        source, 0, 0, image.Width, image.Height, 0x00CC0020); // SRCCOPY
                }
                finally
                {
                    SetStretchBltMode(target, mode);
                    if (restore) { SetBrushOrgEx(target, origin.X, origin.Y, out _); }
                    SelectObject(source, previous);
                }
            }
            finally { DeleteDC(source); }
        }
        finally { graphics.ReleaseHdc(target); }
    }

    internal void Release()
    {
        if (bitmap == 0) { return; }
        DeleteObject(bitmap);
        bitmap = 0;
    }

    public void Dispose() => Release();
}
