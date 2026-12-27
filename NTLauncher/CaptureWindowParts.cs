using System.Runtime.InteropServices;

namespace NTLauncher;

internal sealed partial class CaptureWindows
{
    // 细选仍然截取屏幕上的矩形区域，不能把标题栏或子控件的句柄当成可录制的顶层窗口。
    private sealed class WindowPart(CaptureTarget target, Rectangle client, CaptureTarget? caption)
    {
        public CaptureTarget Target => target;
        public Rectangle Client => client;
        public List<WindowPart> Children { get; } = [];

        public CaptureTarget Pick(Point point, List<CaptureTarget>? levels)
        {
            // 从整窗到指针下的最内层只保留一条路径。同尺寸布局容器不消耗一格滚轮。
            if (levels != null && (levels.Count == 0 || levels[^1].Bounds != target.Bounds))
            {
                levels.Add(target);
            }
            if (caption != null && caption.Bounds.Contains(point))
            {
                levels?.Add(caption);
                return caption;
            }
            // 每层只进入最上面的命中项，不能穿到已被遮住的兄弟窗体。
            foreach (var child in Children)
            {
                if (child.Target.Bounds.Contains(point)) { return child.Pick(point, levels); }
            }
            return target;
        }
    }

    private static WindowPart SnapshotParts(CaptureTarget window)
    {
        var info = new WindowInfo { Size = Marshal.SizeOf<WindowInfo>() };
        if (!GetWindowInfo(window.Window, ref info)) { return new(window, window.Bounds, null); }
        var root = ReadPart(window.Window, window, info);
        var parents = new Dictionary<nint, WindowPart> { [window.Window] = root };
        // 跟随桌面快照冻结子窗体层级。按 Shift 和移动鼠标时只查内存，不向目标程序发送消息。
        EnumChildWindows(window.Window, (handle, _) =>
        {
            const int WS_VISIBLE = 0x10000000, WS_EX_TRANSPARENT = 0x20;
            const uint GA_PARENT = 1;
            if (!parents.TryGetValue(GetAncestor(handle, GA_PARENT), out var parent) ||
                !GetWindowInfo(handle, ref info) || (info.Style & WS_VISIBLE) == 0 ||
                (info.ExStyle & WS_EX_TRANSPARENT) != 0) { return true; }
            var bounds = Rectangle.Intersect(parent.Client, info.Frame.Bounds);
            if (bounds.Width < 3 || bounds.Height < 3) { return true; }
            var target = bounds == parent.Target.Bounds ? parent.Target : AreaPart(bounds, "子窗体");
            var part = ReadPart(handle, target, info);
            parent.Children.Add(part);
            parents[handle] = part;
            return true;
        }, 0);
        return root;
    }

    private static CaptureTarget AreaPart(Rectangle bounds, string title) =>
        new(TargetKind.Area, Screen.FromRectangle(bounds).DeviceName, bounds, 0, 0, title);

    private static WindowPart ReadPart(nint handle, CaptureTarget target, WindowInfo info)
    {
        const int WS_CAPTION = 0x00c00000, STATE_SYSTEM_INVISIBLE = 0x8000, STATE_SYSTEM_OFFSCREEN = 0x10000;
        var client = Rectangle.Intersect(target.Bounds, info.Client.Bounds);
        CaptureTarget? caption = null;
        if ((info.Style & WS_CAPTION) == WS_CAPTION)
        {
            // Windows 报告的标题栏不含左侧系统菜单。沿用整窗可见宽度，连同图标和窗口按钮一起截取。
            var bar = new TitleBarInfo { Size = Marshal.SizeOf<TitleBarInfo>() };
            if (GetTitleBarInfo(handle, ref bar) && (bar.State & (STATE_SYSTEM_INVISIBLE | STATE_SYSTEM_OFFSCREEN)) == 0 &&
                bar.Frame.Right > bar.Frame.Left && bar.Frame.Bottom > bar.Frame.Top &&
                bar.Frame.Bottom > target.Bounds.Top && bar.Frame.Bottom < target.Bounds.Bottom)
            {
                caption = AreaPart(Rectangle.FromLTRB(target.Bounds.Left, target.Bounds.Top, target.Bounds.Right,
                    bar.Frame.Bottom), "标题栏");
            }
        }
        return new(target, client, caption);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowInfo
    {
        public int Size;
        public WinRect Frame, Client;
        public int Style, ExStyle, Status, BorderWidth, BorderHeight;
        public ushort Type, Version;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TitleBarInfo
    {
        public int Size;
        public WinRect Frame;
        public int State, Reserved, Minimize, Maximize, Help, Close;
    }

    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, Visit visitor, nint data);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint h, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowInfo(nint h, ref WindowInfo info);
    [DllImport("user32.dll")] private static extern bool GetTitleBarInfo(nint h, ref TitleBarInfo info);
}
