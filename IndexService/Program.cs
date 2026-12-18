using System.ServiceProcess;
using NTLauncher.Search;

namespace Moying.IndexService;

internal sealed class IndexService : ServiceBase
{
    private readonly CancellationTokenSource stopped = new();
    private Task? server;
    public IndexService()
    {
        ServiceName = IndexProtocol.Service;
        AutoLog = false;
        CanShutdown = true;
    }

    public static int Main(string[] args)
    {
        if (args.Length != 0) { return ServiceSetup.Execute(args); }
        Run(new IndexService());
        return 0;
    }

    protected override void OnStart(string[] args)
    {
        server = IndexBroker.Serve(IndexBroker.Create(IndexProtocol.Pipe), stopped.Token);
    }

    protected override void OnStop()
    {
        stopped.Cancel();
        server?.Wait(TimeSpan.FromSeconds(10));
    }
    protected override void OnShutdown() => OnStop();
}
