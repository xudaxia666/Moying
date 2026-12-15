using System.Diagnostics;
using System.Collections.Specialized;
using System.Runtime.InteropServices;
using ScreenRecorderLib;

namespace NTLauncher;

internal sealed class RecordingForm : Form
{
    private enum Phase
    {
        Ready = 0, Starting = 1, Recording = 2, Paused = 3, Saving = 4, Exporting = 5
    }
    private readonly Func<LauncherSettings> read;
    private readonly Action<LauncherSettings, LauncherSettings> save;
    private readonly Action general;
    private readonly Action pick;
    private readonly FlowLayoutPanel bar = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, Padding = new Padding(5) };
    private readonly ToolTip tips = new() { ShowAlways = true };
    private readonly Label grip = new() { Text = "⠿", AutoSize = true, ForeColor = Color.Silver, Cursor = Cursors.SizeAll, Anchor = AnchorStyles.Left, Margin = new Padding(3, 0, 2, 0) };
    private readonly Label status = new() { Text = "00:00:00", AutoSize = true, ForeColor = Color.White, Anchor = AnchorStyles.Left, Margin = new Padding(8, 0, 7, 0) };
    private readonly Button range, sound, mic, more, primary, pause, inkMenu, close, copyVideo, play, gif, folder, again;
    private readonly System.Windows.Forms.Timer clock = new() { Interval = 250 };
    private readonly Stopwatch elapsed = new();
    private Point? dragOffset;
    private Recorder? recorder;
    private CaptureTarget target;
    private RecordingInk? ink;
    private SelectionFrame? frame;
    private Phase phase;
    private bool finished;
    private bool guiExcluded;
    private string? partialFile, finalFile, lastVideo;
    public bool Busy => phase != Phase.Ready;
    public event Action<string>? RecordingStatusChanged;
    public string? LastVideo => lastVideo;
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);

    public RecordingForm(CaptureTarget selected, Func<LauncherSettings> readSettings, Action<LauncherSettings, LauncherSettings> saveSettings, Action showSettings, Action reselect)
    {
        target = selected;
        read = readSettings;
        save = saveSettings;
        general = showSettings;
        pick = reselect;
        Text = AppIdentity.Caption("录屏工具条");
        AccessibleName = Text;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        Font = UiFonts.For(read().UiFontSize).Compact;
        BackColor = CaptureStyle.Hud;
        TopMost = true;
        ShowInTaskbar = false;
        KeyPreview = true;
        range = Tool("范围", "选择录制范围", RangeMenu, ToolGlyph.Area);
        sound = Tool("系统声", "系统声音", () => Toggle(p => p with { Speaker = !p.Speaker }), ToolGlyph.Sound);
        mic = Tool("麦克风", "麦克风", () => Toggle(p => p with { Mic = !p.Mic }), ToolGlyph.Mic);
        more = Tool("", "更多录制设置", OptionsMenu, ToolGlyph.Options);
        primary = Tool("开始录制", "开始录制", RecordShortcut, ToolGlyph.Record);
        pause = Tool("暂停", "暂停或继续", PauseOrResume, ToolGlyph.Pause);
        inkMenu = Tool("标注 ▾", "屏幕标注", InkMenu, ToolGlyph.Pen);
        close = Tool("", "关闭工具条", Close, ToolGlyph.Close);
        copyVideo = Tool("复制视频", "复制视频文件", CopyVideo, ToolGlyph.Copy);
        copyVideo.BackColor = CaptureStyle.Blue;
        tips.SetToolTip(copyVideo, "复制 MP4 文件 · Ctrl+C");
        play = Tool("播放", "播放刚录制的视频", () => OpenItem(lastVideo), ToolGlyph.Play);
        gif = Tool("导出 GIF", "导出 GIF", async () => await ExportGifAsync());
        folder = Tool("文件夹", "打开保存目录", () => OpenItem(lastVideo == null ? read().Folder : Path.GetDirectoryName(lastVideo)));
        again = Tool("再录一次", "重新选择录制范围", () => pick());
        Controls.Add(bar);
        bar.Controls.AddRange(new Control[] { grip, status, range, sound, mic, more, pause, inkMenu, primary, copyVideo, play, gif, folder, again, close });
        tips.SetToolTip(grip, "拖动工具条");
        grip.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) { var p = Control.MousePosition; dragOffset = new Point(p.X - Left, p.Y - Top); grip.Capture = true; } };
        grip.MouseMove += (_, _) => { if (dragOffset is Point d) { var p = Control.MousePosition; Location = new Point(p.X - d.X, p.Y - d.Y); } };
        grip.MouseUp += (_, _) => { dragOffset = null; grip.Capture = false; ClampPosition(); };
        clock.Tick += (_, _) => UpdateClock();
    }
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        RefreshTools();
        AnchorToTarget();
        ShowFrame();
        Activate();
    }
    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width < 20 || Height < 20)
        {
            return;
        }
        using var outline = CaptureStyle.Rounded(new RectangleF(0, 0, Width, Height), LogicalToDeviceUnits(8));
        var previous = Region;
        Region = new Region(outline);
        previous?.Dispose();
    }
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        TopMost = true;
    }
    public void ShowTarget(CaptureTarget item)
    {
        if (Busy)
        {
            BringForward();
            return;
        }
        target = item;
        finished = false;
        RefreshTools();
        if (!Visible)
        {
            Show();
        }
        AnchorToTarget();
        ShowFrame();
        BringForward();
    }
    public void BringForward()
    {
        if (!Visible)
        {
            Show();
        }
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }
        Activate();
    }
    private Button Tool(string text, string name, Action click, ToolGlyph glyph = ToolGlyph.None)
    {
        var b = new ToolbarButton
        {
            Glyph = glyph,
            Text = text,
            AccessibleName = name,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(32, 30),
            Margin = new Padding(2, 1, 2, 1),
            Padding = new Padding(5, 1, 5, 1),
            FlatStyle = FlatStyle.Flat,
            BackColor = CaptureStyle.HudButton,
            ForeColor = Color.White,
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false,
            TabStop = true
        };
        b.FlatAppearance.BorderSize = 0;
        b.Click += (_, _) => click();
        tips.SetToolTip(b, name);
        return b;
    }
    private void ShowToolbarMenu(Button button, Action<ToolbarPopup> populate)
    {
        var popup = new ToolbarPopup(button);
        populate(popup);
        popup.Open();
    }
    private void RangeMenu() => ShowToolbarMenu(range, m =>
    {
        m.AddChoice("重新框选或点选窗口", () => pick(), icon: CaptureIcon.Shapes);
        m.AddChoice("录制整个屏幕", () => ShowTarget(CaptureTarget.Full(Screen.FromRectangle(target.Bounds))), icon: CaptureIcon.Rectangle);
    });
    private void OptionsMenu() => ShowToolbarMenu(more, m =>
    {
        var p = read();
        foreach (int rate in new[] { 15, 30, 60 })
        {
            m.AddChoice(rate + " 帧/秒", () => Toggle(s => s with { Fps = rate }), p.Fps == rate);
        }
        m.AddDivider();
        m.AddChoice("录入鼠标光标", () => Toggle(s => s with { Pointer = !s.Pointer }), p.Pointer);
        m.AddChoice("突出鼠标点击", () => Toggle(s => s with { Clicks = !s.Clicks }), p.Clicks);
        m.AddDivider();
        m.AddChoice("通用设置…", general);
    });
    private void InkMenu() => ShowToolbarMenu(inkMenu, m =>
    {
        m.AddChoice("画笔", () => DrawOnRecording(InkTool.Pen), icon: CaptureIcon.Pen);
        m.AddChoice("箭头", () => DrawOnRecording(InkTool.Arrow), icon: CaptureIcon.Arrow);
        m.AddChoice("矩形", () => DrawOnRecording(InkTool.Rectangle), icon: CaptureIcon.Rectangle);
        m.AddDivider();
        m.AddChoice("撤销", () => ink?.Undo(), icon: CaptureIcon.Undo);
        m.AddChoice("清空标注", () => ink?.ClearInk());
    });
    private void Toggle(Func<LauncherSettings, LauncherSettings> change)
    {
        if (Busy)
        {
            return;
        }
        var p = read();
        try
        {
            save(p, change(p));
            RefreshTools();
        }
        catch (Exception ex) { Error(ex.GetBaseException().Message); }
    }
    public void RefreshTools()
    {
        var p = read();
        bool ready = phase == Phase.Ready && !finished;
        bool running = phase is Phase.Recording or Phase.Paused;
        bar.SuspendLayout();
        Font = UiFonts.For(p.UiFontSize).Compact;
        range.Visible = sound.Visible = mic.Visible = more.Visible = ready;
        range.Text = (target.Kind == TargetKind.Window ? "窗口" : target.Kind == TargetKind.Display ? "整屏" : "区域") + "  " + target.SizeText + " ▾";
        tips.SetToolTip(range, target.Kind == TargetKind.Window ? target.Title : "更换录制范围");
        ((ToolbarButton)sound).Muted = !p.Speaker;
        tips.SetToolTip(sound, p.Speaker ? "系统声音已开，点击关闭" : "系统声音已关，点击开启");
        sound.AccessibleDescription = tips.GetToolTip(sound);
        sound.BackColor = p.Speaker ? CaptureStyle.Teal : CaptureStyle.HudButton;
        ((ToolbarButton)mic).Muted = !p.Mic;
        tips.SetToolTip(mic, p.Mic ? "麦克风已开，点击关闭" : "麦克风已关，点击开启");
        mic.AccessibleDescription = tips.GetToolTip(mic);
        mic.BackColor = p.Mic ? CaptureStyle.Teal : CaptureStyle.HudButton;
        pause.Visible = running;
        pause.Text = phase == Phase.Paused ? "继续" : "暂停";
        inkMenu.Visible = running && target.Kind != TargetKind.Window;
        primary.Visible = ready || running;
        ((ToolbarButton)primary).Glyph = ready ? ToolGlyph.Record : ToolGlyph.Stop;
        ((ToolbarButton)pause).Glyph = phase == Phase.Paused ? ToolGlyph.Play : ToolGlyph.Pause;
        primary.Text = ready ? "开始录制" : "停止保存";
        primary.AccessibleName = ready ? "开始录制" : "停止并保存";
        primary.BackColor = CaptureStyle.Red;
        tips.SetToolTip(primary, ready ? "开始录制 · Enter" : "停止并保存 · " + p.RecordKey);
        copyVideo.Visible = play.Visible = gif.Visible = folder.Visible = again.Visible = finished && phase == Phase.Ready;
        close.Visible = !Busy;
        status.Visible = !ready;
        if (finished && phase == Phase.Ready)
        {
            status.Text = "已保存";
            tips.SetToolTip(status, lastVideo);
        }
        else if (phase == Phase.Starting)
        {
            status.Text = "启动中…";
        }
        else if (phase == Phase.Saving)
        {
            status.Text = "正在保存…";
        }
        else if (phase == Phase.Exporting)
        {
            status.Text = "正在导出 GIF…";
        }
        else if (running)
        {
            UpdateClock();
        }
        bar.ResumeLayout(true);
        if (Visible)
        {
            bar.PerformLayout();
            ClientSize = bar.GetPreferredSize(Size.Empty);
            ClampPosition();
        }
        RecordingStatusChanged?.Invoke(phase switch
        {
            Phase.Recording => "正在录屏",
            Phase.Paused => "录屏已暂停",
            Phase.Saving => "正在保存录屏",
            _ => ""
        });
    }
    private void AnchorToTarget()
    {
        var desk = Screen.FromRectangle(target.Bounds).WorkingArea;
        int gap = LogicalToDeviceUnits(8);
        int y = target.Bounds.Bottom + Height + gap <= desk.Bottom ? target.Bounds.Bottom + gap :
            target.Bounds.Top - Height - gap >= desk.Top ? target.Bounds.Top - Height - gap : Math.Min(target.Bounds.Bottom, desk.Bottom) - Height - gap;
        Location = new Point(Math.Clamp(target.Bounds.Right - Width, desk.Left, Math.Max(desk.Left, desk.Right - Width)), Math.Clamp(y, desk.Top, Math.Max(desk.Top, desk.Bottom - Height)));
    }
    private void ClampPosition()
    {
        var b = Screen.FromRectangle(Bounds).WorkingArea;
        Location = new Point(Math.Clamp(Left, b.Left, Math.Max(b.Left, b.Right - Width)), Math.Clamp(Top, b.Top, Math.Max(b.Top, b.Bottom - Height)));
    }
    private void ShowFrame()
    {
        frame?.Dispose();
        frame = null;
        if (Visible && !finished && target.Kind == TargetKind.Area)
        {
            frame = new SelectionFrame(target.Bounds);
            frame.Show();
            BringToFront();
        }
    }
    public void RestoreSelection()
    {
        BringForward();
        RefreshTools();
        ShowFrame();
    }
    public void SuspendSelection()
    {
        if (!Busy)
        {
            frame?.Dispose();
            frame = null;
            Hide();
        }
    }
    public void RecordShortcut()
    {
        if (phase is Phase.Recording or Phase.Paused)
        {
            StopRecording();
        }
        else if (phase == Phase.Ready && !finished)
        {
            StartRecording();
        }
        else if (phase == Phase.Ready)
        {
            pick();
        }
    }
    public void PauseOrResume()
    {
        try
        {
            if (phase == Phase.Recording)
            {
                recorder?.Pause();
            }
            else if (phase == Phase.Paused)
            {
                recorder?.Resume();
            }
        }
        catch (Exception ex) { Error(ex.GetBaseException().Message); }
    }
    private RecorderOptions BuildOptions(LauncherSettings p)
    {
        var o = RecorderOptions.Default;
        RecordingSourceBase source;
        if (target.Kind == TargetKind.Window)
        {
            if (!target.WindowAvailable())
            {
                throw new InvalidOperationException("所选窗口已关闭或最小化，请重新选择。");
            }
            source = new WindowRecordingSource(target.Window) { IsCursorCaptureEnabled = p.Pointer };
        }
        else
        {
            var display = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == target.Device) ?? throw new InvalidOperationException("显示器已断开，请重新选区。");
            if (!display.Bounds.Contains(target.Bounds))
            {
                throw new InvalidOperationException("显示器位置已变化，请重新选区。");
            }
            var s = new DisplayRecordingSource(display.DeviceName) { IsCursorCaptureEnabled = p.Pointer };
            if (target.Kind == TargetKind.Area)
            {
                var r = target.Bounds;
                s.SourceRect = new ScreenRect(r.Left - display.Bounds.Left, r.Top - display.Bounds.Top, r.Width, r.Height);
            }
            source = s;
        }
        o.SourceOptions = new SourceOptions { RecordingSources = new List<RecordingSourceBase> { source } };
        o.AudioOptions = new AudioOptions { IsAudioEnabled = p.Speaker || p.Mic, Channels = AudioChannels.Stereo, Bitrate = AudioBitrate.bitrate_128kbps };
        if (p.Speaker)
        {
            if (Recorder.GetSystemAudioLoopbackDevices().Count == 0)
            {
                throw new InvalidOperationException("没有可用的播放设备。可在工具条关闭系统声后重试。");
            }
            o.AudioOptions.AudioSources.Add(LoopbackAudioSource.Default);
        }
        if (p.Mic)
        {
            if (Recorder.GetSystemAudioCaptureDevices().Count == 0)
            {
                throw new InvalidOperationException("没有可用的麦克风。可在工具条关闭麦克风后重试。");
            }
            o.AudioOptions.AudioSources.Add(CaptureAudioSource.Default);
        }
        o.MouseOptions.IsMousePointerEnabled = p.Pointer;
        o.MouseOptions.IsMouseClicksDetected = p.Clicks;
        o.VideoEncoderOptions.Framerate = p.Fps;
        // 自动模式下，有声窗口沿用固定节拍以优先保持音画同步，无声窗口按实际到帧时间写入以减少重复帧。
        o.VideoEncoderOptions.IsFixedFramerate = (target.Kind, p.WindowFrameRate) switch
        {
            (TargetKind.Window, WindowFrameRateMode.Variable) => false,
            (TargetKind.Window, WindowFrameRateMode.Auto) => o.AudioOptions.IsAudioEnabled == true,
            _ => true
        };
        o.VideoEncoderOptions.Bitrate = p.Fps >= 60 ? 14_000_000 : 8_000_000;
        o.VideoEncoderOptions.Encoder = new H264VideoEncoder { EncoderProfile = H264Profile.Main, BitrateMode = H264BitrateControlMode.CBR };
        return o;
    }
    private void StartRecording()
    {
        if (Busy)
        {
            return;
        }
        try
        {
            var p = read();
            var options = BuildOptions(p);
            if (!Path.IsPathFullyQualified(p.Folder))
            {
                throw new IOException("请在通用设置选择完整的保存目录。");
            }
            Directory.CreateDirectory(p.Folder);
            string stem = "录屏_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + "_" + Guid.NewGuid().ToString("N")[..4];
            finalFile = Path.Combine(p.Folder, stem + ".mp4");
            partialFile = Path.Combine(p.Folder, stem + ".recording.mp4");
            var active = Recorder.CreateRecorder(options);
            recorder = active;
            active.OnStatusChanged += (_, e) => OnUi(active, () => ChangeStatus(e.Status));
            active.OnRecordingComplete += (_, _) => OnUi(active, () => Finish(null));
            active.OnRecordingFailed += (_, e) => OnUi(active, () => Finish(e.Error));
            elapsed.Reset();
            phase = Phase.Starting;
            finished = false;
            // 确认开始后才采集屏幕和选中的音源；工具条对用户始终可见。
            guiExcluded = SetWindowDisplayAffinity(Handle, 0x11);
            RefreshTools();
            clock.Start();
            active.Record(partialFile);
        }
        catch (Exception ex) { Finish(ex.GetBaseException().Message); }
    }
    private void OnUi(Recorder source, Action run)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }
        BeginInvoke(new Action(() => { if (ReferenceEquals(source, recorder)) { run(); } }));
    }
    private void ChangeStatus(RecorderStatus statusValue)
    {
        if (phase == Phase.Saving && statusValue != RecorderStatus.Finishing)
        {
            return;
        }
        switch (statusValue)
        {
            case RecorderStatus.Recording:
                phase = Phase.Recording;
                elapsed.Start();
                break;
            case RecorderStatus.Paused:
                phase = Phase.Paused;
                elapsed.Stop();
                break;
            case RecorderStatus.Finishing:
                phase = Phase.Saving;
                elapsed.Stop();
                break;
            default:
                return;
        }
        RefreshTools();
    }
    private void StopRecording()
    {
        if (recorder == null || phase is not (Phase.Recording or Phase.Paused))
        {
            return;
        }
        var previous = phase;
        phase = Phase.Saving;
        elapsed.Stop();
        RefreshTools();
        try
        {
            recorder.Stop();
        }
        catch (Exception ex) { phase = previous; if (previous == Phase.Recording) { elapsed.Start(); } RefreshTools(); Error(ex.GetBaseException().Message); }
    }
    private void Finish(string? failure)
    {
        clock.Stop();
        elapsed.Stop();
        ink?.Dispose();
        ink = null;
        var active = recorder;
        recorder = null;
        active?.Dispose();
        if (guiExcluded)
        {
            SetWindowDisplayAffinity(Handle, 0);
            guiExcluded = false;
        }
        try
        {
            if (failure != null)
            {
                throw new IOException(failure);
            }
            if (partialFile == null || finalFile == null || !File.Exists(partialFile) || new FileInfo(partialFile).Length == 0)
            {
                throw new IOException("没有生成有效的媒体文件。");
            }
            // 原子发布已封装的 MP4；不能覆盖同名文件，也不能把失败的录制报告为完成。
            File.Move(partialFile, finalFile, false);
            lastVideo = finalFile;
            finished = true;
            frame?.Dispose();
            frame = null;
        }
        catch (Exception ex)
        {
            failure = ex.GetBaseException().Message;
            if (partialFile != null && File.Exists(partialFile))
            {
                if (new FileInfo(partialFile).Length > 0)
                {
                    failure += "\n临时文件：" + partialFile;
                }
                else
                {
                    try
                    {
                        File.Delete(partialFile);
                    }
                    catch (IOException) { }
                }
            }
        }
        finally { partialFile = null; finalFile = null; phase = Phase.Ready; RefreshTools(); }
        if (failure != null)
        {
            Error(failure);
            return;
        }
        // 成片已发布，再按当前保存的偏好复制。剪贴板被占用时仍可从完成工具条手动重试。
        if (read().AutoCopyVideo)
        {
            CopyVideo();
        }
    }
    private void UpdateClock()
    {
        status.Text = (phase == Phase.Paused ? "已暂停  " : "●  ") + elapsed.Elapsed.ToString(@"hh\:mm\:ss");
    }
    private void DrawOnRecording(InkTool tool)
    {
        if (target.Kind == TargetKind.Window || phase is not (Phase.Recording or Phase.Paused))
        {
            return;
        }
        ink ??= new RecordingInk(target.Bounds);
        ink.BeginDrawing(tool);
        tips.SetToolTip(inkMenu, "右击或 Esc 结束绘制，Ctrl+Z 撤销");
    }
    private void CopyVideo()
    {
        if (!finished || phase != Phase.Ready || lastVideo == null)
        {
            return;
        }
        if (!File.Exists(lastVideo))
        {
            ShowCopyFeedback(false, "找不到已保存的视频，文件可能已移动或删除。");
            return;
        }
        try
        {
            // 聊天输入框按文件列表接收附件；明确使用复制效果，原 MP4 继续留在保存目录。
            var data = new DataObject();
            data.SetFileDropList(new StringCollection { lastVideo });
            using var effect = new MemoryStream(BitConverter.GetBytes((int)DragDropEffects.Copy));
            data.SetData("Preferred DropEffect", false, effect);
            // 将数据交给系统持有，关闭工具条或退出墨影后仍可粘贴。
            Clipboard.SetDataObject(data, true, 6, 80);
        }
        catch (ExternalException ex) when (ex.ErrorCode == unchecked((int)0x800401D0))
        {
            ShowCopyFeedback(false, "剪贴板暂时被占用，请再点一次「复制视频」。");
            return;
        }
        catch (Exception ex)
        {
            ShowCopyFeedback(false, "复制视频失败：" + ex.GetBaseException().Message);
            return;
        }
        ShowCopyFeedback(true, "已复制视频文件，可在聊天输入框按 Ctrl+V 粘贴。");
    }

    private void ShowCopyFeedback(bool copied, string message)
    {
        status.Text = copied ? "已复制" : "未复制";
        tips.SetToolTip(status, message);
        // 自动复制、按钮和 Ctrl+C 均由这里处理；写入失败时保留完成工具条供用户重试。
        if (copied && read().HideToolbarAfterCopy)
        {
            tips.Hide(copyVideo);
            Hide();
            return;
        }
        tips.Show(message, copyVideo, 0, copyVideo.Height, 2400);
    }

    private void OpenItem(string? path)
    {
        try
        {
            if (path == null || (!File.Exists(path) && !Directory.Exists(path)))
            {
                throw new IOException("文件或目录不存在。");
            }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { Error(ex.GetBaseException().Message); }
    }
    private async Task ExportGifAsync()
    {
        if (Busy || lastVideo == null)
        {
            return;
        }
        using var d = new SaveFileDialog { Title = "导出录屏为 GIF", Filter = "GIF 动图 (*.gif)|*.gif", DefaultExt = "gif", AddExtension = true, InitialDirectory = Path.GetDirectoryName(lastVideo), FileName = Path.GetFileNameWithoutExtension(lastVideo) + ".gif" };
        if (d.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }
        phase = Phase.Exporting;
        RefreshTools();
        try
        {
            await RecordingGif.ExportAsync(lastVideo, d.FileName);
            tips.Show("GIF 已保存", this, 8, Height, 2500);
        }
        catch (Exception ex) { Error(ex.GetBaseException().Message); }
        finally { phase = Phase.Ready; RefreshTools(); }
    }
    private void Error(string message) => MessageBox.Show(this, message, "屏幕录制", MessageBoxButtons.OK, MessageBoxIcon.Information);
    protected override bool ProcessCmdKey(ref Message m, Keys key)
    {
        if (key == (Keys.Control | Keys.C) && finished && phase == Phase.Ready)
        {
            CopyVideo();
            return true;
        }
        if (key == Keys.Escape && !Busy)
        {
            Close();
            return true;
        }
        if (key == Keys.Enter && phase == Phase.Ready && !finished)
        {
            StartRecording();
            return true;
        }
        return base.ProcessCmdKey(ref m, key);
    }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (Busy && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Error("请先停止录制或等待文件保存完成。");
        }
        base.OnFormClosing(e);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            clock.Dispose();
            tips.Dispose();
            ink?.Dispose();
            frame?.Dispose();
            recorder?.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class SelectionFrame : Form
    {
        public SelectionFrame(Rectangle r)
        {
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.FromArgb(40, 153, 244);
            Rectangle outer = Rectangle.Inflate(r, 2, 2);
            Bounds = outer;
            using var region = new Region(new Rectangle(Point.Empty, outer.Size));
            region.Exclude(new Rectangle(2, 2, r.Width, r.Height));
            Region = region.Clone();
        }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x20 | 0x08000000 | 0x80;
                return p;
            }
        }
    }
}
