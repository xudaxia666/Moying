using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NTLauncher.Search;

// 仅放可安全展示的固定原因，底层异常里的目录或管道信息不写入日志。
internal sealed class IndexServiceException(string reason) : IOException(reason);

internal static class IndexClient
{
    private static readonly SemaphoreSlim Connection = new(1);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint OpenSCManager(string? machine, string? db, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint OpenService(nint manager, string service, uint access);
    [DllImport("advapi32.dll")]
    private static extern bool QueryServiceStatusEx(nint service, int type, [Out] uint[] status, int size, out int need);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(nint handle);

    private static uint ServicePid()
    {
        nint manager = OpenSCManager(null, null, 1);
        if (manager == 0) { return 0; }
        try
        {
            nint service = OpenService(manager, IndexProtocol.Service, 4);
            if (service == 0) { return 0; }
            try
            {
                var data = new uint[9];
                return QueryServiceStatusEx(service, 0, data, data.Length * 4, out _) && data[1] == 4 ? data[7] : 0;
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    public static bool Running => ServicePid() != 0;

    public static async Task Install()
    {
        string setup = Path.Combine(AppContext.BaseDirectory, "Moying.IndexSetup.exe");
        if (!File.Exists(setup)) { throw new FileNotFoundException("此构建未包含快速索引组件，请使用完整安装包。"); }
        // 安装器位于当前用户目录。校验随主程序编译的摘要，并在运行结束前拒绝替换文件。
        string? expected = typeof(IndexClient).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(a => a.Key == "IndexSetupSha256")?.Value;
        using var source = new FileStream(setup, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (string.IsNullOrEmpty(expected) || Convert.ToHexString(await SHA256.HashDataAsync(source)) != expected)
        {
            throw new InvalidDataException("快速索引组件与当前版本不匹配，请重新安装墨影。");
        }
        // 仅在用户主动保存勾选后请求安装，日常查询和后台恢复不调用提权入口。
        using var process = Process.Start(new ProcessStartInfo(setup) { UseShellExecute = true, Verb = "runas" })
            ?? throw new IOException("未能启动快速索引安装程序");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0 || !Running) { throw new IOException("服务尚未就绪，可重试安装或继续普通搜索。"); }
    }

    internal static DirectoryUpdate Fetch(SearchVolume volume, JournalPoint previous, CancellationToken token)
    {
        Connection.Wait(token);
        try
        {
            uint pid = ServicePid();
            if (pid == 0) { throw new IndexServiceException("快速索引服务未运行或无法查询"); }
            using var pipe = new NamedPipeClientStream(".", IndexProtocol.Pipe, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            using var cancel = timeout.Token.Register(pipe.Dispose);
            try
            {
                pipe.Connect(5000);
                // 在发送任何字节前核实对端属于 SCM 管理的服务，拒绝同名冒充的管道。
                if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server != pid || pid != ServicePid())
                {
                    throw new IndexServiceException("服务进程校验失败");
                }
                return Exchange(pipe, volume, previous);
            }
            catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
            catch (Exception) when (timeout.IsCancellationRequested) { throw new IndexServiceException("服务响应超时"); }
        }
        finally { Connection.Release(); }
    }

    internal static DirectoryUpdate Exchange(Stream pipe, SearchVolume volume, JournalPoint previous)
    {
        // 请求在内存中编码后一次发送。不能让 BinaryWriter 在响应流关闭后再向同一管道 Flush。
        using var request = new MemoryStream(37);
        using (var writer = new BinaryWriter(request, Encoding.UTF8, true))
        {
            writer.Write(IndexProtocol.Magic);
            writer.Write((byte)volume.Root[0]);
            writer.Write(Guid.Parse(volume.Id).ToByteArray());
            writer.Write(previous.Id);
            writer.Write(previous.Next);
        }
        pipe.Write(request.GetBuffer(), 0, (int)request.Length);
        using var buffer = new BufferedStream(pipe, 65536);
        using var reader = new BinaryReader(buffer);
        var result = IndexProtocol.Read(reader, volume.Root);
        pipe.WriteByte(1);
        return result;
    }
}
