using System.Runtime.InteropServices;
using System.Text;
using ScreenRecorderLib;

namespace NTLauncher;

internal enum TargetKind
{
    Display = 1, Area = 2, Window = 3
}

internal sealed record CaptureTarget(TargetKind Kind, string Device, Rectangle Bounds, IntPtr Window, int Pid, string Title)
{
    public static CaptureTarget Full(Screen s) => new(TargetKind.Display, s.DeviceName, s.Bounds, IntPtr.Zero, 0, "整屏");
    public static CaptureTarget Area(Screen s, Rectangle bounds) => new(TargetKind.Area, s.DeviceName, bounds, IntPtr.Zero, 0, "区域");
    public string SizeText => $"{Bounds.Width} × {Bounds.Height}";

    public bool WindowAvailable() => Pid > 0 && OwnerOf(Window) == Pid;

    internal static int OwnerOf(IntPtr handle)
    {
        if (handle == IntPtr.Zero || !IsWindow(handle) || IsIconic(handle))
        {
            return 0;
        }
        GetWindowThreadProcessId(handle, out var pid);
        return pid;
    }

    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
}

internal sealed partial class CaptureWindows
{
    private readonly CaptureTarget desktopTarget;
    private readonly List<WindowPart> screenshots = [];
    private readonly List<CaptureTarget> external = [];
    private IReadOnlyList<CaptureTarget>? recordable;

    internal CaptureWindows(Rectangle desktop)
    {
        // 多屏下整个桌面可能包含负坐标，沿用手动跨屏选区的范围。
        var display = Screen.FromRectangle(desktop);
        desktopTarget = display.Bounds == desktop ? CaptureTarget.Full(display) : CaptureTarget.Area(display, desktop);
    }

    public static CaptureWindows Snapshot(Rectangle desktop)
    {
        var result = new CaptureWindows(desktop);
        var className = new StringBuilder(128);
        // 顶层窗口保留从前到后的顺序。弹窗可以没有标题，也可以属于墨影自身。
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) { return true; }
            int owner = CaptureTarget.OwnerOf(h);
            if (owner <= 0) { return true; }
            var bounds = FrameBounds(h);
            if (bounds.Width < 16 || bounds.Height < 16) { return true; }
            var window = new CaptureTarget(TargetKind.Window, Screen.FromRectangle(bounds).DeviceName, bounds, h, owner, "");
            if (owner != Environment.ProcessId) { result.external.Add(window); }

            var visible = Rectangle.Intersect(bounds, desktop);
            if (visible.Width > 0 && visible.Height > 0 && CanSnap(h, className))
            {
                result.screenshots.Add(SnapshotParts(visible == bounds ? window : window with { Bounds = visible }));
            }
            return true;
        }, IntPtr.Zero);
        return result;
    }

    public CaptureTarget? At(Point point, CaptureMode mode, bool fine = false, List<CaptureTarget>? levels = null)
    {
        levels?.Clear();
        if (mode == CaptureMode.Screenshot)
        {
            foreach (var root in screenshots)
            {
                if (root.Target.Bounds.Contains(point)) { return fine ? root.Pick(point, levels) : root.Target; }
            }
            return desktopTarget;
        }
        foreach (var window in Recordable)
        {
            if (window.Bounds.Contains(point)) { return window; }
        }
        return null;
    }

    // 截图直接裁剪冻结像素。录屏和长截图沿用录屏库的外部窗口名单，只在进入相应模式时查询一次。
    private IReadOnlyList<CaptureTarget> Recordable
    {
        get
        {
            if (recordable != null) { return recordable; }
            try
            {
                var allowed = Recorder.GetWindows().Where(w => !string.IsNullOrWhiteSpace(w.Title))
                    .GroupBy(w => (w.Handle, w.Pid)).ToDictionary(g => g.Key, g => g.First().Title);
                recordable = external.Where(w => allowed.ContainsKey((w.Window, w.Pid)))
                    .Select(w => w with { Title = allowed[(w.Window, w.Pid)] }).ToArray();
            }
            catch { recordable = []; }
            return recordable;
        }
    }

    public CaptureTarget ForRecording(CaptureTarget selected)
    {
        // 已在截图中点选的弹窗未必支持按窗口录制，此时沿用用户确认过的桌面区域。
        return Recordable.FirstOrDefault(w => w.Window == selected.Window && w.Pid == selected.Pid && w.Bounds == selected.Bounds)
            ?? CaptureTarget.Area(Screen.FromRectangle(selected.Bounds), selected.Bounds);
    }

    private static Rectangle FrameBounds(IntPtr h)
    {
        const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        // DWM 的可见边框是物理像素，不含透明缩放边缘。兼容模式下改用与鼠标相同的虚拟化坐标。
        if (Application.HighDpiMode is not (HighDpiMode.PerMonitorV2 or HighDpiMode.PerMonitor) ||
            DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out WinRect r, Marshal.SizeOf<WinRect>()) != 0 ||
            r.Right <= r.Left || r.Bottom <= r.Top)
        {
            if (!GetWindowRect(h, out r)) { return Rectangle.Empty; }
        }
        return r.Bounds;
    }

    private static bool CanSnap(IntPtr h, StringBuilder className)
    {
        const int DWMWA_CLOAKED = 14, GWL_EXSTYLE = -20, WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000;
        const uint LWA_ALPHA = 2;
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) { return false; }
        var style = GetWindowLongW(h, GWL_EXSTYLE);
        if ((style & WS_EX_LAYERED) != 0)
        {
            // 鼠标穿透层和完全透明的辅助窗不应抢走下层窗口的选区。
            if ((style & WS_EX_TRANSPARENT) != 0) { return false; }
            if (GetLayeredWindowAttributes(h, out _, out var alpha, out var flags) && (flags & LWA_ALPHA) != 0 && alpha == 0)
            {
                return false;
            }
        }
        if (GetClassName(h, className, className.Capacity) == 0) { return false; }
        return className.ToString() is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "tooltips_class32" or "SysShadow");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle Bounds => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }
    private delegate bool Visit(IntPtr window, IntPtr arg);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Visit visitor, IntPtr arg);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out WinRect bounds);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(IntPtr h, out uint key, out byte alpha, out uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder name, int length);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out WinRect bounds, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
}
