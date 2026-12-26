using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace NTLauncher;

internal enum HotKeyRequest { Session = 1, Restore = 2, Authorize = 3 }

// 提权范围限定为本次运行中的一个截图键。辅助进程不加载配置、托盘、截图和录屏界面。
internal sealed class ElevatedScreenshotHotKey : IDisposable
{
    internal const string Argument = "--screenshot-hotkey";
    private enum Signal : byte { Ready = 1, Register = 2, Pressed = 3 }
    private readonly NamedPipeServerStream pipe;
    private readonly Process? process;
    private readonly SafeProcessHandle? scheduled;
    public Shortcut Key { get; }
    internal bool IsScheduled => scheduled != null;

    private ElevatedScreenshotHotKey(Shortcut key, NamedPipeServerStream pipe, Process? process, SafeProcessHandle? scheduled)
    {
        Key = key;
        this.pipe = pipe;
        this.process = process;
        this.scheduled = scheduled;
    }

    internal static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static NamedPipeServerStream CreatePipe(string name)
    {
        // CurrentUserOnly 还会比较提升级别。这里按当前用户 SID 授权，再分别核对对端进程。
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl,
            System.Security.AccessControl.AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
    }

    internal static Task<ElevatedScreenshotHotKey> StartAsync(Shortcut key, HotKeyRequest request)
    {
        string name = Guid.NewGuid().ToString("N");
        if (request == HotKeyRequest.Session)
        {
            return ConnectAsync(key, name, CreateStartInfo(key, name));
        }
        return Task.Run(async () =>
        {
            // 恢复路径永远不调用 runas，哪怕配置沿用自旧版本，或任务、签名已经失效。
            if (request == HotKeyRequest.Authorize && HotKeyTask.Inspect() != HotKeyGrant.Ready)
            {
                HotKeyTask.Change(true);
            }
            return await ConnectAsync(key, name, null).ConfigureAwait(false);
        });
    }

    internal static ProcessStartInfo CreateStartInfo(Shortcut key, string name)
    {
        // Shell 直接启动本程序的 WinExe 辅助入口，不经命令行解释器。授权始终由 Windows 处理。
        return new ProcessStartInfo(AppIdentity.ExecutablePath)
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory,
            // 只隐藏后台热键进程的窗口。是否弹出提权确认由 Windows 的 UAC 策略决定。
            WindowStyle = ProcessWindowStyle.Hidden,
            ArgumentList = { Argument, name, key.ToString() }
        };
    }

    private static async Task<ElevatedScreenshotHotKey> ConnectAsync(Shortcut key, string name, ProcessStartInfo? start)
    {
        var pipe = CreatePipe(name);
        Process? process = null;
        SafeProcessHandle? scheduled = null;
        try
        {
            // 用户确认 UAC 前不计时、不释放原快捷键。取消或异常时主进程仍可响应普通窗口。
            HotKeyTask? task = null;
            if (start == null)
            {
                task = new HotKeyTask();
                task.Run(name);
            }
            else
            {
                process = await Task.Run(() => Process.Start(start)).ConfigureAwait(false)
                    ?? throw new IOException("无法启动截图快捷键辅助进程。");
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid) || (process != null && pid != process.Id))
            {
                throw new IOException("截图快捷键辅助进程身份不符。");
            }
            scheduled = task?.Verify(pid);
            var ready = new byte[1];
            if (await pipe.ReadAsync(ready, timeout.Token).ConfigureAwait(false) != 1 || ready[0] != (byte)Signal.Ready)
            {
                throw new IOException("截图快捷键辅助进程未就绪。");
            }
            return new ElevatedScreenshotHotKey(key, pipe, process, scheduled);
        }
        catch
        {
            pipe.Dispose();
            process?.Dispose();
            scheduled?.Dispose();
            throw;
        }
    }

    internal void Register()
    {
        // 仅在普通注册释放后通知对端接手，等到 Windows 确认成功才勾选菜单。
        // 临时助手已从启动参数读取键值，计划任务只从认证过的管道接收一次固定长度的按键描述。
        if (scheduled == null) { pipe.WriteByte((byte)Signal.Register); }
        else { pipe.Write([(byte)Signal.Register, (byte)Key.Modifiers, (byte)Key.Key]); }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var reply = new byte[sizeof(int)];
        pipe.ReadExactlyAsync(reply, timeout.Token).AsTask().GetAwaiter().GetResult();
        int error = BitConverter.ToInt32(reply);
        if (error != 0)
        {
            throw new InvalidOperationException($"截图：{Key} 无法注册（Windows {error}）");
        }
    }

    internal async Task<bool> WaitForPressAsync()
    {
        var signal = new byte[1];
        try
        {
            return await pipe.ReadAsync(signal) == 1 && signal[0] == (byte)Signal.Pressed;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        // 断开只结束本次助手。等 Windows 释放注册后，普通进程才可重新占用同一个键。
        pipe.Dispose();
        process?.WaitForExit(2000);
        process?.Dispose();
        if (scheduled != null)
        {
            WaitForSingleObject(scheduled, 2000);
            scheduled.Dispose();
        }
    }

    internal static int RunWorker(string[] args)
    {
        if (args is not [Argument, var name, var text] || !Guid.TryParseExact(name, "N", out _) ||
            !Shortcut.TryParse(text, out var key) || key.Empty || !IsAdministrator())
        {
            return 1;
        }
        try
        {
            Serve(name, key);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException
            or ArgumentException or Win32Exception or InvalidOperationException)
        {
            // 主程序已退出、身份不符或握手失败都应直接结束，不能退回到管理员托盘模式。
            return 1;
        }
    }

    private static void Serve(string name, Shortcut key)
    {
        // 高权限端只连接本机同一会话的同一程序，不允许管道服务端模拟管理员身份。
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Anonymous);
        client.Connect(5000);
        if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out int pid))
        {
            throw new IOException();
        }
        using var owner = Process.GetProcessById(pid);
        using var self = Process.GetCurrentProcess();
        if (owner.SessionId != self.SessionId || !string.Equals(owner.MainModule?.FileName,
            Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException();
        }
        using var receiver = new Receiver(client, pid);
        var handle = receiver.Handle;
        client.WriteByte((byte)Signal.Ready);
        // 主窗口在授权期间关闭、失去响应或已更换快捷键时，不让尚未接手的辅助进程一直等待。
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            var request = new byte[1];
            if (client.ReadAsync(request, timeout.Token).AsTask().GetAwaiter().GetResult() != 1 ||
                request[0] != (byte)Signal.Register)
            {
                return;
            }
        }
        if (!HotKey.RegisterHotKey(handle, Receiver.Id, key.Modifiers | KeyModifiers.NoRepeat, key.Key))
        {
            client.Write(BitConverter.GetBytes(Marshal.GetLastWin32Error()));
            return;
        }
        try
        {
            client.Write(BitConverter.GetBytes(0));
            receiver.BeginInvoke(receiver.ExitOnDisconnect);
            Application.Run();
        }
        finally { HotKey.UnregisterHotKey(handle, Receiver.Id); }
    }

    private sealed class Receiver(NamedPipeClientStream client, int owner) : Control
    {
        internal const int Id = 1;

        public async void ExitOnDisconnect()
        {
            // 注册后管道只接受关闭，主进程异常消失也会读到 EOF，不留常驻的管理员进程。
            try { _ = await client.ReadAsync(new byte[1]); }
            catch (IOException) { }
            Application.ExitThread();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == HotKey.WM_HOTKEY && m.WParam == Id)
            {
                // 只有用户触发快捷键时才将前台激活权交给原进程，以便 Esc 等操作落在选区。
                AllowSetForegroundWindow(owner);
                try { client.WriteByte((byte)Signal.Pressed); }
                catch (IOException) { Application.ExitThread(); }
                return;
            }
            base.WndProc(ref m);
        }
    }

    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle process, int timeout);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int id);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int id);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
}
