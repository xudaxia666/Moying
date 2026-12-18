using Microsoft.Win32;
using NTLauncher.Search;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.ServiceProcess;

namespace Moying.IndexService;

internal static class ServiceSetup
{
    private const string Key = @"SYSTEM\CurrentControlSet\Services\" + IndexProtocol.Service;

    // 安装器在 Program Files 下交替写两个版本。拒绝接管同名的第三方服务，也不接受命令行传入的路径。
    public static int Execute(string[] args)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) { return 5; }
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MoyingIndex");
        string[] allowed = new[] { "A", "B" }.Select(dir => Path.Combine(root, dir, "Moying.IndexService.exe")).ToArray();
        string current = Environment.ProcessPath!;
        if (!allowed.Contains(current, StringComparer.OrdinalIgnoreCase)) { return 5; }
        try
        {
            string? previous;
            using (var key = Registry.LocalMachine.OpenSubKey(Key))
            {
                previous = key?.GetValue("ImagePath") as string;
                if (key != null && (previous == null || !allowed.Any(p => Quote(p).Equals(previous, StringComparison.OrdinalIgnoreCase))))
                {
                    return 5;
                }
            }
            if (args is ["--remove"])
            {
                if (previous != null)
                {
                    Stop();
                    Delete();
                }
                return 0;
            }
            if (args is not ["--install"]) { return 87; }
            if (previous != null) { Stop(); }
            bool created = false;
            try
            {
                if (previous == null)
                {
                    Change("create", IndexProtocol.Service, "binPath=", Quote(current), "start=", "auto", "DisplayName=", "墨影 NTFS 快速索引");
                    created = true;
                }
                else { Change("config", IndexProtocol.Service, "binPath=", Quote(current)); }
                Start();
                // SCM 的 Running 只代表启动完成，确认管道协议可用才让安装器切换卸载入口。
                using var pipe = new NamedPipeClientStream(".", IndexProtocol.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Identification);
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                pipe.Connect(5000);
                var probe = new byte[37];
                BitConverter.TryWriteBytes(probe.AsSpan(), IndexProtocol.Magic);
                pipe.WriteAsync(probe.AsMemory(), cancel.Token).AsTask().GetAwaiter().GetResult();
                byte[] answer = new byte[4];
                pipe.ReadExactlyAsync(answer.AsMemory(), cancel.Token).AsTask().GetAwaiter().GetResult();
                if (BitConverter.ToInt32(answer) != IndexProtocol.Magic) { throw new InvalidDataException(); }
                pipe.WriteByte(1);
                return 0;
            }
            catch
            {
                if (created) { Stop(); Delete(); }
                else if (previous != null)
                {
                    Stop();
                    Change("config", IndexProtocol.Service, "binPath=", previous);
                    Start();
                }
                throw;
            }
        }
        catch (Exception e) { Console.Error.WriteLine(e.GetBaseException().Message); return 1; }
    }

    private static string Quote(string path) => "\"" + path + "\"";

    private static void Change(params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var value in arguments) { info.ArgumentList.Add(value); }
        using var p = Process.Start(info)!;
        p.WaitForExit();
        if (p.ExitCode != 0) { throw new Win32Exception(p.ExitCode); }
    }
    private static void Start()
    {
        using var control = new ServiceController(IndexProtocol.Service);
        control.Start();
        control.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(25));
    }
    private static void Stop()
    {
        using var control = new ServiceController(IndexProtocol.Service);
        if (control.Status == ServiceControllerStatus.Stopped) { return; }
        if (control.Status != ServiceControllerStatus.StopPending) { control.Stop(false); }
        control.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(25));
    }
    private static void Delete()
    {
        Change("delete", IndexProtocol.Service);
        for (int i = 0; i < 80; i++)
        {
            using var key = Registry.LocalMachine.OpenSubKey(Key);
            if (key == null) { return; }
            Thread.Sleep(100);
        }
        throw new IOException("服务仍在等待删除，请稍后重试卸载。");
    }
}
