using System.ComponentModel;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using NTLauncher.Search;

namespace Moying.IndexService;

internal static class IndexBroker
{
    internal static NamedPipeServerStream Create(string name)
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        void Access(WellKnownSidType sid, PipeAccessRights rights, AccessControlType mode) =>
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid, null), rights, mode));
        Access(WellKnownSidType.NetworkSid, PipeAccessRights.FullControl, AccessControlType.Deny);
        Access(WellKnownSidType.LocalSystemSid, PipeAccessRights.FullControl, AccessControlType.Allow);
        Access(WellKnownSidType.InteractiveSid, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow);
        // 单个首实例在整个服务生命周期中保留，禁止同名管道替换监听端。
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 65536, security);
    }

    internal static async Task Serve(NamedPipeServerStream pipe, CancellationToken token)
    {
        using (pipe)
        {
            while (!token.IsCancellationRequested)
            {
                bool connected = false;
                bool releaseSnapshot = false;
                try
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    connected = true;
                    // 请求长度固定，只接受盘符、卷标识与日志游标，不接受用户文件路径、脚本或写盘操作。
                    var request = new byte[37];
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    await pipe.ReadExactlyAsync(request, timeout.Token).ConfigureAwait(false);
                    if (BitConverter.ToInt32(request) != IndexProtocol.Magic) { continue; }
                    if (request[4] == 0)
                    {
                        await pipe.WriteAsync(BitConverter.GetBytes(IndexProtocol.Magic), timeout.Token).ConfigureAwait(false);
                        await pipe.ReadAsync(request.AsMemory(0, 1), timeout.Token).ConfigureAwait(false);
                        continue;
                    }
                    timeout.CancelAfter(TimeSpan.FromMinutes(3));
                    using var disk = new NtfsDirectories((char)request[4], new Guid(request.AsSpan(5, 16)), timeout.Token);
                    var point = new JournalPoint(BitConverter.ToUInt64(request, 21), BitConverter.ToInt64(request, 29));
                    var update = disk.Read(point, callback => pipe.RunAsClient(() =>
                    {
                        using var user = WindowsIdentity.GetCurrent(true);
                        if (user == null || user.ImpersonationLevel < TokenImpersonationLevel.Impersonation)
                        {
                            throw new UnauthorizedAccessException();
                        }
                        callback();
                    }));
                    releaseSnapshot = update.Full && update.Folders.Length >= 50000;
                    using var data = new MemoryStream();
                    using var writer = new BinaryWriter(data, Encoding.UTF8, true);
                    IndexProtocol.Write(writer, update);
                    await pipe.WriteAsync(data.GetBuffer().AsMemory(0, (int)data.Length), timeout.Token).ConfigureAwait(false);
                    // 等待接收端确认已读完整响应，避免 Disconnect 丢弃尚未消费的管道缓冲区。
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    await pipe.ReadAsync(request.AsMemory(0, 1), timeout.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or Win32Exception or UnauthorizedAccessException
                    or OperationCanceledException or ArgumentException or InvalidOperationException or System.Security.SecurityException)
                {
                    // 挂载变化、权限不足、日志截断及断连仅使本次请求失败；客户端会按用户权限重新扫描。
                }
                finally
                {
                    if (connected) { pipe.Disconnect(); }
                    // 全卷枚举的目录树和序列化缓冲仅在本次请求有效。服务随后可能数天无分配，
                    // 在独立服务内主动归还大快照占用的页，普通增量请求不触发强制回收。
                    if (releaseSnapshot) { GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true); }
                }
            }
        }
    }
}
