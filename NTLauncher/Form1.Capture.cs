namespace NTLauncher;

internal sealed partial class Form1
{
    private WindowHideLease? recordingHidden;
    private WindowHideLease? longHidden;
    private RecordingAreaForm? longEditor;
    private bool longActive, recordingStarted;
    // 续截需要保留后台采集会话，编辑期间仍允许原有的普通截图和历史入口。
    private bool CapturingLong => longActive && longEditor is not { IsDisposed: false, Visible: true };
    private readonly HashSet<PinnedCaptureForm> pinned = [];

    // 每次滚轮输入取已提交的值，现有窗口无需重建，也不会让未保存的草稿提前生效。
    private int CurrentZoomStep() => prefs.ZoomStepPercent;

    // 截图、长图编辑和历史图片共用贴图入口，现有贴图只在配置保存成功后同步开关。
    private void ShowPin(Bitmap image, Rectangle bounds)
    {
        var pin = new PinnedCaptureForm(image, bounds, prefs.PinnedZoomEnabled, prefs.UiFontSize) { ReadZoomStep = CurrentZoomStep };
        pinned.Add(pin);
        pin.Disposed += (_, _) => pinned.Remove(pin);
        try { pin.Show(); }
        catch { pin.Dispose(); throw; }
    }

    private void RememberScreenshotSettings(LauncherSettings before, RecordingAreaForm form)
    {
        if (form.FinishedSettings is not { } saved || saved == before.Screenshot)
        {
            return;
        }
        try
        {
            Apply(before, before with { Screenshot = saved });
        }
        catch (Exception ex)
        {
            MessageBox.Show("截图已完成，本次参数保存失败。" + Environment.NewLine + ex.GetBaseException().Message, "截图参数");
        }
    }

    private void ReleaseRecordingWindow()
    {
        recordingStarted = false;
        recordingHidden?.Dispose();
        recordingHidden = null;
    }

    private void CompleteScreenshotAction(ImageAction action, Rectangle bounds, Bitmap? result, WindowHideLease? lease,
        Action restorePending, ScreenshotArchive? archive)
    {
        try
        {
            if (result == null)
            {
                if (action == ImageAction.Long)
                {
                    lease?.Dispose();
                }
                return;
            }
            switch (action)
            {
                case ImageAction.Pin:
                    ShowPin(result, bounds);
                    break;
                case ImageAction.Extract:
                case ImageAction.Translate:
                    new CaptureTextForm(result, action == ImageAction.Translate, prefs.UiFontSize).Show();
                    break;
                case ImageAction.Long:
                    if (longEditor is { IsDisposed: false })
                    {
                        lease?.Dispose();
                        restorePending();
                        longEditor.ReactivateLongEditor();
                        return;
                    }
                    if (bounds.IsEmpty)
                    {
                        lease?.Dispose();
                        return;
                    }
                    longActive = true;
                    longHidden = lease;
                    LongScreenshot.Start(bounds, result, image => image.Dispose(),
                        () => { longActive = false; longHidden?.Dispose(); longHidden = null; restorePending(); },
                        image => EditLongScreenshot(image, archive), prefs.UiFontSize, archive);
                    break;
            }
        }
        catch (Exception ex)
        {
            if (action == ImageAction.Long)
            {
                longActive = false;
                longHidden = null;
                lease?.Dispose();
                restorePending();
            }
            if (!exiting)
            {
                MessageBox.Show(ex.GetBaseException().Message, "截图");
            }
        }
    }

    private RecordingAreaForm? EditLongScreenshot(Bitmap image, ScreenshotArchive? archive)
    {
        using (image)
        {
            if (exiting)
            {
                return null;
            }
            var before = prefs;
            var form = new RecordingAreaForm(image, before.Screenshot, before.UiFontSize) { Archive = archive, ReadZoomStep = CurrentZoomStep };
            longEditor = form;
            form.FormClosed += (_, _) =>
            {
                RememberScreenshotSettings(before, form);
                longEditor = null;
                using var result = form.TakeOutput();
                if (!exiting && result != null)
                {
                    CompleteScreenshotAction(form.ActionTaken, form.OutputBounds, result, null, () => { }, archive);
                }
            };
            try
            {
                form.Show();
                form.Activate();
                return form;
            }
            catch { longEditor = null; form.Dispose(); throw; }
        }
    }
}
