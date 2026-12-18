using System.Diagnostics;
using NTLauncher;
using NTLauncher.Search;
using ScreenRecorderLib;

internal static partial class Program
{
    // 仅限测试进程新建的窗口，始终禁用音频、鼠标和桌面采集。短片仅放临时目录供验证。
    private static void RecordTestWindow(string work)
    {
        using var target = new Form { Text = "墨影 · 索引并发测试", Size = new Size(640, 360), ShowInTaskbar = false };
        using var label = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Font = UiFonts.For(UiFontSize.ExtraLarge).Reading };
        target.Controls.Add(label);
        target.Show();
        Application.DoEvents();
        var selected = new CaptureTarget(TargetKind.Window, "", target.Bounds, target.Handle, Environment.ProcessId, target.Text);
        var prefs = new LauncherSettings { Speaker = false, Mic = false, Pointer = false, Clicks = false, Folder = work, WindowFrameRate = WindowFrameRateMode.Fixed };
        using var toolbar = new RecordingForm(selected, () => prefs, (_, _) => { }, () => { }, () => { });
        var options = (RecorderOptions)typeof(RecordingForm).GetMethod("BuildOptions", Hidden)!.Invoke(toolbar, [prefs])!;
        Check(options.SourceOptions.RecordingSources.Single() is WindowRecordingSource && options.AudioOptions.IsAudioEnabled == false,
            "仅临时测试窗口，音源关闭");
        string output = Path.Combine(work, "only-test-window.mp4");
        var exit = new TaskCompletionSource<string?>();
        using var recorder = Recorder.CreateRecorder(options);
        recorder.OnRecordingFailed += (_, e) => exit.TrySetResult(e.Error);
        recorder.OnRecordingComplete += (_, _) => exit.TrySetResult(null);
        string root = Path.Combine(work, "files");
        Directory.CreateDirectory(root);
        using var index = new SearchIndex(new SearchStorage(Path.Combine(work, "cache")), new(), new SearchVolume(root, "media", false, false));
        recorder.Record(output);
        var watch = Stopwatch.StartNew();
        index.Start();
        var writer = Task.Run(() =>
        {
            for (int i = 0; i < 600; i++)
            {
                File.WriteAllText(Path.Combine(root, $"sample-{i}.txt"), "local");
                Thread.Sleep(2);
            }
        });
        int n = 0, frames = 0;
        while (watch.ElapsedMilliseconds < 3200 && !exit.Task.IsCompleted)
        {
            label.Text = "墨影    " + (++n).ToString("D3") + "     索引条目 " + index.Count;
            Application.DoEvents();
            if (n % 10 == 0)
            {
                using var sample = new Bitmap(target.Width, target.Height);
                target.DrawToBitmap(sample, target.ClientRectangle);
                using var check = new MemoryStream();
                sample.Save(check, System.Drawing.Imaging.ImageFormat.Png);
                frames++;
            }
            Thread.Sleep(22);
        }
        recorder.Stop();
        Until(() => exit.Task.IsCompleted, "等待录屏封装", 15000);
        if (exit.Task.Result is string failure) { throw new IOException(failure); }
        writer.GetAwaiter().GetResult();
        Until(() => index.Count == 600, "并发索引遗漏");
        Console.WriteLine($"window={frames} PNG samples, files={index.Count}, MP4={new FileInfo(output).Length}");
        var inspect = new ProcessStartInfo("ffprobe.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "-v", "error", "-show_entries", "stream=codec_name,nb_frames,duration", "-of", "csv", output })
        {
            inspect.ArgumentList.Add(arg);
        }
        using var probe = Process.Start(inspect)!;
        string stdout = probe.StandardOutput.ReadToEnd();
        probe.WaitForExit();
        Console.WriteLine(stdout.Trim());
        Check(probe.ExitCode == 0 && stdout.Contains("h264") && !stdout.Contains("aac"), "并发索引时纯测试窗口生成可读 H.264 视频");
    }
}
