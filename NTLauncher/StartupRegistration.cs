using Microsoft.Win32;

namespace NTLauncher;

// 自启动项属于当前 Windows 用户，多个目录的 config.ini 只能记录各自上次保存的偏好。
internal sealed class StartupRegistration(string executable, string keyPath = @"Software\Microsoft\Windows\CurrentVersion\Run")
{
    private const string ValueName = AppIdentity.Name;
    private const string LegacyValueName = "QQSSL_NTLauncher";
    private sealed record Entry(string Command, RegistryValueKind Kind);
    private Entry? original, legacy;
    public bool ReadFailed { get; private set; }
    public bool IsBuildOutput { get; } = InProjectBin(executable);
    public bool HasEntry => original != null || legacy != null;
    public bool HasLegacyEntry => legacy != null;
    public bool CanEdit => !ReadFailed && (!IsBuildOutput || IsCurrent);
    public bool IsCurrent => string.Equals(TrayPath(original), executable, StringComparison.OrdinalIgnoreCase);

    private static string? TrayPath(Entry? entry)
    {
        if (entry == null)
        {
            return null;
        }
        string command = entry.Kind == RegistryValueKind.ExpandString
            ? Environment.ExpandEnvironmentVariables(entry.Command) : entry.Command;
        command = command.Trim();
        const string tray = "--tray";
        if (command.Length <= tray.Length || !command.EndsWith(tray, StringComparison.OrdinalIgnoreCase)
            || !char.IsWhiteSpace(command[^(tray.Length + 1)]))
        {
            return null;
        }
        string path = command[..^tray.Length].TrimEnd();
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"')
        {
            path = path[1..^1];
        }
        else if (path.Any(char.IsWhiteSpace))
        {
            return null;
        }
        return !path.Contains('"') && Path.IsPathFullyQualified(path) ? path : null;
    }

    private static bool InProjectBin(string file)
    {
        // 只限制本项目的临时输出，复制到任意独立目录后仍可正常设置开机启动。
        for (var dir = Directory.GetParent(file); dir?.Parent != null; dir = dir.Parent)
        {
            if (dir.Name.Equals("bin", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(dir.Parent.FullName, "NTLauncher.csproj")))
            {
                return true;
            }
        }
        return false;
    }

    public void Refresh()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath);
            original = Read(key);
            legacy = ReadLegacy(key);
            ReadFailed = false;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // 无权读取时仍允许修改录屏等设置，不能把未知的启动项当成已关闭。
            original = null;
            legacy = null;
            ReadFailed = true;
        }
    }

    private static Entry? Read(RegistryKey? key)
    {
        if (key == null)
        {
            return null;
        }
        return key.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) switch
        {
            null => null,
            string command => new Entry(command, key.GetValueKind(ValueName)),
            _ => throw new IOException("无法识别开机启动项。")
        };
    }

    private static Entry? ReadLegacy(RegistryKey? key)
    {
        // 旧键必须同时符合原程序名和托盘参数。其他命令不归墨影管理。
        if (key?.GetValue(LegacyValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string command)
        {
            return null;
        }
        var entry = new Entry(command, key.GetValueKind(LegacyValueName));
        return string.Equals(Path.GetFileName(TrayPath(entry)), "NTLauncher.exe", StringComparison.OrdinalIgnoreCase)
            ? entry : null;
    }

    private static void Write(RegistryKey key, Entry? entry, string name = ValueName)
    {
        if (entry == null)
        {
            key.DeleteValue(name, false);
        }
        else
        {
            key.SetValue(name, entry.Command, entry.Kind);
        }
    }

    public void Commit(bool enabled, Action save)
    {
        if (!CanEdit)
        {
            save();
            return;
        }
        // 比较打开设置时的实际登记状态。未勾选的其他副本不能被删除，原 INI 已勾选也能显式修复路径。
        bool changed = enabled != IsCurrent;
        using var key = changed ? Registry.CurrentUser.CreateSubKey(keyPath, true) : Registry.CurrentUser.OpenSubKey(keyPath);
        if (Read(key) != original || (changed && enabled && ReadLegacy(key) != legacy))
        {
            throw new IOException("开机启动项已变化，请重新打开通用设置。");
        }
        if (!changed)
        {
            save();
            return;
        }
        if (key == null)
        {
            throw new IOException("无法访问开机启动设置。");
        }
        var next = enabled ? new Entry($"\"{executable}\" --tray", RegistryValueKind.String) : null;
        bool removedLegacy = false;
        Write(key, next);
        try
        {
            // 仅在用户明确开启墨影自启动时接替旧版。先登记新入口，配置保存失败则恢复两项。
            if (enabled && legacy != null)
            {
                if (ReadLegacy(key) != legacy)
                {
                    throw new IOException("旧版启动项已变化，请重新打开通用设置。");
                }
                Write(key, null, LegacyValueName);
                removedLegacy = true;
            }
            save();
            original = next;
            if (removedLegacy)
            {
                legacy = null;
            }
        }
        catch
        {
            // 配置写入失败时仅撤回自己的更改，保留原命令和注册表值类型。
            if (Read(key) == next)
            {
                Write(key, original);
            }
            if (removedLegacy && key.GetValue(LegacyValueName) == null)
            {
                Write(key, legacy, LegacyValueName);
            }
            throw;
        }
    }
}
