using System.Runtime.InteropServices;

namespace NTLauncher;

internal static class WindowVisibility
{
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);

    // 隐藏启动时 Windows 可能忽略首次显示请求，此时 WinForms 的 Visible 和焦点都可能已为真。
    // 仅补显用户刚请求打开的同一窗口，不能影响主动隐藏的托盘主窗体或重新触发初始化。
    internal static void EnsureShown(Form form)
    {
        if (form.Visible && form.IsHandleCreated && !IsWindowVisible(form.Handle))
        {
            const int SW_SHOW = 5;
            ShowWindow(form.Handle, SW_SHOW);
        }
    }
}
