using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace NTLauncher;

// 只识别客户端自身的程序名。协议处理器、卸载命令和第三方传入的参数都不作为启动命令。
internal sealed record ShareClient(string Name, string[] Programs, string[] Folders, string[] Registration)
{
    internal static readonly ShareClient[] All =
    [
        new("微信", ["Weixin", "WeChat"], [@"Tencent\Weixin", @"Tencent\WeChat"], ["Weixin", "WeChat"]),
        new("QQ", ["QQ"], [@"Tencent\QQNT", @"Tencent\QQ\Bin", "QQNT"], ["QQ", "QQNT", "腾讯QQ"]),
        new("钉钉", ["DingtalkLauncher", "DingTalk"], ["DingDing", "DingTalk"], ["DingTalk", "钉钉"]),
        new("飞书", ["Feishu", "Lark"], ["Feishu", "Lark"], ["Feishu", "飞书", "Lark"]),
        new("企业微信", ["WXWork"], [@"WXWork", @"Tencent\WXWork"], ["企业微信", "WXWork", "WeCom"])
    ];

    internal string? FindExecutable()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var windows = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion");
                    foreach (var name in Programs)
                    {
                        using var app = windows?.OpenSubKey(@"App Paths\" + name + ".exe");
                        if (FromIcon(app?.GetValue(null) as string) is string path) { return path; }
                    }
                    foreach (var name in Registration)
                    {
                        using var app = windows?.OpenSubKey(@"Uninstall\" + name);
                        if (FromIcon(app?.GetValue("DisplayIcon") as string) is string icon) { return icon; }
                        if (InFolder(app?.GetValue("InstallLocation") as string) is string path) { return path; }
                    }
                    foreach (var name in Programs)
                    {
                        if (name is not ("Weixin" or "WeChat" or "QQ" or "WXWork")) { continue; }
                        using var app = root.OpenSubKey(@"Software\Tencent\" + name);
                        if (InFolder(app?.GetValue("InstallPath") as string) is string path) { return path; }
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
            }
        }
        foreach (var location in new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86 })
        {
            foreach (var folder in Folders)
            {
                if (InFolder(Path.Combine(Environment.GetFolderPath(location), folder)) is string path) { return path; }
            }
        }
        return null;
    }

    internal string? FromIcon(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return null; }
        int comma = value.LastIndexOf(',');
        if (comma >= 0 && int.TryParse(value.AsSpan(comma + 1), out _)) { value = value[..comma]; }
        string path = value.Trim().Trim('"');
        return Local(path) && Programs.Any(name => string.Equals(Path.GetFileName(path), name + ".exe",
            StringComparison.OrdinalIgnoreCase)) && File.Exists(path) ? path : null;
    }

    private string? InFolder(string? directory)
    {
        string folder = directory?.Trim().Trim('"') ?? "";
        if (!Local(folder)) { return null; }
        return Programs.Select(name => Path.Combine(folder, name + ".exe")).FirstOrDefault(File.Exists);
    }

    private static bool Local(string path) => Path.IsPathFullyQualified(path) && path[1] == ':';

    // 企业微信等会留下可见的 1×1 辅助窗口，不能仅凭进程或 MainWindowHandle 判断主窗口。
    internal nint FindWindow()
    {
        var ids = new HashSet<int>();
        foreach (var name in Programs)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process) { ids.Add(process.Id); }
            }
        }
        if (ids.Count == 0) { return 0; }
        nint result = 0;
        var title = new StringBuilder(256);
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out int pid);
            const int GW_OWNER = 4;
            if (!ids.Contains(pid) || !IsWindowVisible(window) || GetWindow(window, GW_OWNER) != 0 ||
                !GetWindowRect(window, out var box) || box.Right - box.Left < 100 || box.Bottom - box.Top < 24 ||
                GetWindowText(window, title, title.Capacity) == 0) { return true; }
            string text = title.ToString();
            if (text != Name && !Programs.Contains(text, StringComparer.OrdinalIgnoreCase) &&
                !text.EndsWith(" - " + Name, StringComparison.Ordinal)) { return true; }
            result = window;
            return false;
        }, 0);
        return result;
    }

    internal bool Activate(string? executable)
    {
        nint window = FindWindow();
        if (window != 0)
        {
            const int SW_RESTORE = 9;
            if (IsIconic(window)) { ShowWindowAsync(window, SW_RESTORE); }
            return SetForegroundWindow(window);
        }
        if (FromIcon(executable) is not string program) { throw new FileNotFoundException($"未找到{Name}客户端"); }
        // 用客户端自身的单实例入口唤起托盘窗口。图片留在本机，绝不向未知焦点模拟粘贴或回车。
        using var launched = Process.Start(new ProcessStartInfo(program)
        {
            UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(program)!
        });
        if (launched == null) { throw new Win32Exception($"无法启动{Name}"); }
        return false; // 启动进程不代表窗口已经出现。
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowBounds { public int Left, Top, Right, Bottom; }
    private delegate bool Visit(nint window, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Visit visit, nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out WindowBounds rect);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder title, int size);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
}
