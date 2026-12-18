using System.Diagnostics;
using System.Security.Principal;
using System.ServiceProcess;
using NTLauncher.Search;
using Microsoft.Win32;

namespace Moying.IndexService;

// 仅由 Test-NtfsService.ps1 复制到独立的临时构建。生产服务不接受测试入口或自定义服务名称。
internal static class Probe
{
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),IndexProtocol.Service);
    private static readonly string Binary = Path.Combine(Root,"A","Moying.IndexService.exe");
    private static bool Admin => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    private static bool Installed()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + IndexProtocol.Service);
        return key != null;
    }
    private static int RunProtected(string arg)
    {
        using var p=Process.Start(new ProcessStartInfo(Binary,arg){UseShellExecute=false,CreateNoWindow=true})!;
        p.WaitForExit();
        return p.ExitCode;
    }
    private static int Host(int clientPid)
    {
        if (!Admin || Directory.Exists(Root) || Installed()) { return 10; }
        using var client = Process.GetProcessById(clientPid);
        if (!string.Equals(client.MainModule?.FileName,Environment.ProcessPath,StringComparison.OrdinalIgnoreCase)) { return 11; }
        var dest = Directory.CreateDirectory(Path.Combine(Root,"A"));
        int code=0;
        try
        {
            foreach (string f in Directory.GetFiles(AppContext.BaseDirectory))
            {
                if (Path.GetExtension(f) is ".dll" or ".exe" or ".json") { File.Copy(f,Path.Combine(dest.FullName,Path.GetFileName(f))); }
            }
            if (RunProtected("--install")!=0) { return 12; }
            // 客户端即使中断，独立的管理进程也会主动回收系统服务。
            for (int n=0;n<2400 && !client.HasExited;n++)
            {
                if (File.Exists(Path.Combine(AppContext.BaseDirectory,"finished"))) {break;}
                Thread.Sleep(125);
            }
        }
        finally
        {
            if (Installed() && RunProtected("--remove")!=0) { code=13; }
            if (!Installed())
            {
                if (!Path.GetFileName(Root).Equals(IndexProtocol.Service) || (File.GetAttributes(Root)&FileAttributes.ReparsePoint)!=0)
                { throw new IOException(); }
                for(int n=0;n<20;n++)
                {
                    try {Directory.Delete(Root,true);break;}
                    catch(IOException) {Thread.Sleep(150);}
                    catch(UnauthorizedAccessException) {Thread.Sleep(150);}
                }
                if (Directory.Exists(Root)) {code=14;}
            }
        }
        return code;
    }

    public static int Main(string[] args)
    {
        if (!IndexProtocol.Service.StartsWith("MoyingTest",StringComparison.Ordinal) || !Guid.TryParseExact(IndexProtocol.Service[10..],"N",out _))
        {return 20;}
        if (args is ["--host",string pid]) {return Host(int.Parse(pid));}
        if (args is not ["--probe"]) {return IndexService.Main(args);}
        if (Admin || Installed() || Directory.Exists(Root)) {return 21;}
        var check=Directory.CreateTempSubdirectory("MoyingNtfs-").FullName;
        var path=Path.Combine(check,"sample.txt");
        File.WriteAllText(path,"initial");
        int status=0;
        try
        {
            var volume=SearchVolume.Connected().Single(v=>v.Root==Path.GetPathRoot(check));
            Console.WriteLine("NTFS fixture " + volume.Root + " component " + IndexProtocol.Service);
            using var host=Process.Start(new ProcessStartInfo(Environment.ProcessPath!,"--host "+Environment.ProcessId)
                {Verb="runas",UseShellExecute=true,WindowStyle=ProcessWindowStyle.Hidden})!;
            try
            {
                for(int i=0;i<450 && !IndexClient.Running && !host.HasExited;i++) {Thread.Sleep(100);}
                if(!IndexClient.Running) {throw new IOException("服务未就绪");}
                Thread.Sleep(400);
                using var until = new CancellationTokenSource(TimeSpan.FromSeconds(175));
                var timer=Stopwatch.StartNew();
                var first=IndexClient.Fetch(volume,default,until.Token);
                if(!first.Full || !first.Folders.Contains(check,StringComparer.OrdinalIgnoreCase)) {throw new Exception("目录未收录");}
                Console.WriteLine("PASS MFT found own test folder in "+timer.ElapsedMilliseconds+" ms");
                File.AppendAllText(path,"changed");
                File.Move(path,Path.Combine(check,"renamed.txt"));
                timer.Restart();
                var update=IndexClient.Fetch(volume,first.Point,until.Token);
                if(!update.Folders.Contains(check,StringComparer.OrdinalIgnoreCase)) {throw new Exception("未返回已变化目录");}
                Console.WriteLine("PASS after rename full="+update.Full+" ms="+timer.ElapsedMilliseconds);
                File.Delete(Path.Combine(check,"renamed.txt"));
                timer.Restart();
                var next=IndexClient.Fetch(volume,update.Point,until.Token);
                if(!next.Folders.Contains(check,StringComparer.OrdinalIgnoreCase)) {throw new Exception("未返回删除所在目录");}
                Console.WriteLine("PASS after delete full="+next.Full+" ms="+timer.ElapsedMilliseconds);
                if (update.Full && next.Full) {status=22;}
            }
            finally
            {
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"finished"),"ok");
                if(!host.WaitForExit(65000) || host.ExitCode!=0 || Installed() || Directory.Exists(Root))
                {throw new IOException("Host cleanup / setup failed: "+(host.HasExited?host.ExitCode:-1));}
                Console.WriteLine("PASS temporary service and protected folder removed");
            }
        }
        catch(Exception e) { Console.WriteLine(e.GetBaseException());status=23;}
        finally
        {
            if (Directory.GetParent(check)!.FullName==Path.TrimEndingDirectorySeparator(Path.GetTempPath()) && Path.GetFileName(check).StartsWith("MoyingNtfs-"))
            {Directory.Delete(check,true);}
        }
        return status;
    }
}
