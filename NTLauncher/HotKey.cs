using System.Runtime.InteropServices;

namespace NTLauncher;

// 注册给 user32 的修饰位与 MOD_* 常量一一对应，NoRepeat 只用于注册，不写入快捷键配置。
[Flags]
public enum KeyModifiers
{
    None = 0,
    Alt = 1 << 0,
    Ctrl = 1 << 1,
    Shift = 1 << 2,
    Windows = 1 << 3,
    NoRepeat = 1 << 14
}

public class HotKey
{
    public const int WM_HOTKEY = 0x0312;

    internal static string RegistrationError(Shortcut key, int code) => code == 1409
        ? $"{key} 已被占用，请换一个快捷键。"
        : $"{key} 无法注册，请换键（Windows {code}）。";

    // 明确保留 Windows 的错误码，注册冲突时让设置页显示原因并保留原组合键。
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RegisterHotKey(nint hWnd, int id, KeyModifiers fsModifiers, Keys vk);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterHotKey(nint hWnd, int id);
}
