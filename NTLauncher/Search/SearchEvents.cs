using System.Diagnostics.Tracing;

namespace NTLauncher.Search;

// 只在诊断会话订阅时发送耗时。系统日志不落盘，事件不包含查询词、结果内容或路径。
[EventSource(Name = "Moying-FileSearch")]
internal sealed class SearchEvents : EventSource
{
    internal static readonly SearchEvents Log = new();

    [Event(1, Level = EventLevel.Informational)]
    public void Completed(long microseconds, int rows, int background, int native)
    {
        if (IsEnabled()) { WriteEvent(1, microseconds, rows, background, native); }
    }

    [Event(2, Level = EventLevel.Informational)]
    public void Ready(int loadMs, int reconcileMs, int drainMs, int saveMs, long rows)
    {
        if (IsEnabled()) { WriteEvent(2, loadMs, reconcileMs, drainMs, saveMs, rows); }
    }
}
