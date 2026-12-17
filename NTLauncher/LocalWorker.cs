using System.Diagnostics;
using System.Text;

namespace NTLauncher;

// 一次请求独占一条管道。并发 OCR 可各自执行，空闲时每种服务最多保留一个进程。
internal sealed class LocalWorker(TimeSpan timeout, TimeSpan idleTime, string timeoutMessage, string failureMessage, bool reportError)
{
    private sealed class Session(Process process, bool reportError)
    {
        internal Process Process { get; } = process;
        internal Task<string> Error { get; } = DrainErrorAsync(process, reportError);

        private static async Task<string> DrainErrorAsync(Process process, bool reportError)
        {
            // 仅 OCR 需要把系统语言包的错误带回界面。原生推理日志不进入内存缓存。
            if (reportError) { return await process.StandardError.ReadToEndAsync().ConfigureAwait(false); }
            await process.StandardError.BaseStream.CopyToAsync(Stream.Null).ConfigureAwait(false);
            return "";
        }

        internal void Stop()
        {
            try { if (!Process.HasExited) { Process.Kill(); } }
            catch (InvalidOperationException) when (Process.HasExited) { }
        }

        internal void Close()
        {
            // 空闲子进程在下一次读取时遇到 EOF，自行释放 OCR 或翻译模型，父进程退出时同理。
            try { Process.StandardInput.Close(); }
            catch (IOException) { }
            Process.Dispose();
        }
    }

    private sealed record Idle(string Key, Session Session)
    {
        internal System.Threading.Timer? Expiry;
    }

    private Idle? idle;

    private Session Take(string key, Func<ProcessStartInfo> create)
    {
        var previous = Interlocked.Exchange(ref idle, null);
        if (previous != null)
        {
            previous.Expiry?.Dispose();
            if (previous.Key == key && !previous.Session.Process.HasExited) { return previous.Session; }
            previous.Session.Close();
        }
        var start = create();
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.StandardInputEncoding = new UTF8Encoding(false);
        start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
        return new Session(Process.Start(start) ?? throw new InvalidOperationException(failureMessage), reportError);
    }

    private void Return(string key, Session session)
    {
        var entry = new Idle(key, session);
        // 每次归还都有独立标识。已入队的旧计时器不能关闭被下一次请求借走的进程。
        entry.Expiry = new System.Threading.Timer(_ =>
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref idle, null, entry), entry))
            {
                entry.Expiry?.Dispose();
                session.Close();
            }
        }, null, idleTime, Timeout.InfiniteTimeSpan);
        var previous = Interlocked.Exchange(ref idle, entry);
        previous?.Expiry?.Dispose();
        previous?.Session.Close();
    }

    internal async Task<T> RunAsync<T>(string key, Func<ProcessStartInfo> create, ReadOnlyMemory<byte> payload,
        Func<string, T> parse, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = Take(key, create);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        bool success = false;
        try
        {
            T result;
            // 匿名管道写入也会阻塞。取消或超时只终止本次独占的进程，解除注册后才可归还。
            using (deadline.Token.Register(session.Stop))
            {
                var process = session.Process;
                var input = process.StandardInput.BaseStream;
                try
                {
                    // Windows 小端 Int32 字节长度 + 二进制内容。响应为单行 JSON，换行和引号由 JSON 转义。
                    await input.WriteAsync(BitConverter.GetBytes(payload.Length), deadline.Token).ConfigureAwait(false);
                    await input.WriteAsync(payload, deadline.Token).ConfigureAwait(false);
                    await input.FlushAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // 初始化失败时子进程可能先关输入管道，继续获取它的具体错误。
                }
                var response = await process.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false);
                if (response == null)
                {
                    var detail = (await session.Error.WaitAsync(deadline.Token).ConfigureAwait(false)).Trim();
                    throw new InvalidOperationException(reportError && detail.Length > 0 ? detail : failureMessage);
                }
                result = parse(response);
            }
            deadline.Token.ThrowIfCancellationRequested();
            success = true;
            return result;
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new TimeoutException(timeoutMessage);
        }
        finally
        {
            if (success) { Return(key, session); }
            else
            {
                // 失败后丢弃整条通道，避免未读完的旧响应进入下一份截图。
                session.Stop();
                session.Close();
            }
        }
    }
}
