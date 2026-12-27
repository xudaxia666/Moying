using NTLauncher;

internal static partial class Program
{
    private static void WindowSnapTests()
    {
        var work = Screen.PrimaryScreen!.WorkingArea;
        var origin = new Point(work.Left + (work.Width - 560) / 2, work.Top + (work.Height - 350) / 2);
        using var parent = new Form
        {
            FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(origin, new Size(560, 350)),
            Text = "墨影选窗测试", BackColor = Color.SteelBlue
        };
        using var popup = new Form
        {
            FormBorderStyle = FormBorderStyle.None, TopMost = true, ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(origin + new Size(120, 90), new Size(321, 173)),
            BackColor = Color.AliceBlue
        };
        popup.Controls.Add(new Panel { Bounds = new Rectangle(90, 50, 130, 70), BackColor = Color.CornflowerBlue });
        using var invisible = new Form
        {
            FormBorderStyle = FormBorderStyle.None, TopMost = true, ShowInTaskbar = false, Opacity = 0,
            StartPosition = FormStartPosition.Manual, Bounds = Rectangle.Inflate(popup.Bounds, 40, 40)
        };
        parent.Show();
        WindowVisibility.EnsureShown(parent);
        parent.TopMost = true;
        popup.Show(parent);
        WindowVisibility.EnsureShown(popup);
        invisible.Show(popup);
        Application.DoEvents();
        DwmFlush();
        var center = popup.Location + new Size(160, 86);
        var outside = parent.Location + new Size(32, 70);
        Until(() => GetAncestor(WindowFromPoint(center), 2) == popup.Handle && WindowFromPoint(outside) == parent.Handle,
            "测试弹窗或底层窗口被遮挡", 2000);

        // 仅给测试工作区投递鼠标消息，不移动真实指针，也不向剪贴板或磁盘输出桌面内容。
        using var picker = new RecordingAreaForm(CaptureMode.Screenshot) { Opacity = 0 };
        picker.Show();
        void Mouse(int message, Point point, int buttons = 0)
        {
            var p = picker.PointToClient(point);
            SendMouse(picker.Handle, message, buttons, p.Y << 16 | (p.X & 0xffff));
        }
        CaptureTarget Hover(Point point)
        {
            Mouse(0x200, point);
            return Field<CaptureTarget>(picker, "hover");
        }
        void Reset() => typeof(RecordingAreaForm).GetMethod("ResetRange", Hidden)!.Invoke(picker, null);
        Size PreviewSize() => Field<Size>(Field<PixelLoupe>(picker, "pixelLoupe"), "selection");

        var hovered = Hover(center);
        Check(hovered.Window == popup.Handle && hovered.Bounds == popup.Bounds && PreviewSize() == popup.Size,
            $"穿过透明层，指向内部控件时贴合无标题弹窗 {popup.Bounds}，实际 {hovered.Bounds}");
        var clip = picker.RectangleToClient(parent.Bounds);
        using (var preview = new Bitmap(clip.Width, clip.Height))
        using (var g = Graphics.FromImage(preview))
        using (var paint = new PaintEventArgs(g, clip))
        {
            g.TranslateTransform(-clip.X, -clip.Y);
            typeof(RecordingAreaForm).GetMethod("OnPaint", Hidden)!.Invoke(picker, [paint]);
            var edgeColor = preview.GetPixel(popup.Left - parent.Left, center.Y - parent.Top);
            Check(edgeColor.ToArgb() == Color.FromArgb(51, 168, 255).ToArgb() &&
                preview.GetPixel(32, 70).B < Color.SteelBlue.B, "蓝框贴合弹窗边缘，底层窗口变暗");
        }
        var cropped = new Rectangle(center, popup.Size);
        Check(CaptureWindows.Snapshot(cropped).At(center, CaptureMode.Screenshot)?.Bounds == Rectangle.Intersect(popup.Bounds, cropped),
            "移出桌面的窗体只保留屏幕内的范围");
        Check(Hover(outside).Bounds == parent.Bounds, "指向底层露出部分时贴合底层窗口");
        var buttons = Field<Dictionary<CaptureMode, Button>>(picker, "modeButtons");
        buttons[CaptureMode.Recording].PerformClick();
        Check(Hover(center).Window != popup.Handle, "录屏仍排除墨影自身窗口");
        buttons[CaptureMode.Screenshot].PerformClick();
        popup.Hide();
        var edge = new Point(popup.Left, center.Y);
        Check(Hover(edge).Bounds == popup.Bounds, "切回截图按冻结画面贴合，即使弹窗已关闭");
        Mouse(0x201, edge, 1);
        Check(PreviewSize() == popup.Size, "按下时保留蓝框范围和放大镜尺寸");
        Mouse(0x202, edge - new Size(1, 0));
        var canvas = Field<ScreenshotCanvas>(picker, "editing");
        Check(picker.Choice?.Bounds == popup.Bounds && canvas.RectangleToScreen(canvas.ClientRectangle) == popup.Bounds,
            "边缘单击轻微抖动后进入编辑，画布与悬停边界一致");
        using (var image = canvas.RenderImage())
        {
            Check(image.Size == popup.Size && image.GetPixel(160, 86).ToArgb() == Color.CornflowerBlue.ToArgb() &&
                image.GetPixel(10, 10).ToArgb() == Color.AliceBlue.ToArgb(), "成图尺寸和弹窗内两种底色正确");
        }
        Reset();
        Mouse(0x201, center, 1);
        var delta = new Size(77, 41);
        Mouse(0x200, center - delta, 1);
        Check(PreviewSize() == delta, "起点在窗口内时直接拖选覆盖自动贴合");
        Mouse(0x202, center - delta);
        Check(picker.Choice?.Kind == TargetKind.Area && picker.Choice.Bounds == new Rectangle(center - delta, delta),
            "反向拖选保留手动边界");

        // 模拟桌面没有可选窗口，不最小化用户程序。多屏边界包含负坐标。
        Reset();
        var desktop = SystemInformation.VirtualScreen;
        typeof(RecordingAreaForm).GetField("windows", Hidden)!.SetValue(picker, new CaptureWindows(desktop));
        Check(Hover(outside).Bounds == desktop && PreviewSize() == desktop.Size, "空白处预览整个桌面");
        Mouse(0x201, outside, 1);
        Mouse(0x202, outside);
        Check(picker.Choice?.Bounds == desktop && Field<ScreenshotCanvas>(picker, "editing").PixelSize == desktop.Size,
            "单击空白处选中整个桌面");
        var dual = new Rectangle(-1920, -240, 4480, 1680);
        var empty = new CaptureWindows(dual);
        Check(empty.At(new Point(-30, -10), CaptureMode.Screenshot)?.Bounds == dual &&
            empty.At(new Point(500, 100), CaptureMode.Screenshot)?.Bounds == dual, "多屏任一侧空白处选中完整虚拟桌面");

        Reset();
        picker.Hide();
        typeof(RecordingAreaForm).GetMethod("CaptureDesktopPixels", Hidden)!.Invoke(picker, null);
        picker.Show();
        Check(Hover(center).Bounds == parent.Bounds, "重采桌面同步移除已隐藏的弹窗");
        Mouse(0x201, center, 1);
        Mouse(0x202, center);
        buttons[CaptureMode.Recording].PerformClick();
        Check(picker.Choice?.Kind == TargetKind.Area && picker.Choice.Bounds == parent.Bounds,
            "截图专属窗口切到录屏时使用原区域，不把本进程窗口交给录屏库");
    }
}
