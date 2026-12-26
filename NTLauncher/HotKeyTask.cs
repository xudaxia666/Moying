using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NTLauncher;

internal enum HotKeyGrant { Missing = 1, Ready = 2, Repair = 3, Unavailable = 4 }

// 开机启动项仍归 StartupRegistration。这里只管理当前用户的无触发器任务，不保存用户密码。
internal sealed partial class HotKeyTask
{
    internal const string Argument = "--manage-screenshot-hotkey";
    private const string Arguments = "--listen $(Arg0)";
    private readonly string sid, name, folder, executable;
    private const string InvalidTask = "同名任务与墨影不匹配，已停止操作。";
    private const string MissingGrant = "请在通用设置的「快捷键」中授权，普通截图仍可用。";

    internal HotKeyTask()
    {
        using var identity = WindowsIdentity.GetCurrent();
        sid = identity.User!.Value;
        name = "Moying.HotKey." + sid;
        string root = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!Path.IsPathFullyQualified(root) || !Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException("自动授权需使用 64 位墨影。");
        }
        folder = Path.Combine(root, name);
        executable = Path.Combine(folder, "HotKey.exe");
    }

    private static dynamic Scheduler()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        // 登录初期任务服务可能尚未就绪。仅重试连接，执行和修改请求不重复发送。
        for (int attempt = 0; ; attempt++)
        {
            try { service.Connect(); return service.GetFolder("\\"); }
            catch (COMException ex) when (attempt < 3 && (uint)ex.HResult is 0x800706BA or 0x80041315 or 0x80070426)
            {
                Thread.Sleep(500 << attempt);
            }
        }
    }

    private dynamic? Registered(dynamic root)
    {
        dynamic task;
        try { task = root.GetTask(name); }
        catch (Exception ex) when ((uint)ex.HResult == 0x80070002) { return null; }
        dynamic definition = task.Definition;
        dynamic actions = definition.Actions;
        dynamic principal = definition.Principal;
        if (actions.Count != 1 || definition.Triggers.Count != 0 || principal.RunLevel != 1 || principal.LogonType != 3)
        {
            throw new InvalidDataException(InvalidTask);
        }
        string user = principal.UserId;
        if (user != sid && new NTAccount(user).Translate(typeof(SecurityIdentifier)).Value != sid)
        {
            throw new InvalidDataException(InvalidTask);
        }
        dynamic action = actions[1];
        if (action.Type != 0 || !string.Equals((string)action.Path, executable, StringComparison.OrdinalIgnoreCase) ||
            action.Arguments != Arguments || !string.IsNullOrEmpty((string?)action.WorkingDirectory))
        {
            throw new InvalidDataException(InvalidTask);
        }
        return task;
    }

    private string Definition => $"""
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo><Description>墨影截图快捷键助手，仅随当前用户的墨影按需运行。</Description></RegistrationInfo>
          <Principals><Principal id="User"><UserId>{sid}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
          <Settings>
            <MultipleInstancesPolicy>Parallel</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <AllowStartOnDemand>true</AllowStartOnDemand>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
          </Settings>
          <Actions Context="User"><Exec><Command>{SecurityElement.Escape(executable)}</Command><Arguments>{Arguments}</Arguments></Exec></Actions>
        </Task>
        """;

    internal static HotKeyGrant Inspect()
    {
        try
        {
            var target = new HotKeyTask();
            dynamic? task = target.Registered(Scheduler());
            if (task is null && !File.Exists(target.executable)) { return HotKeyGrant.Missing; }
            return task is not null && (bool)task.Enabled && target.Match(ExpectedImage()) ? HotKeyGrant.Ready : HotKeyGrant.Repair;
        }
        catch { return HotKeyGrant.Unavailable; }
    }

    internal void Run(string pipe)
    {
        if (!Guid.TryParseExact(pipe, "N", out _) || !Match(ExpectedImage())) { throw new IOException(MissingGrant); }
        dynamic? task = Registered(Scheduler());
        if (task is null || !(bool)task.Enabled) { throw new IOException(MissingGrant); }
        task.Run(pipe);
    }

    // 普通进程只申请查询映像和等待退出，不能依赖对管理员进程的完整访问权。
    internal SafeProcessHandle Verify(int pid)
    {
        var handle = OpenProcess(0x1000 | 0x100000, false, pid);
        var path = new StringBuilder(32768);
        int length = path.Capacity;
        if (handle.IsInvalid || !QueryFullProcessImageName(handle, 0, path, ref length) ||
            !string.Equals(path.ToString(), executable, StringComparison.OrdinalIgnoreCase) ||
            !ProcessIdToSessionId(pid, out int session) || !ProcessIdToSessionId(Environment.ProcessId, out int current) ||
            session != current)
        {
            handle.Dispose();
            throw new UnauthorizedAccessException("截图快捷键助手身份校验失败。");
        }
        return handle;
    }

    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(IntPtr process, int access, out SafeAccessTokenHandle token);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(
        SafeProcessHandle process, int flags, StringBuilder path, ref int length);
    [DllImport("kernel32.dll")] private static extern bool ProcessIdToSessionId(int id, out int session);
}
