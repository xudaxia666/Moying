using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NTLauncher.Search;

internal static class SearchAccess
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare sharing, nint security, uint disposition, uint flags, nint template);

    public static bool CanList(string directory, string root, HashSet<string>? verified = null)
    {
        // FILE_LIST_DIRECTORY 与仅能穿越目录不同；先检查父目录，不跟随重解析点。
        if (verified?.Contains(directory) == true) { return true; }
        if (!directory.StartsWith(root, StringComparison.OrdinalIgnoreCase)) { return false; }
        var check = new Stack<string>();
        string? current = directory;
        while (current != null && verified?.Contains(current) != true)
        {
            check.Push(current);
            current = Path.GetDirectoryName(current);
        }
        while (check.TryPop(out string? item))
        {
            using var handle = CreateFile(Path.Join(@"\\?\", item), 0x0001, FileShare.ReadWrite | FileShare.Delete, 0, 3,
                0x02000000 | 0x00200000, 0);
            if (handle.IsInvalid) { return false; }
            try
            {
                if ((File.GetAttributes(item) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                {
                    return false;
                }
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return false; }
            verified?.Add(item);
        }
        return true;
    }
}
