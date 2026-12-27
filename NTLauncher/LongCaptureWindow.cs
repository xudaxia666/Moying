using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace NTLauncher;

internal static partial class LongScreenshot
{
    private sealed partial class ScrollWindow : Form
    {
        internal ScreenshotArchive? Archive { get; init; }
        private Rectangle region;
        private ScrollDocument document;
        private readonly Action<Bitmap> completed;
        private readonly Func<Bitmap, RecordingAreaForm?>? edit;
        private Action? closed;
        private readonly RangeFrame frame = new();
        private readonly CaptionLayer dimensions = new(), hint = new();
        private readonly FloatingLayer outside = new() { BackColor = Color.Black, Opacity = .46 };
        private readonly FlowLayoutPanel bar = new() { WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill };
        private readonly ToolTip tips = new() { ShowAlways = true };
        private readonly CaptureSwitch vertical = new(false) { Text = "竖向", AutoSize = true, Checked = true };
        private readonly CaptureSwitch horizontal = new(false) { Text = "横向", AutoSize = true };
        private readonly Button drive = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlatStyle = FlatStyle.Flat, Text = "自动滚动", Cursor = Cursors.Hand };
        private const int IdlePollMs = 300, ActivePollMs = 75, WheelRetryMs = 580;
        private readonly System.Windows.Forms.Timer watch = new() { Interval = IdlePollMs };
        private Task poll = Task.CompletedTask;
        private int captureRevision;
        private Bitmap? preview;
        private WheelTarget? target;
        private ulong? pending, lastAttempt, sentAtFrame;
        private ulong lastAccepted;
        private string? rejectedFrame;
        private long lastWheel, driveStart, stableWait, hintUntil;
        private int idleSteps;
        private bool driving, performingAction, pausedForUi, changingDirection, disposing;
        private readonly HashSet<Form> excluded = new();
        [DllImport("dwmapi.dll")] private static extern int DwmFlush();
        [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);

        internal ScrollWindow(Rectangle bounds, Bitmap first, Action<Bitmap> finished, Action? onClosed, Func<Bitmap, RecordingAreaForm?>? editor, UiFonts fonts)
        {
            region = bounds;
            completed = finished;
            closed = onClosed;
            edit = editor;
            document = new ScrollDocument(first);
            lastAttempt = FrameSignature(first);
            lastAccepted = lastAttempt.Value;
            FormBorderStyle = FormBorderStyle.None;
            Text = AppIdentity.Caption("滚动长截图");
            AccessibleName = Text;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            Font = fonts.Compact;
            dimensions.Font = hint.Font = fonts.Secondary;
            BackColor = Color.FromArgb(48, 48, 48);
            ForeColor = Color.White;
            bar.BackColor = BackColor;
            Controls.Add(bar);
            var grip = AddTool(CaptureIcon.Menu, "长截图选项", () => { });
            Point? offset = null;
            Point? gripDown = null;
            grip.Cursor = Cursors.SizeAll;
            grip.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) { gripDown = MousePosition; offset = MousePosition - new Size(Location); grip.Capture = true; } };
            grip.MouseMove += (_, _) => { if (offset is Point d) { var p = MousePosition - new Size(d); var work = Screen.FromPoint(MousePosition).WorkingArea; Location = new Point(Math.Clamp(p.X, work.Left, Math.Max(work.Left, work.Right - Width)), Math.Clamp(p.Y, work.Top, Math.Max(work.Top, work.Bottom - Height))); } };
            grip.MouseUp += (_, _) => { offset = null; grip.Capture = false; };
            grip.Click += (_, _) =>
            {
                var down = gripDown;
                gripDown = null;
                if (!down.HasValue || Math.Abs(MousePosition.X - down.Value.X) + Math.Abs(MousePosition.Y - down.Value.Y) < LogicalToDeviceUnits(5))
                {
                    MoreMenu(grip);
                }
            };
            var label = new Label { Text = "选择方向", AutoSize = true, Anchor = AnchorStyles.Left };
            bar.Controls.Add(label);
            foreach (var c in new[] { vertical, horizontal })
            {
                c.ForeColor = Color.White;
                c.Anchor = AnchorStyles.Left;
                c.AccessibleRole = AccessibleRole.RadioButton;
                bar.Controls.Add(c);
            }
            void SelectAxis(bool across)
            {
                if (changingDirection)
                {
                    return;
                }
                changingDirection = true;
                try
                {
                    vertical.Checked = !across;
                    horizontal.Checked = across;
                    EndDrive();
                    pending = null;
                    lastAttempt = lastAccepted;
                    rejectedFrame = null;
                }
                finally { changingDirection = false; }
            }
            vertical.Click += (_, _) => SelectAxis(false);
            horizontal.Click += (_, _) => SelectAxis(true);
            drive.FlatAppearance.BorderSize = 0;
            drive.BackColor = Color.FromArgb(0, 153, 255);
            drive.ForeColor = Color.White;
            drive.Padding = new Padding(10, 1, 10, 1);
            drive.Anchor = AnchorStyles.Left;
            drive.Click += (_, _) => ToggleDrive();
            bar.Controls.Add(drive);
            mini.Font = fonts.Compact;
            undoFrame = AddTool(CaptureIcon.Undo, "撤销上一段 · Ctrl+Z", UndoFrame);
            adjustSeam = AddTool(CaptureIcon.Long, "调整最后一处接缝", () => AdjustSeam(false));
            SyncFrameTools();
            var pen = AddTool(CaptureIcon.Pen, "编辑长截图", Edit);
            pen.Enabled = edit != null;
            var share = AddTool(CaptureIcon.Share, "分享长截图", () => { });
            share.Click += (_, _) => ShareMenu(share);
            AddTool(CaptureIcon.Save, "保存长截图", Save);
            AddTool(CaptureIcon.Cancel, "取消长截图", CancelSession);
            AddTool(CaptureIcon.Done, "完成并复制长截图", Finish);
            frame.Resizing += r =>
            {
                if (disposing)
                {
                    return;
                }
                if (!pausedForUi)
                {
                    pausedForUi = true;
                    EndDrive();
                }
                dimensions.Place($"{r.Width} × {r.Height}", r, false);
                hint.Hide();
            };
            frame.Resized += ResizeSelection;
            frame.MouseCaptureChanged += (_, _) =>
            {
                if (!frame.Capture)
                {
                    pausedForUi = false;
                }
            };
            watch.Tick += (_, _) => StartPoll();
        }

        protected override bool ShowWithoutActivation => true;
        private Button AddTool(CaptureIcon glyph, string name, Action action)
        {
            var b = new CaptureIconButton(glyph, name, 32);
            b.Click += (_, _) => action();
            tips.SetToolTip(b, name);
            bar.Controls.Add(b);
            return b;
        }
        private void PlaceBar()
        {
            var work = Screen.FromRectangle(region).WorkingArea;
            int gap = LogicalToDeviceUnits(8);
            int x = Math.Clamp(region.Right - Width, work.Left, Math.Max(work.Left, work.Right - Width)), y = Math.Clamp(region.Top, work.Top, Math.Max(work.Top, work.Bottom - Height));
            var choices = new[]{new Point(x,region.Bottom+gap),new Point(x,region.Top-Height-gap),
                new Point(region.Right+gap,y),new Point(region.Left-Width-gap,y)};
            Location = choices.FirstOrDefault(p => work.Contains(new Rectangle(p, Size)), new Point(x, Math.Clamp(region.Bottom - Height - gap, work.Top, Math.Max(work.Top, work.Bottom - Height))));
        }
        private void PlaceFrame()
        {
            var bounds = Screen.FromRectangle(region).Bounds;
            outside.Bounds = bounds;
            var hole = region;
            hole.Offset(-bounds.X, -bounds.Y);
            var mask = new Region(new Rectangle(Point.Empty, bounds.Size));
            mask.Exclude(hole);
            var old = outside.Region;
            outside.Region = mask;
            old?.Dispose();
            frame.Place(region);
            SetSizeCaption();
        }
        private void SetSizeCaption()
        {
            var s = document.Size;
            dimensions.Place($"{s.Width} × {s.Height}", region, false);
            SyncFrameTools();
            ShowPreview();
        }
        private static void Round(Control c, int radius)
        {
            using var path = CaptureStyle.Rounded(new RectangleF(0, 0, c.Width, c.Height), Math.Min(radius, Math.Min(c.Width, c.Height) / 2f));
            var old = c.Region;
            c.Region = new Region(path);
            old?.Dispose();
        }
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (watch.Enabled || disposing)
            {
                return;
            }
            int u(int v) => LogicalToDeviceUnits(v);
            bar.Padding = new Padding(u(4));
            foreach (Control c in bar.Controls)
            {
                c.Margin = new Padding(u(2), 0, u(2), 0);
                if (c is CaptureIconButton)
                {
                    c.Size = new Size(u(31), u(31));
                }
            }
            drive.Padding = new Padding(u(11), 0, u(11), 0);
            drive.MinimumSize = new Size(u(85), u(27));
            bar.PerformLayout();
            ClientSize = bar.GetPreferredSize(Size.Empty);
            Round(this, u(8));
            Round(drive, u(13));
            PlaceBar();
            DwmFlush();
            target = WheelTarget.Pick(region);
            PlaceFrame();
            outside.Show();
            frame.Show();
            dimensions.Show();
            BringToFront();
            foreach (var layer in new Form[] { this, frame, dimensions, hint, mini })
            {
                if (SetWindowDisplayAffinity(layer.Handle, 0x11))
                {
                    excluded.Add(layer);
                }
            }
            Tell("请缓慢滚动页面，或点击 自动滚动 开始截长图", 1500);
            watch.Start();
        }
        private void Tell(string text, int ms = 1700)
        {
            if (disposing)
            {
                return;
            }
            hint.Place(text, region, true);
            if (!hint.Visible)
            {
                hint.Show();
            }
            hint.BringToFront();
            hintUntil = Environment.TickCount64 + ms;
            tips.SetToolTip(drive, text);
        }
        private void EndDrive()
        {
            captureRevision++;
            driving = false;
            sentAtFrame = null;
            idleSteps = 0;
            watch.Interval = IdlePollMs;
            drive.Text = "自动滚动";
            drive.AccessibleName = drive.Text;
        }
        private void ToggleDrive()
        {
            if (driving)
            {
                EndDrive();
                return;
            }
            hint.Hide();
            DwmFlush();
            if (target == null || !target.IsCurrent())
            {
                Tell("选区下的窗口无法接收滚轮，请手动滚动页面。");
                return;
            }
            driving = true;
            captureRevision++;
            drive.Text = "停止滚动";
            drive.AccessibleName = drive.Text;
            driveStart = stableWait = Environment.TickCount64;
            lastWheel = 0;
            idleSteps = 0;
            sentAtFrame = null;
            pending = null;
            watch.Interval = ActivePollMs;
            StartPoll();
        }
        private static ulong FrameSignature(Bitmap image)
        {
            var data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                const int cols = 61, rows = 47;
                ulong hash = 14695981039346656037UL;
                for (int i = 0; i < rows; i++)
                {
                    int y = (2 * i + 1) * image.Height / (rows * 2);
                    var row = IntPtr.Add(data.Scan0, y * data.Stride);
                    for (int j = 0; j < cols; j++)
                    {
                        int x = (2 * j + 1) * image.Width / (cols * 2);
                        hash = unchecked((hash ^ (uint)Marshal.ReadInt32(row, x * 4)) * 1099511628211UL);
                    }
                }
                return hash;
            }
            finally { image.UnlockBits(data); }
        }
        private async Task<ulong> ReadFrameAsync(Rectangle bounds, bool flush)
        {
            if (!Screen.AllScreens.Any(s => s.Bounds.Contains(bounds)))
            {
                throw new IOException("显示器位置已变化。");
            }
            if (preview != null && preview.Size != bounds.Size)
            {
                preview.Dispose();
                preview = null;
            }
            // 读屏期间缓冲区归本次任务独占。即使用户关闭长截图，也要等 GDI 读完再释放。
            var buffer = preview ?? new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            preview = null;
            var hidden = new List<Form>();
            try
            {
                // 不支持排除捕获的桌面，读屏前临时隐藏盖住选区的本次控件；中心提示可能盖住正文。
                foreach (var layer in new Form[] { hint, frame, dimensions, mini, this })
                {
                    if (layer.Visible && !excluded.Contains(layer) && Rectangle.Inflate(layer.Bounds, 4, 4).IntersectsWith(bounds))
                    {
                        layer.Hide();
                        hidden.Add(layer);
                    }
                }
                bool waitForDesktop = flush || hidden.Count > 0;
                return await Task.Run(() =>
                {
                    if (waitForDesktop)
                    {
                        Marshal.ThrowExceptionForHR(DwmFlush());
                    }
                    using (var graphics = Graphics.FromImage(buffer))
                    {
                        graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
                    }
                    return FrameSignature(buffer);
                });
            }
            finally
            {
                if (disposing)
                {
                    buffer.Dispose();
                }
                else
                {
                    preview = buffer;
                    for (int i = hidden.Count - 1; i >= 0; i--)
                    {
                        hidden[i].Show();
                    }
                }
            }
        }
        private void ResizeSelection(Rectangle next)
        {
            if (document.Count != 1)
            {
                frame.Place(region);
                return;
            }
            RunCaptureAction(async () =>
            {
                outside.Hide();
                try
                {
                    // 新区域的首帧成功后才替换旧文档。关闭窗口或读屏失败时，旧图不会被部分覆盖。
                    ulong signature = await ReadFrameAsync(next, true);
                    if (disposing)
                    {
                        return;
                    }
                    var newDocument = new ScrollDocument(preview!);
                    document.Dispose();
                    document = newDocument;
                    editedRevision = -1;
                    region = next;
                    pending = null;
                    lastAttempt = lastAccepted = signature;
                    ignored = null;
                    rejectedFrame = null;
                }
                finally
                {
                    if (!disposing)
                    {
                        PlaceFrame();
                        outside.Show();
                    }
                }
                PlaceBar();
                target = WheelTarget.Pick(region);
                BringToFront();
            });
        }
        private void StartPoll()
        {
            // 慢读屏只占用一个任务。采样未完成时跳过定时器事件，不排队补抓旧画面。
            if (poll.IsCompleted && !performingAction && !pausedForUi && !disposing && Visible)
            {
                poll = PollAsync(captureRevision);
            }
        }
        private bool TargetAvailable()
        {
            if (target == null || target.IsCurrent(driving))
            {
                return true;
            }
            if (driving)
            {
                EndDrive();
                Tell("选区被遮挡或目标已切换，自动滚动已停止。请返回原窗口。");
            }
            return false;
        }
        private async Task PollAsync(int revision)
        {
            long now = Environment.TickCount64;
            bool hideHint = hint.Visible;
            if (hideHint)
            {
                if (now < hintUntil)
                {
                    return;
                }
                hint.Hide();
            }
            if (driving && now - driveStart > 180000)
            {
                EndDrive();
                Tell("本次自动滚动已暂停，可以完成或继续。");
                return;
            }
            if (!TargetAvailable())
            {
                return;
            }
            try
            {
                ulong signature = await ReadFrameAsync(region, hideHint);
                // 读屏期间切换方向、重选、停止、打开菜单或更换目标时，旧帧不能写回或触发滚轮。
                if (disposing || revision != captureRevision || pausedForUi || !TargetAvailable())
                {
                    return;
                }
                now = Environment.TickCount64;
                if (pending != signature)
                {
                    pending = signature;
                    watch.Interval = ActivePollMs;
                    if (driving && now - stableWait > 4500)
                    {
                        EndDrive();
                        Tell("画面持续变化，已停止自动滚动，请手动缓慢滚动。");
                    }
                    return;
                }
                stableWait = now;
                watch.Interval = driving ? ActivePollMs : IdlePollMs;
                if ((driving || lastAttempt != signature) && AppendFrame(signature) is string error)
                {
                    EndDrive();
                    Tell(error);
                    return;
                }
                // 新画面稳定且拼接成功即可滚动。只有旧画面仍未响应时才等待重试，避免积压滚轮。
                if (!driving || (sentAtFrame == signature && now - lastWheel < WheelRetryMs))
                {
                    return;
                }
                idleSteps = sentAtFrame == signature ? idleSteps + 1 : 0;
                if (idleSteps >= 3)
                {
                    EndDrive();
                    Tell("已到页面边缘，或当前窗口未响应滚轮。可手动滚动或完成。");
                    return;
                }
                if (target == null || !target.Step(horizontal.Checked))
                {
                    EndDrive();
                    Tell("窗口未接受自动滚动，请手动滚动。");
                    return;
                }
                sentAtFrame = signature;
                lastWheel = now;
            }
            catch (Exception ex)
            {
                if (!disposing && revision == captureRevision)
                {
                    EndDrive();
                    Tell("追加已暂停：" + ex.GetBaseException().Message, 2400);
                }
            }
        }
        private void ShareMenu(Button owner)
        {
            EndDrive();
            pausedForUi = true;
            var menu = ImageShare.Menu(owner, Finish, message => Tell(message, 3800));
            menu.Closed += (_, _) => pausedForUi = false;
            menu.Open(avoid: Bounds);
        }
        private void MoreMenu(Button owner)
        {
            EndDrive();
            pausedForUi = true;
            var menu = new ToolbarPopup(owner, 110);
            menu.AddChoice("追加当前画面", () => BeginInvoke(new Action(() => RunCaptureAction(async () =>
            {
                ignored = null;
                lastAttempt = lastAccepted;
                var note = await AppendLatestAsync();
                if (note != null)
                {
                    Tell(note);
                }
            }))), icon: CaptureIcon.Long);
            menu.AddChoice("手动拼接当前画面…", () => BeginInvoke(new Action(() => AdjustSeam(true))), icon: CaptureIcon.Long);
            menu.AddChoice("拼接预览", () => { showMini = !showMini; ShowPreview(); }, showMini);
            menu.AddChoice(activeEditor == null ? "取消长截图" : "返回编辑", CancelSession, icon: CaptureIcon.Cancel);
            menu.Closed += (_, _) => pausedForUi = false;
            menu.Open();
        }
        private async void RunCaptureAction(Func<Task> action, string errorPrefix = "")
        {
            if (performingAction || disposing)
            {
                return;
            }
            performingAction = true;
            EndDrive();
            frame.CanResize = false;
            bar.Enabled = false;
            try
            {
                // 确认、保存和重选须等上一次后台读屏归还缓冲区，再取用户操作时的最后一帧。
                await poll;
                if (!disposing)
                {
                    await action();
                }
            }
            catch (Exception ex) { if (!disposing) { Tell(errorPrefix + ex.GetBaseException().Message, 3000); } }
            finally
            {
                performingAction = false;
                if (!disposing)
                {
                    SyncFrameTools();
                    bar.Enabled = true;
                }
            }
        }
        private string? AppendFrame(ulong signature)
        {
            if (signature == ignored) { return null; }
            if (signature == lastAccepted)
            {
                lastAttempt = signature;
                rejectedFrame = null;
                return null;
            }
            if (lastAttempt == signature)
            {
                return rejectedFrame;
            }
            bool appended = document.TryAppend(preview!, horizontal.Checked, out var info);
            lastAttempt = signature;
            if (!appended)
            {
                rejectedFrame = info;
                return info;
            }
            lastAccepted = signature;
            ignored = null;
            rejectedFrame = null;
            vertical.Enabled = horizontal.Enabled = frame.CanResize = false;
            SetSizeCaption();
            tips.SetToolTip(drive, info);
            return null;
        }
        private async Task<string?> AppendLatestAsync()
        {
            hint.Hide();
            if (target != null && !target.IsCurrent(false))
            {
                return "目标窗口已切换，请返回原窗口再追加。";
            }
            try
            {
                ulong signature = await ReadFrameAsync(region, true);
                if (disposing)
                {
                    return null;
                }
                if (target != null && !target.IsCurrent(false))
                {
                    return "目标窗口已切换，请返回原窗口再追加。";
                }
                pending = signature;
                return AppendFrame(signature);
            }
            catch (Exception ex) { return "追加失败：" + ex.GetBaseException().Message; }
        }
        private async Task<bool> ConfirmTailAsync()
        {
            var issue = await AppendLatestAsync();
            if (disposing)
            {
                return false;
            }
            if (issue == null)
            {
                return true;
            }
            // 捕获终点与最后一次定时采样可能不同；未能对齐时，让用户决定保留已有段或继续调整。
            return MessageBox.Show(this, issue + Environment.NewLine + "要仅使用已经拼好的部分吗？", "滚动长截图", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }
        private void Save() => RunCaptureAction(async () =>
        {
            if (!await ConfirmTailAsync())
            {
                return;
            }
            if (activeEditor != null) { OpenEditor()?.OutputLongImage(ImageAction.Save, null); return; }
            using var image = document.Render();
            if (await ImageFinish.SaveAsync(this, image, Archive))
            {
                ending = true;
                Close();
            }
        });
        private void Edit() => RunCaptureAction(async () =>
        {
            if (edit == null || !await ConfirmTailAsync())
            {
                return;
            }
            OpenEditor();
        }, "打开编辑失败：");
        private void Finish() => Finish(null);
        private void Finish(ImageShare? share) => RunCaptureAction(async () =>
        {
            if (!await ConfirmTailAsync())
            {
                return;
            }
            if (activeEditor != null) { OpenEditor()?.OutputLongImage(ImageAction.Copy, share); return; }
            Bitmap? image = null;
            try
            {
                // 写入失败时保留整份拼接和重试入口；系统接管图片成功后再退出。
                image = document.Render();
                if (!await ImageFinish.CopyAsync(this, image, Archive, share: share)) { return; }
                ending = true;
                Close();
                share?.Open(image);
                completed(image);
                image = null;
            }
            finally { image?.Dispose(); }
        }, "完成失败：");
        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            if (key == Keys.Escape)
            {
                CancelSession();
                return true;
            }
            if (key == (Keys.Control | Keys.Z)) { UndoFrame(); return true; }
            if (key == Keys.Enter)
            {
                Finish();
                return true;
            }
            return base.ProcessCmdKey(ref msg, key);
        }
        protected override void Dispose(bool disposingResources)
        {
            if (disposingResources && !disposing)
            {
                disposing = true;
                watch.Stop();
                watch.Dispose();
                mini.Dispose();
                hint.Dispose();
                dimensions.Dispose();
                frame.Dispose();
                outside.Dispose();
                tips.Dispose();
                preview?.Dispose();
                document?.Dispose();
                var release = closed;
                closed = null;
                release?.Invoke();
            }
            base.Dispose(disposingResources);
        }
    }
}
