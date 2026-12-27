namespace NTLauncher;

internal static partial class LongScreenshot
{
    private sealed partial class ScrollWindow
    {
        private readonly StitchPreview mini = new();
        private readonly Button undoFrame, adjustSeam;
        private bool showMini = true, ending;
        private ulong? ignored;
        private RecordingAreaForm? activeEditor;
        private int editedRevision, protectedCount;

        private void SyncFrameTools()
        {
            bool canAdjust = document.Last != null && document.Count > protectedCount;
            undoFrame.Enabled = adjustSeam.Enabled = canAdjust;
            bool flexible = document.Count == 1 && protectedCount == 0;
            frame.CanResize = flexible;
            vertical.Enabled = flexible && region.Height >= 32;
            horizontal.Enabled = flexible && region.Width >= 32;
            if (flexible)
            {
                // 操作中整条工具栏会临时禁用，此时两个 Enabled 均为 false，不能据此改写已选方向。
                if (region.Height < 32) { horizontal.Checked = true; }
                if (region.Width < 32) { horizontal.Checked = false; }
                vertical.Checked = !horizontal.Checked;
            }
        }

        private void ShowPreview()
        {
            if (!showMini || !Visible || disposing) { mini.Hide(); return; }
            mini.UpdateImage(document, region, Bounds, activeEditor != null);
        }

        private void AdoptTail()
        {
            pending = null;
            lastAttempt = lastAccepted = FrameSignature(document.Tail);
            rejectedFrame = null;
            SetSizeCaption();
        }

        private void UndoFrame()
        {
            if (!undoFrame.Enabled) { return; }
            RunCaptureAction(() =>
            {
                // 窗口通常仍停在刚刚撤销的那一屏。定时器和完成前补抓都不应立刻把它加回来。
                ignored ??= lastAccepted;
                if (document.UndoLast())
                {
                    AdoptTail();
                    Tell("已撤销上一段。回滚对齐，或从菜单重新追加当前画面。");
                }
                return Task.CompletedTask;
            });
        }

        private void AdjustSeam(bool manual)
        {
            if (!manual && !adjustSeam.Enabled) { return; }
            RunCaptureAction(async () =>
            {
                bool across = horizontal.Checked;
                var link = manual ? null : document.Last;
                if (manual)
                {
                    hint.Hide();
                    if (!TargetAvailable()) { Tell("请先返回原窗口。"); return; }
                    var signature = await ReadFrameAsync(region, true);
                    if (disposing) { return; }
                    if (!TargetAvailable()) { Tell("请先返回原窗口。"); return; }
                    if (signature == lastAccepted) { Tell("画面尚未滚动。"); return; }
                }
                var next = manual ? preview! : document.Tail;
                var previous = link?.Previous ?? document.Tail;
                int start = link?.Start ?? document.TailStart;
                int length = across ? region.Width : region.Height;
                int shift = link?.Shift ?? length / 2;
                using var dialog = new SeamDialog(this, previous, next, across, start, shift, link?.Seam ?? (length - shift) / 2, manual);
                if (WindowVisibility.ShowCaptureDialog(dialog, this) != DialogResult.OK) { return; }
                if (document.Join(next, across, dialog.Shift, dialog.Seam, !manual, out var info))
                {
                    ignored = null;
                    AdoptTail();
                }
                Tell(info);
            });
        }

        private void SuspendCapture()
        {
            watch.Stop();
            hint.Hide();
            mini.Hide();
            frame.Hide();
            outside.Hide();
            dimensions.Hide();
            Hide();
        }

        private void Resume()
        {
            if (disposing || Visible || activeEditor == null) { return; }
            if (!Screen.AllScreens.Any(s => s.Bounds.Contains(region)))
            {
                MessageBox.Show(activeEditor, "显示器布局已变化，无法继续采集原选区。请保存已编辑的长图。", "继续截图");
                return;
            }
            // 已标注的原图坐标必须保持稳定，只允许撤销续截的部分。无编辑时可回去重调旧接缝。
            protectedCount = activeEditor.DocumentChanged ? document.Count : 0;
            var cancel = bar.Controls.OfType<CaptureIconButton>().Single(b => b.IconKind == CaptureIcon.Cancel);
            cancel.AccessibleName = "返回编辑";
            tips.SetToolTip(cancel, "返回编辑，不追加当前画面");
            activeEditor.Hide();
            RestoreCapture();
            Tell("编辑已保留，继续滚动后可返回编辑。", 1200);
        }

        private void RestoreCapture()
        {
            pending = null;
            Show();
            PlaceFrame();
            outside.Show();
            frame.Show();
            dimensions.Show();
            BringToFront();
            watch.Start();
        }

        private RecordingAreaForm? OpenEditor()
        {
            SuspendCapture();
            try
            {
                if (activeEditor == null)
                {
                    using var image = document.Render();
                    activeEditor = edit!(image);
                    if (activeEditor == null) { ending = true; Close(); return null; }
                    activeEditor.ResumeCapture = Resume;
                    activeEditor.Disposed += (_, _) =>
                    {
                        activeEditor = null;
                        if (!disposing) { ending = true; Close(); }
                    };
                }
                else
                {
                    if (editedRevision != document.Revision)
                    {
                        using var image = document.Render();
                        activeEditor.RefreshLongImage(image);
                    }
                    activeEditor.Show();
                    activeEditor.ReactivateLongEditor();
                }
                editedRevision = document.Revision;
                return activeEditor;
            }
            catch
            {
                if (!disposing) { RestoreCapture(); }
                throw;
            }
        }

        private void CancelSession()
        {
            if (performingAction || disposing) { return; }
            if (activeEditor != null)
            {
                // 返回时保留已成功追加的部分，不补抓正在滚动或被遮挡的最后一帧。
                RunCaptureAction(() => { OpenEditor(); return Task.CompletedTask; });
                return;
            }
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!ending && e.CloseReason == CloseReason.UserClosing)
            {
                if (performingAction) { e.Cancel = true; return; }
                if (activeEditor != null)
                {
                    e.Cancel = true;
                    BeginInvoke(new Action(CancelSession));
                    return;
                }
                if (document.Count > 1)
                {
                    EndDrive();
                    pausedForUi = true;
                    try
                    {
                        e.Cancel = MessageBox.Show(this, "长截图尚未保存，确定丢弃已拼接的内容吗？", "取消长截图",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes;
                    }
                    finally { pausedForUi = false; }
                }
            }
            base.OnFormClosing(e);
        }
    }
}
