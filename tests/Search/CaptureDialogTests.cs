using System.Runtime.InteropServices;
using NTLauncher;

internal static partial class Program
{
    private delegate bool ThreadWindowCallback(nint window, nint data);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint id, ThreadWindowCallback callback, nint data);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint handle, uint command);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint handle, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint handle);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint handle, out DialogBounds bounds);
    [StructLayout(LayoutKind.Sequential)]
    private struct DialogBounds { public int Left, Top, Right, Bottom; }

    private static void TestCaptureDialogs()
    {
        // 只使用合成图片、独立配置和当前测试线程的模态窗口。系统文件选择器也只走取消，不写文件。
        using var image = new Bitmap(900, 500);
        using (var g = Graphics.FromImage(image)) { g.Clear(Color.White); }
        using var editor = new RecordingAreaForm(image) { ShowInTaskbar = false };
        editor.Show();
        editor.TopMost = true;
        Application.DoEvents();
        var icons = Field<Dictionary<CaptureIcon, CaptureIconButton>>(editor, "iconButtons");
        var canvas = Field<ScreenshotCanvas>(editor, "editing");
        var settings = Field<CaptureIconButton>(editor, "ruleSettings");
        var failures = new List<string>();
        void Probe(Form owner, string label, Action open)
        {
            bool seen = false, above = false, visible = false, disabled = false, onScreen = false, obscured = false, sameLayer = false;
            using var timer = new System.Windows.Forms.Timer { Interval = 60 };
            timer.Tick += (_, _) =>
            {
                nint child = 0;
                EnumThreadWindows(GetCurrentThreadId(), (candidate, _) =>
                {
                    if (!IsWindowVisible(candidate) || GetWindow(candidate, 4) != owner.Handle ||
                        !GetWindowRect(candidate, out var r) || r.Right - r.Left < 100 || r.Bottom - r.Top < 60)
                    {
                        return true;
                    }
                    child = candidate;
                    return false;
                }, 0);
                if (child == 0) { return; }
                timer.Stop();
                seen = true;
                disabled = !IsWindowEnabled(owner.Handle);
                visible = IsWindowVisible(child);
                GetWindowRect(child, out var rc);
                var center = new Point((rc.Left + rc.Right) / 2, (rc.Top + rc.Bottom) / 2);
                onScreen = Screen.AllScreens.Any(s => s.Bounds.Contains(center));
                obscured = GetAncestor(WindowFromPoint(center), 2) == owner.Handle;
                // 校验真实窗口顺序，单看 WinForms.Visible 无法发现被截图层挡住的对话框。
                var visited = new HashSet<nint>();
                for (var prev = GetWindow(owner.Handle, 3); prev != 0 && visited.Add(prev); prev = GetWindow(prev, 3))
                {
                    if (prev == child) { above = true; break; }
                }
                bool ownerTop = (GetPreviewWindowStyle(owner.Handle, -20) & 8) != 0;
                bool dialogTop = (GetPreviewWindowStyle(child, -20) & 8) != 0;
                sameLayer = ownerTop == owner.TopMost && dialogTop == ownerTop;
                Console.WriteLine($"{label} ownerTop={ownerTop} dialogTop={dialogTop} above={above} obscured={obscured} onScreen={onScreen}");
                PostTestMessage(child, 0x10, 0, 0);
            };
            timer.Start();
            open();
            timer.Stop();
            Application.DoEvents();
            if (seen && visible && disabled && onScreen && above && sameLayer && !obscured && IsWindowEnabled(owner.Handle))
            {
                Console.WriteLine("PASS " + label + " 位于所属窗口上方，取消后恢复操作");
            }
            else { failures.Add(label); }
        }

        icons[CaptureIcon.Mosaic].PerformClick();
        Probe(editor, "打码规则按钮", settings.PerformClick);
        var arrow = Field<FlowLayoutPanel>(editor, "editBar").Controls.OfType<CaptureIconButton>().Last(b => b.IconKind == CaptureIcon.Chevron);
        arrow.PerformClick();
        Application.DoEvents();
        var ruleRow = Field<ToolbarPopup>(editor, "annotationMenu").Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "打码规则…");
        Probe(editor, "打码规则菜单", ruleRow.PerformClick);
        Probe(editor, "一键识别进度", Field<CaptureIconButton>(editor, "autoMosaic").PerformClick);
        Until(() => Field<CancellationTokenSource?>(editor, "redacting") == null, "取消识别超时");
        Probe(editor, "隐私预览", () => typeof(RecordingAreaForm).GetMethod("PreviewRedaction", Hidden)!.Invoke(editor, null));
        Until(() => Field<CancellationTokenSource?>(editor, "redacting") == null, "取消预览超时");
        icons[CaptureIcon.Shapes].PerformClick();
        Probe(editor, "调色盘", Field<FlowLayoutPanel>(editor, "inkPalette").Controls.OfType<AnnotationSwatch>().Last().PerformClick);
        Probe(editor, "保存截图", icons[CaptureIcon.Save].PerformClick);
        Probe(editor, "保存附件", () => ImageFinish.SaveAsync(editor, image, true).GetAwaiter().GetResult());
        canvas.Redact([new Rectangle(30, 30, 50, 24)], canvas.ContentVersion, true);
        Probe(editor, "重新采集提示", () => typeof(RecordingAreaForm).GetMethod("ConfirmNewCapture", Hidden)!.Invoke(editor, ["长截图"]));
        using (var rules = new RedactionRulesForm(editor.Font) { TopMost = true })
        {
            rules.Show(editor);
            Application.DoEvents();
            Probe(rules, "导入打码规则", () => typeof(RedactionRulesForm).GetMethod("Import", Hidden)!.Invoke(rules, null));
            Probe(rules, "导出打码规则", () => typeof(RedactionRulesForm).GetMethod("Export", Hidden)!.Invoke(rules, null));
        }
        editor.TopMost = false;
        icons[CaptureIcon.Mosaic].PerformClick();
        Probe(editor, "普通长图编辑器规则", settings.PerformClick);
        if (failures.Count != 0) { throw new InvalidOperationException("截图弹窗层级异常 " + string.Join("、", failures)); }
    }
}
