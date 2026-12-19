namespace NTLauncher;

internal sealed partial class Form1
{
    private WindowHideLease? recordingHidden;
    private WindowHideLease? longHidden;
    private RecordingAreaForm? longEditor;
    private bool longActive, recordingStarted;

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

    private void CompleteScreenshotAction(ImageAction action, Rectangle bounds, Bitmap? result, WindowHideLease? lease, Action restorePending)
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
                    new PinnedCaptureForm(result, bounds).Show();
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
                        longEditor.Activate();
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
                        EditLongScreenshot, prefs.UiFontSize);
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

    private void EditLongScreenshot(Bitmap image)
    {
        using (image)
        {
            if (exiting)
            {
                return;
            }
            var before = prefs;
            var form = new RecordingAreaForm(image, before.Screenshot, before.UiFontSize);
            longEditor = form;
            form.FormClosed += (_, _) =>
            {
                RememberScreenshotSettings(before, form);
                longEditor = null;
                using var result = form.TakeOutput();
                if (!exiting && result != null)
                {
                    CompleteScreenshotAction(form.ActionTaken, form.OutputBounds, result, null, () => { });
                }
            };
            try
            {
                form.Show();
                form.Activate();
            }
            catch { longEditor = null; form.Dispose(); throw; }
        }
    }
}
