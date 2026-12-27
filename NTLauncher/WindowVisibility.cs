using System.Runtime.InteropServices;
using System.Diagnostics;

namespace NTLauncher;

internal static class WindowVisibility
{
    // 普通截图工作区全屏置顶，仅指定 ShowDialog 的 owner 时，失去前台激活的对话框可能被工作区挡住。
    // 只让这次模态窗口继承所属窗口的置顶状态，长图编辑器不会因此盖住其他应用。
    internal static DialogResult ShowCaptureDialog(Form dialog, IWin32Window owner)
    {
        dialog.TopMost = owner is Form { TopMost: true };
        return dialog.ShowDialog(owner);
    }

    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();

    // 不在界面线程阻塞等待合成。远程桌面等环境可能立即返回，退回短延时避免空转。
    internal static async Task PostFrameAsync(Control owner, long previous, Action frame)
    {
        int status = await Task.Run(DwmFlush).ConfigureAwait(false);
        if (status != 0 || Stopwatch.GetElapsedTime(previous).TotalMilliseconds < 2) { await Task.Delay(8).ConfigureAwait(false); }
        // 原生滚轮消息不保证有 WinForms 同步上下文。回到窗口线程再检查代次，避免旧帧覆盖点击或复位。
        try { owner.BeginInvoke(frame); }
        catch (InvalidOperationException) { } // 等待合成期间窗口已关闭。
    }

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
