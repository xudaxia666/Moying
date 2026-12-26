using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace NTLauncher;

internal sealed partial class HotKeyTask
{
    private static byte[] Hash(string file)
    {
        using var input = File.OpenRead(file);
        return SHA256.HashData(input);
    }

    // 与独立助手的校验一致。正式版固定 CNG 发布公钥，开发版仅信任首次确认的宿主和程序集。
    internal static byte[] ExpectedImage()
    {
        using var core = typeof(HotKeyTask).Assembly.GetManifestResourceStream("Moying.HotKey.exe")
            ?? throw new InvalidDataException("当前版本未包含截图快捷键助手。");
        string app = AppIdentity.ExecutablePath;
        byte[] pair = [.. Hash(app), .. Hash(Path.ChangeExtension(app, ".dll"))];
        string proof = Path.ChangeExtension(app, ".sig");
        var record = new byte[73];
        if (File.Exists(proof))
        {
            if (new FileInfo(proof).Length != 136) { throw new InvalidDataException("墨影发布签名不完整。"); }
            byte[] bytes = File.ReadAllBytes(proof);
            using var key = CngKey.Import(bytes[..72], CngKeyBlobFormat.EccPublicBlob);
            using var verifier = new ECDsaCng(key);
            if (key.KeySize != 256 || !verifier.VerifyData(pair, bytes.AsSpan(72), HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                throw new InvalidDataException("墨影发布签名校验失败。");
            }
            record[0] = 2;
            bytes.AsSpan(0, 72).CopyTo(record.AsSpan(1));
        }
        else
        {
            record[0] = 1;
            pair.CopyTo(record, 1);
        }
        using var image = new MemoryStream();
        core.CopyTo(image);
        image.Write(record);
        image.Write("Moying.HotKey.v1"u8);
        return image.ToArray();
    }

    private static bool TrustedOwner(SecurityIdentifier id) =>
        id.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || id.IsWellKnown(WellKnownSidType.LocalSystemSid);

    private static void CheckPath(FileSystemInfo item)
    {
        if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) { throw new IOException("助手位置不可使用链接。"); }
        FileSystemSecurity security = item is DirectoryInfo dir ? dir.GetAccessControl() : ((FileInfo)item).GetAccessControl();
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !TrustedOwner(owner))
        {
            throw new UnauthorizedAccessException("助手目录所有者不可信。");
        }
        const FileSystemRights change = FileSystemRights.Write | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership
            | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & change) != 0 &&
                !TrustedOwner((SecurityIdentifier)rule.IdentityReference))
            {
                throw new UnauthorizedAccessException("助手位置允许非管理员写入。");
            }
        }
    }

    private bool Match(byte[] image)
    {
        if (!File.Exists(executable)) { return false; }
        CheckPath(new DirectoryInfo(folder));
        var file = new FileInfo(executable);
        CheckPath(file);
        return file.Length == image.Length && image.AsSpan().SequenceEqual(File.ReadAllBytes(executable));
    }

    private void Install(dynamic root)
    {
        dynamic? existing = Registered(root);
        byte[] image = ExpectedImage();
        bool created = !Directory.Exists(folder);
        if (created)
        {
            var security = new DirectorySecurity();
            security.SetSecurityDescriptorSddlForm($"O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FRFX;;;{sid})");
            new DirectoryInfo(folder).Create(security);
        }
        CheckPath(new DirectoryInfo(folder));
        bool present = File.Exists(executable);
        if (!Match(image))
        {
            if (present && existing == null) { throw new IOException("同名助手文件已存在。"); }
            // 在受保护目录内创建新文件后原子替换，不继承用户安装路径的可写权限。
            string stage = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(image);
                    output.Flush(true);
                }
                CheckPath(new FileInfo(stage));
                File.Move(stage, executable, present);
            }
            finally { File.Delete(stage); }
        }
        if (existing != null)
        {
            existing.Enabled = true;
            return;
        }
        // TASK_CREATE | TASK_DONT_ADD_PRINCIPAL_ACE。普通用户只能读取和执行，修改、撤销需要管理员。
        string acl = $"O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;{sid})";
        try { root.RegisterTask(name, Definition, 2 | 16, sid, null, 3, acl); }
        catch
        {
            // RPC 失败也可能已注册成功。未确认任务不存在之前不能移除程序。
            if (Registered(root) != null) { return; }
            if (!present) { File.Delete(executable); }
            if (created) { Directory.Delete(folder); }
            throw;
        }
        if (Registered(root) == null) { throw new IOException("任务注册后未找到。"); }
    }

    private void Remove(dynamic root)
    {
        dynamic? task = Registered(root);
        if (Directory.Exists(folder)) { CheckPath(new DirectoryInfo(folder)); }
        if (File.Exists(executable))
        {
            CheckPath(new FileInfo(executable));
            if (task == null && !Match(ExpectedImage())) { throw new IOException(InvalidTask); }
        }
        if (task != null) { root.DeleteTask(name, 0); }
        if (File.Exists(executable)) { File.Delete(executable); }
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) { Directory.Delete(folder); }
    }

    internal static void Change(bool install)
    {
        var start = new ProcessStartInfo(AppIdentity.ExecutablePath)
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { Argument, install ? "install" : "remove", Environment.ProcessId.ToString() }
        };
        using var process = Process.Start(start) ?? throw new IOException("无法管理截图快捷键授权。");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new IOException(process.ExitCode == 2 ? "请使用当前登录用户的管理员权限。" :
                $"截图快捷键{(install ? "授权" : "撤销")}失败（{process.ExitCode:X8}），请检查任务计划程序和助手文件。");
        }
    }

    internal static int Manage(string[] args)
    {
        if (args is not [Argument, "install" or "remove", var value] || !int.TryParse(value, out int pid) ||
            pid <= 0 || !ElevatedScreenshotHotKey.IsAdministrator()) { return 1; }
        try
        {
            var target = new HotKeyTask();
            using var self = Process.GetCurrentProcess();
            using var owner = Process.GetProcessById(pid);
            if (owner.SessionId != self.SessionId || !string.Equals(owner.MainModule?.FileName, Environment.ProcessPath,
                StringComparison.OrdinalIgnoreCase) || !OpenProcessToken(owner.Handle, 8, out var token)) { return 2; }
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            {
                if (identity.User?.Value != target.sid) { return 2; }
            }
            if (args[1] == "install") { target.Install(Scheduler()); }
            else { target.Remove(Scheduler()); }
            return 0;
        }
        catch (Exception ex) { return ex.HResult; }
    }
}
