#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$ProgramDirectory,
    [switch]$CheckCapture,
    [ValidateSet('Extract','Translate')][string]$FirstTextWindow
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
[System.Windows.Forms.Application]::EnableVisualStyles()
$binary = (Resolve-Path -LiteralPath (Join-Path $ProgramDirectory 'Moying.dll')).Path
$assembly = [Reflection.Assembly]::LoadFrom($binary)
$type = $assembly.GetType('NTLauncher.Form1', $true)
$flags = [Reflection.BindingFlags]'NonPublic,Instance'
$id = [Guid]::NewGuid().ToString('N')
$temp = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path
$work = Join-Path $temp "Moying-ui-$id"
$ini = Join-Path $work 'config.ini'
$keyPath = "Software\Moying-test-$id"
$window = $null
$oldBase = [AppContext]::BaseDirectory

function Get-LauncherField($owner, [string]$name) {
    $owner.GetType().GetField($name, $flags).GetValue($owner)
}
function Assert-LauncherUI([bool]$condition, [string]$description) {
    if (!$condition) { throw "未通过 $description" }
    Write-Output "通过 $description"
}

if ($FirstTextWindow) {
    # 隐藏启动时 WinForms 的 Visible 仍可能为真，必须核对原生窗口。
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class TextWindowTest {
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
}
'@
    $sample = [Drawing.Bitmap]::new(80, 40)
    $fontSize = [Enum]::Parse($assembly.GetType('NTLauncher.UiFontSize'), 'Standard')
    try {
        foreach ($attempt in 1,2) {
            $form = [Activator]::CreateInstance($assembly.GetType('NTLauncher.CaptureTextForm'),
                @($sample, ($FirstTextWindow -eq 'Translate'), $fontSize))
            try {
                # 仅透明化。关闭 ShowInTaskbar 会改变窗口创建顺序，旧版也会误通过。
                $form.Opacity = 0
                $form.Show()
                # 在消息循环分发 Shown 并发起 OCR 前检查，避免识别速度影响断言。
                Assert-LauncherUI ($form.Visible -and [TextWindowTest]::IsWindowVisible($form.Handle)) "隐藏启动 $FirstTextWindow 第 $attempt 次显示"
            }
            finally { $form.Dispose() }
        }
    }
    finally { $sample.Dispose() }
    return
}

# 只向临时窗体投递鼠标和键盘消息，避免直接 Focus 或调用录键方法掩盖点击后丢焦点的问题。
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ShortcutInputTest {
    [DllImport("user32.dll")] public static extern IntPtr GetFocus();
    [DllImport("user32.dll", EntryPoint="SendMessageW")] public static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", EntryPoint="PostMessageW")] public static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
}
'@
function Select-ShortcutEditor($editor) {
    $point = (($editor.Height -shr 1) -shl 16) -bor 20
    [void][ShortcutInputTest]::SendMessage($editor.Handle, 0x201, 1, $point)
    [void][ShortcutInputTest]::SendMessage($editor.Handle, 0x202, 0, $point)
    [Windows.Forms.Application]::DoEvents()
    Assert-LauncherUI ($settings.ActiveEditor -eq $editor -and [ShortcutInputTest]::GetFocus() -eq $editor.Handle) "点击后聚焦 $($editor.AccessibleName)"
}
function Send-ShortcutKey($editor, [Windows.Forms.Keys]$key) {
    $focus = [ShortcutInputTest]::GetFocus()
    if ($focus -ne $editor.Handle -or ![ShortcutInputTest]::PostMessage($focus, 0x100, [int]$key, 1) -or
        ![ShortcutInputTest]::PostMessage($focus, 0x101, [int]$key, 0xc0000001)) { throw '无法向当前键帽投递按键' }
    [Windows.Forms.Application]::DoEvents()
}
function Set-LauncherKey($control, [System.Windows.Forms.Keys]$chord) {
    $message = [System.Windows.Forms.Message]::new()
    [void]$control.GetType().GetMethod('ProcessCmdKey', $flags).Invoke($control, @($message, $chord))
}
function Assert-PinnedCapture($editor, [Drawing.Rectangle]$expected, [string]$scenario) {
    $pin = $null
    try {
        $button = (Get-LauncherField $editor 'editBar').Controls | Where-Object AccessibleName -eq '钉在桌面'
        $button.PerformClick()
        [Windows.Forms.Application]::DoEvents()
        $pin = [Windows.Forms.Application]::OpenForms | Where-Object { $_.GetType().Name -eq 'PinnedCaptureForm' }
        Assert-LauncherUI ($pin.Visible -and $pin.TopMost -and $pin.Bounds -eq $expected) "$scenario 预期 $expected 实际 $($pin.Bounds)"
    }
    finally { if ($pin) { $pin.Dispose() } }
}
function Send-SelectionDrag($control, $picker, [int]$x, [int]$y, [int]$endX, [int]$endY) {
    # 只向测试窗体发送拖选消息，不移动系统鼠标，也不写文件或剪贴板。
    [void][ShortcutInputTest]::SendMessage($control.Handle, 0x201, 1, (($y -shl 16) -bor $x))
    if ($control -ne $picker) {
        # 超出系统拖动距离后，画布才把鼠标捕获交给外层窗口。
        $to = $control.PointToClient($picker.PointToScreen([Drawing.Point]::new($endX, $endY)))
        [void][ShortcutInputTest]::SendMessage($control.Handle, 0x200, 1, (($to.Y -shl 16) -bor ($to.X -band 0xffff)))
    }
    [void][ShortcutInputTest]::SendMessage($picker.Handle, 0x202, 0, (($endY -shl 16) -bor $endX))
}
function Assert-TitleBarPaint($header, [string]$state) {
    # 整窗截图会先画父级，掩盖子按钮复用缓冲区时的残影。逐个检查图标和悬停底色以外的区域。
    $failed = foreach ($button in $header.Controls) {
        if (!$button.Visible) { continue }
        $bitmap = [Drawing.Bitmap]::new($button.Width, $button.Height)
        try {
            $button.DrawToBitmap($bitmap, $button.ClientRectangle)
            $pixel = $bitmap.GetPixel(1, 1)
            if ($pixel.A -ne 255 -or $pixel.GetBrightness() -lt 0.85) { $button.AccessibleName }
        }
        finally { $bitmap.Dispose() }
    }
    Assert-LauncherUI (!$failed) "$state 标题栏独立重绘 $($failed -join '、')"
}

New-Item -ItemType Directory -Path $work | Out-Null
try {
    # 测试进程用隔离的 INI 且禁用全局按键，避免占用已运行副本的快捷键。启动登记也只访问临时项。
    Set-Content -LiteralPath $ini -Value @"
[General]
EnableHotKey=false
AutoRun=false
[Recording]
Folder=$work
[Screenshot]
ShapeWidth=7
TextSize=26
WatermarkFontSize=42
[Other]
Preserve=hello
"@ -Encoding utf8BOM
    $before = (Get-FileHash -LiteralPath $ini).Hash
    [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY', $work + '\')
    $window = [Activator]::CreateInstance($type, $flags, $null, @($false), $null)
    $settings = Get-LauncherField $window 'settings'
    $registry = [Activator]::CreateInstance($assembly.GetType('NTLauncher.StartupRegistration'), @([string](Join-Path $work 'Moying.exe'), $keyPath))
    $settings.GetType().GetField('startup', $flags).SetValue($settings, $registry)
    $file = Get-LauncherField $window 'settingsFile'
    Assert-LauncherUI ((Get-LauncherField $file 'path') -eq $ini -and !(Get-LauncherField $window 'prefs').HotkeysEnabled) '配置隔离'
    $window.Opacity = 0
    $window.ShowInTaskbar = $false
    $window.Show()
    [Windows.Forms.Application]::DoEvents()
    $header = Get-LauncherField $window 'header'
    Assert-LauncherUI ((Get-LauncherField $window 'shotTile').Visible -and (Get-LauncherField $window 'recordTile').Visible) '首页显示截图与录屏'
    $open = Get-LauncherField $window 'settingsTab'
    $open.PerformClick()
    $keys = Get-LauncherField $settings 'keysHeader'
    $record = Get-LauncherField $settings 'recordHeader'
    $tray = Get-LauncherField $settings 'trayHeader'
    $save = Get-LauncherField $settings 'commit'
    $status = Get-LauncherField $settings 'feedback'
    $aboutButton = Get-LauncherField $settings 'aboutButton'
    $about = Get-LauncherField $window 'about'
    $author = Get-LauncherField $about 'author'
    $repo = Get-LauncherField $about 'repository'
    Assert-LauncherUI ($aboutButton.Visible -and $aboutButton.Right -lt (Get-LauncherField $settings 'cancelButton').Left) '关于墨影入口位于设置底栏左侧'
    $shot = Get-LauncherField $settings 'shot'
    $fps = Get-LauncherField $settings 'fps'
    $path = (Get-LauncherField $settings 'folderField').Editor
    Assert-LauncherUI ($keys.Expanded -and $shot.Visible -and !$record.Expanded -and $save.Visible) '通用设置展开快捷键'
    Assert-LauncherUI ([int]$file.Read().UiFontSize -eq 14) '旧配置默认使用标准字号'
    $sizes = Get-LauncherField $settings 'fontSize'
    $small, $standard, $large, $extra = $sizes.Controls
    Assert-LauncherUI ($sizes.Visible -and $standard.Checked -and ($sizes.Controls.Text -join ',') -eq '小号,标准,大号,特大') '设置页提供四档界面字号'
    $normal = $shot.Font.SizeInPoints
    $menu = Get-LauncherField $window 'menu'
    $search = Get-LauncherField $settings 'search'
    Assert-LauncherUI ($search.Visible -and $search.Text -eq '' -and '文件搜索' -in $menu.Items.Text) '旧配置不自动占用搜索键，托盘提供文件搜索'
    $adminShot = $menu.Items | Where-Object { $_.Text -eq '管理员窗口截图快捷键' }
    Assert-LauncherUI ($adminShot -and !$adminShot.Checked -and !$adminShot.Enabled) '管理员窗口截图快捷键默认关闭，未启用全局键时不可用'
    $autoAdmin = $settings.Controls.Find('autoAdminShot', $true) | Select-Object -First 1
    Assert-LauncherUI ($autoAdmin -and $autoAdmin.Visible -and !$autoAdmin.Checked -and !$autoAdmin.Enabled) '旧配置在快捷键分组显示自动授权选项，默认关闭'
    $enable = Get-LauncherField $settings 'enable'
    $adminHint = Get-LauncherField $settings 'adminShotHint'
    $enable.Checked = $true
    Assert-LauncherUI ($autoAdmin.Enabled -and $adminHint.Text.Contains('授权') -and $autoAdmin.Top -ge $enable.Bottom -and
        $adminHint.Top -ge $autoAdmin.Bottom -and $shot.Top -ge $adminHint.Bottom) '启用全局快捷键后显示授权说明，不遮挡截图键'
    $autoAdmin.Checked = $true
    $small.PerformClick()
    Assert-LauncherUI ($small.Checked -and $shot.Font.SizeInPoints -lt $normal -and $header.Font.Equals($shot.Font) -and
        $menu.Font.SizeInPoints -eq $normal -and (Get-FileHash $ini).Hash -eq $before) '小号即时预览，未保存时托盘和文件不变'
    $large.PerformClick()
    $larger = $shot.Font.SizeInPoints
    $extra.PerformClick()
    Assert-LauncherUI (([Windows.Forms.TextRenderer]::MeasureText($autoAdmin.Text, $autoAdmin.Font).Width -lt
        $autoAdmin.Width - 51 * $autoAdmin.DeviceDpi / 96) -and $adminHint.PreferredWidth -le $adminHint.Width) '特大字号下授权开关与提示均可完整显示'
    $enable.Checked = $false
    Assert-LauncherUI (!$autoAdmin.Enabled -and $autoAdmin.Checked -and !$file.Read().AutoElevateScreenshotHotKey) '暂停全局快捷键保留授权草稿，不提前落盘'
    Assert-LauncherUI ($larger -gt $normal -and $shot.Font.SizeInPoints -gt $larger -and $extra.Right -le $sizes.Width) '大号和特大逐档放大'
    Select-ShortcutEditor $shot
    Send-ShortcutKey $shot 'Back'
    Assert-LauncherUI ($shot.Text -eq '' -and (Get-FileHash $ini).Hash -eq $before) 'Backspace 清除截图键草稿，不提前落盘'
    Set-LauncherKey $shot 'Control, Alt, S'
    $save.PerformClick()
    Assert-LauncherUI ($status.Text -like '*相同*' -and (Get-FileHash $ini).Hash -eq $before) '拦截重复组合键'
    Assert-LauncherUI ($aboutButton.Visible -and $status.Visible -and !$aboutButton.Bounds.IntersectsWith($status.Bounds)) '快捷键提示不覆盖关于入口'
    $aboutButton.PerformClick()
    Assert-LauncherUI ($about.Visible -and !$save.Visible -and $author.Visible -and $repo.Visible -and
        $author.Text -eq 'xudaxia666' -and $author.Url -ceq 'https://github.com/xudaxia666' -and
        $repo.Url -ceq 'https://github.com/xudaxia666/Moying' -and $repo.Bottom -le $about.Height -and
        $about.AccessibleName.Contains($assembly.GetName().Version.ToString(3))) '关于页显示版本、作者主页与公开仓库链接'
    Assert-TitleBarPaint $header '关于墨影'
    (Get-LauncherField $header 'back').PerformClick()
    Assert-LauncherUI ($keys.Expanded -and $shot.Text -eq 'Ctrl+Alt+S' -and $status.Text -like '*相同*' -and
        $extra.Checked -and $about.Font.Equals($shot.Font)) '返回设置后保留校验反馈和字号草稿'
    Set-LauncherKey $shot 'Control, Shift, Q'
    $record.PerformClick()
    Set-LauncherKey $fps 'Down'
    $path.Text = 'relative'
    $aboutButton.PerformClick()
    Set-LauncherKey $window 'Escape'
    Assert-LauncherUI ($settings.Visible -and $record.Expanded -and $fps.Value -eq 60 -and $path.Text -eq 'relative' -and
        (Get-FileHash $ini).Hash -eq $before) 'Esc 从关于页返回原分组，未保存的草稿不丢失、不落盘'
    $tray.PerformClick()
    $save.PerformClick()
    Assert-LauncherUI ($status.Text -like '*完整*' -and $path.Visible -and $fps.Value -eq 60 -and
        (Get-FileHash $ini).Hash -eq $before) '目录无效时展开出错分组且保留草稿'
    $path.Text = Join-Path $work '录屏'
    $tray.PerformClick()
    Assert-LauncherUI ($tray.Expanded -and !$record.Expanded -and !$shot.Visible -and $fps.Value -eq 60 -and $shot.Text -eq 'Ctrl+Shift+Q') '跨组切换保留编辑值'
    (Get-LauncherField $settings 'cancelButton').PerformClick()
    Assert-LauncherUI ($open.Font.SizeInPoints -eq $normal -and (Get-FileHash $ini).Hash -eq $before) '取消还原字号且不写入'
    $open.PerformClick()
    Assert-LauncherUI ($standard.Checked -and $shot.Font.SizeInPoints -eq $normal) '重开设置恢复已保存字号'
    $small.PerformClick()
    Assert-LauncherUI ($keys.Expanded -and $shot.Text -eq 'Ctrl+Alt+A' -and $fps.Value -eq 30 -and $path.Text -eq $work -and
        !$autoAdmin.Checked) '取消后重新读入，未保存的授权偏好不生效'
    $record.PerformClick()
    $path.Text = Join-Path $work '新目录'
    Set-LauncherKey $fps 'Down'
    Set-LauncherKey (Get-LauncherField $settings 'windowFrameRate') 'Down'
    (Get-LauncherField $settings 'autoCopyVideo').Checked = $true
    $tray.PerformClick()
    (Get-LauncherField $settings 'tip').Checked = $false
    $keys.PerformClick()
    Set-LauncherKey $shot 'Control, Shift, Q'
    $save.PerformClick()
    $after = $file.Read()
    Assert-LauncherUI ($status.Text -eq '设置已保存' -and $after.Fps -eq 60 -and $after.WindowFrameRate -eq 'Fixed' -and
        $after.ScreenshotKey -eq 'Ctrl+Shift+Q' -and $after.AutoCopyVideo -and !$after.RunTip -and
        $after.Screenshot.ShapeWidth -eq 7 -and $after.Folder -eq $path.Text -and (Select-String -Path $ini -Pattern 'Preserve=hello' -Quiet)) '跨组提交与其它配置保留'
    Assert-LauncherUI ([int]$after.UiFontSize -eq 13 -and $after.Screenshot.TextSize -eq 26 -and $after.Screenshot.Watermark.FontSize -eq 42 -and
        (Get-FileHash "$ini.bak").Hash -eq $before) '保存小号并备份，保留标注和水印字号'
    (Get-LauncherField $header 'back').PerformClick()
    Assert-LauncherUI ($open.Font.SizeInPoints -lt $normal -and $open.Font.Equals($menu.Font)) '首页与托盘跟随已保存字号'
    Assert-LauncherUI (!$author.Visible) '返回主界面后隐藏署名'
    Assert-LauncherUI ($open.Visible -and (Get-LauncherField $window 'files').Detail -eq $after.Folder) '返回后更新录屏目录'
    $traySettings = (Get-LauncherField $window 'menu').Items | Where-Object { $_.Text -eq '通用设置…' }
    $traySettings.PerformClick()
    Assert-LauncherUI ($settings.Visible -and $shot.Text -eq $after.ScreenshotKey -and $fps.Value -eq 60 -and $small.Checked) '托盘进入设置回显'
    $saved = [IO.File]::ReadAllText($ini)
    $extra.PerformClick()
    $save.PerformClick()
    Assert-LauncherUI ($status.Text -eq '设置已保存' -and
        [IO.File]::ReadAllText($ini) -ceq $saved.Replace('UiFontSize=13', 'UiFontSize=18') -and
        [int]$file.Read().UiFontSize -eq 18) '只调字号时只修改对应的配置项'

    # 用合成长图检查最宽的数值和单位，不读取桌面也不写出标注图片。
    $blank = [Drawing.Bitmap]::new(800, 1200)
    $document = $null
    try {
        # 只构造两个入口的初始布局，不显示窗体，避免在尺寸回归中启动 OCR 和翻译。
        $textType = $assembly.GetType('NTLauncher.CaptureTextForm')
        foreach ($size in [Enum]::GetValues($assembly.GetType('NTLauncher.UiFontSize'))) {
            $extract = $translate = $null
            try {
                $extract = [Activator]::CreateInstance($textType, @($blank, $false, $size))
                $translate = [Activator]::CreateInstance($textType, @($blank, $true, $size))
                Assert-LauncherUI ($extract.Size -eq $translate.Size -and $translate.Size -eq $translate.MinimumSize -and
                    (Get-LauncherField $extract 'imagePane').Bounds -eq (Get-LauncherField $translate 'originalPane').Bounds -and
                    (Get-LauncherField $extract 'originalPane').Bounds -eq (Get-LauncherField $translate 'resultPane').Bounds) "$size 取字、翻译初始窗口和两栏对齐"
                $ocr = Get-LauncherField $extract 'ocrLabel'
                Assert-LauncherUI ($ocr.Width -ge $ocr.PreferredWidth) "$size 本地识别提示保持单行"
                foreach ($view in $extract, $translate) {
                    $field = if ($view -eq $extract) { 'original' } else { 'result' }
                    $body = Get-LauncherField $view $field
                    Assert-LauncherUI ($body.Height -ge 0.68 * $view.ClientSize.Height) "$size $field 正文高度至少占客户区 68%"
                    $initial = $body.Bounds
                    $source = Get-LauncherField $view 'original'
                    $source.Text = '校对内容'
                    $toggle = $view.GetType().GetMethod('ToggleReadingLayout', $flags)
                    $toggle.Invoke($view, @())
                    Assert-LauncherUI ($body.Width -gt 1.9 * $initial.Width -and $source.Text -eq '校对内容') "$size $field 单栏保留校对文字"
                    $toggle.Invoke($view, @())
                    Assert-LauncherUI ($body.Bounds -eq $initial -and $source.Text -eq '校对内容') "$size $field 恢复双栏"
                }
            }
            finally {
                if ($extract) { $extract.Dispose() }
                if ($translate) { $translate.Dispose() }
            }
        }
        $editorType = $assembly.GetType('NTLauncher.RecordingAreaForm')
        $toolType = $assembly.GetType('NTLauncher.ScreenshotTool')
        $document = [Activator]::CreateInstance($editorType, $flags, $null, @($blank, $after.Screenshot, $sizes.Value), $null)
        $document.Opacity = 0
        $document.ShowInTaskbar = $false
        $document.Show()
        $document.Size = $document.MinimumSize
        $use = $editorType.GetMethod('Use', $flags)
        $use.Invoke($document, @([Enum]::Parse($toolType, 'Watermark'), $false))
        $opacity = Get-LauncherField $document 'watermarkTransparency'
        $opacity.SetValue(100, '100%')
        $percent = Get-LauncherField $opacity 'value'
        $bar = Get-LauncherField $document 'annotationBar'
        Assert-LauncherUI ($bar.Right -le $document.ClientSize.Width -and $opacity.Right -le $bar.Width -and
            $percent.Width -ge $percent.PreferredWidth -and $percent.Height -ge $percent.PreferredHeight) '特大字号下窄窗口完整显示水印透明度'
        $use.Invoke($document, @([Enum]::Parse($toolType, 'Mosaic'), $false))
        (Get-LauncherField $document 'strokeSlider').Value = 128
        $diameter = Get-LauncherField $document 'strokeValue'
        Assert-LauncherUI ($diameter.Text -eq '128 px' -and $diameter.Width -ge $diameter.PreferredWidth) '马赛克最大直径和单位保持单行'

        # 只展示合成的候选区域，检查最窄状态下核对提示和两个按钮能否同时显示。
        $review = [Activator]::CreateInstance($assembly.GetType('NTLauncher.PrivacyRedaction+ReviewForm'), @($blank, $document.Font))
        try {
            $review.Opacity = 0
            $review.Show()
            $review.Size = $review.MinimumSize
            $candidate = $assembly.GetType('NTLauncher.PrivacyRedaction+Candidate')
            $items = [Array]::CreateInstance($candidate, 3)
            $kinds = @('手机号', '邮箱', '身份证样式')
            for ($i = 0; $i -lt $items.Length; $i++) {
                $items[$i] = [Activator]::CreateInstance($candidate, @($kinds[$i], [Drawing.Rectangle]::new(20, 40 * $i, 180, 30)))
            }
            $review.Display($items)
            $hint = Get-LauncherField $review 'status'
            $apply = Get-LauncherField $review 'apply'
            Assert-LauncherUI ($hint.Height -ge $hint.GetPreferredSize([Drawing.Size]::new($hint.Width, 0)).Height -and
                $hint.Right -le $apply.Left -and $apply.Right -le $review.CancelButton.Left -and
                $review.CancelButton.Right -le $review.ClientSize.Width -and $apply.Enabled) '特大字号下隐私预览完整显示核对提示和操作'
        }
        finally { $review.Dispose() }
    }
    finally {
        if ($document) { $document.Dispose() }
        $blank.Dispose()
    }
    $large.PerformClick()
    (Get-LauncherField $header 'back').PerformClick()
    Assert-LauncherUI ($open.Font.SizeInPoints -gt $larger) '返回首页放弃后续未保存的调整'
    $open.PerformClick()
    $tray.PerformClick()
    $tray.PerformClick()
    Assert-LauncherUI ($tray.Expanded -and $save.Bottom -le $settings.Height -and $aboutButton.Visible -and
        $aboutButton.Top -ge (Get-LauncherField $settings 'scrolling').Bottom) '重复点击当前导航保留分组及固定底栏'
    Assert-TitleBarPaint $header '切换设置分组'
    (Get-LauncherField $header 'back').PerformClick()
    Assert-TitleBarPaint $header '返回首页'
    (Get-LauncherField $header 'minimize').PerformClick()
    Assert-LauncherUI ($window.WindowState -eq 'Minimized') '最小化'
    $traySettings.PerformClick()
    Assert-LauncherUI ($window.WindowState -eq 'Normal' -and $keys.Expanded) '托盘恢复窗口'
    Assert-TitleBarPaint $header '恢复后展开快捷键'
    (Get-LauncherField $header 'back').PerformClick()
    if ($CheckCapture) {
        # Windows 的启动显示指令只影响首次显示。两个入口分别用新进程验证。
        foreach ($action in 'Extract','Translate') {
            $start = [Diagnostics.ProcessStartInfo]::new([Environment]::ProcessPath)
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $start.WindowStyle = 'Hidden'
            foreach ($item in @('-NoProfile','-NonInteractive','-STA','-File',$PSCommandPath,
                '-ProgramDirectory',(Split-Path $binary),'-FirstTextWindow',$action)) {
                $start.ArgumentList.Add($item)
            }
            $child = [Diagnostics.Process]::Start($start)
            try {
                Assert-LauncherUI ($child.WaitForExit(15000) -and $child.ExitCode -eq 0) "隐藏启动 $action 首次和再次显示"
            }
            finally { $child.Dispose() }
        }
        # 仅验证进入和取消，选区内容不写入剪贴板或文件，不开始录制。
        foreach ($pair in @(@('shotTile','Screenshot'), @('recordTile','Recording'))) {
            (Get-LauncherField $window $pair[0]).PerformClick()
            $picker = Get-LauncherField $window 'picker'
            Assert-LauncherUI ($picker.Visible -and $picker.GetType().GetProperty('Mode', $flags).GetValue($picker).ToString() -eq $pair[1]) "进入 $($pair[1])"
            Assert-LauncherUI ((Get-LauncherField $picker 'modeBar').Font.Equals($status.Font) -and
                (Get-LauncherField $picker 'screenshotSettings').TextSize -eq 26) '选区工具条跟随字体，截图标注字号不变'
            $picker.Close()
            [Windows.Forms.Application]::DoEvents()
            Assert-LauncherUI ($open.Visible) '取消选区返回首页'
        }
    }
    (Get-LauncherField $header 'close').PerformClick()
    Assert-LauncherUI (!$window.Visible -and !$window.IsDisposed) '关闭收至托盘'
    if ($CheckCapture) {
        foreach ($shadow in $false, $true) {
            (Get-LauncherField $window 'trayShot').PerformClick()
            $picker = Get-LauncherField $window 'picker'
            try {
                $origin = $picker.PointToClient([Windows.Forms.Screen]::PrimaryScreen.Bounds.Location)
                Send-SelectionDrag $picker $picker ($origin.X + 120) ($origin.Y + 80) ($origin.X + 360) ($origin.Y + 200)
                $canvas = Get-LauncherField $picker 'editing'
                (Get-LauncherField $picker 'shade').Checked = $shadow
                if ($shadow) {
                    # 拖到屏幕左上角，阴影可以超出屏幕，但正文不能被推离原位。
                    Send-SelectionDrag $canvas $picker 10 10 ($origin.X + 10) ($origin.Y + 10)
                }
                $expected = $canvas.RectangleToScreen($canvas.ClientRectangle)
                if ($shadow) {
                    Assert-LauncherUI ($expected.Location -eq [Windows.Forms.Screen]::PrimaryScreen.Bounds.Location) '移动选区到屏幕左上角'
                    $pad = $assembly.GetType('NTLauncher.ImageFinish').GetField('ShadowPadding').GetRawConstantValue()
                    $expected.Inflate($pad, $pad)
                }
                Assert-PinnedCapture $picker $expected "原位贴图 阴影=$shadow"
            }
            finally { $picker.Dispose() }
        }
        # 用合成长图走编辑器的钉图入口，验证整张图能放进显示器工作区。
        $area = [Windows.Forms.Screen]::FromPoint([Windows.Forms.Cursor]::Position).WorkingArea
        $sample = [Drawing.Bitmap]::new(240, $area.Height * 2)
        [void]$type.GetMethod('EditLongScreenshot', $flags).Invoke($window, @($sample, $null))
        $editor = Get-LauncherField $window 'longEditor'
        try {
            [Windows.Forms.Application]::DoEvents()
            $canvas = Get-LauncherField $editor 'editing'
            $left = $canvas.PointToScreen([Drawing.Point]::Empty).X
            Assert-PinnedCapture $editor ([Drawing.Rectangle]::new($left, $area.Top, 120, $area.Height)) '长图原位适屏'
        }
        finally { $editor.Dispose() }
    }
    $window.Dispose()
    $window = [Activator]::CreateInstance($type, $flags, $null, @($false), $null)
    $settings = Get-LauncherField $window 'settings'
    $settings.GetType().GetField('startup', $flags).SetValue($settings, $registry)
    $window.Opacity = 0
    $window.ShowInTaskbar = $false
    $window.Show()
    (Get-LauncherField $window 'settingsTab').PerformClick()
    Assert-LauncherUI ([int]$settings.PreviewFontSize -eq 18 -and $window.Font.SizeInPoints -gt $larger) '重建窗口后读回特大字号'

    foreach ($name in 'shot','record','pause','search','copyColor') {
        $editor = Get-LauncherField $settings $name
        Select-ShortcutEditor $editor
        Send-ShortcutKey $editor 'Back'
        Assert-LauncherUI ($editor.Text -eq '') "Backspace 清除 $($editor.AccessibleName)"
        Send-ShortcutKey $editor 'F19'
        Assert-LauncherUI ($editor.Text -eq 'F19') "重新录入 $($editor.AccessibleName)"
        Send-ShortcutKey $editor 'Delete'
    }
    (Get-LauncherField $settings 'commit').PerformClick()
    $cleared = $file.Read()
    Assert-LauncherUI ((Get-LauncherField $settings 'feedback').Text -eq '设置已保存' -and $cleared.ScreenshotKey -eq '' -and
        $cleared.RecordKey -eq '' -and $cleared.PauseKey -eq '' -and $cleared.SearchKey -eq '' -and $cleared.Screenshot.CopyColorKey.Empty) '五个快捷键清空后保存并读回空值'

    # 模拟打开设置后外部程序修改同一项，失败时保留预览并避免覆盖磁盘版本。
    $edited = [IO.File]::ReadAllText($ini).Replace('UiFontSize=18', 'UiFontSize=16')
    [IO.File]::WriteAllText($ini, $edited)
    (Get-LauncherField $settings 'fontSize').Controls[0].PerformClick()
    (Get-LauncherField $settings 'commit').PerformClick()
    Assert-LauncherUI ((Get-LauncherField $settings 'feedback').Text -like '*刚被修改*' -and
        [int]$settings.PreviewFontSize -eq 13 -and [int]$file.Read().UiFontSize -eq 16 -and
        [int](Get-LauncherField $window 'prefs').UiFontSize -eq 18) '字号冲突不覆盖外部修改或提交未保存的预览'
    foreach ($bad in @('15', '0', '18px', 'Small', '999999999999', '')) {
        [IO.File]::WriteAllText($ini, $edited.Replace('UiFontSize=16', "UiFontSize=$bad"))
        Assert-LauncherUI ([int]$file.Read().UiFontSize -eq 14) "无效字号 [$bad] 回退到标准"
    }
}
finally {
    if ($window) { $window.Dispose() }
    [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY', $oldBase)
    [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($keyPath, $false)
    if ((Resolve-Path -LiteralPath $work).Path -eq (Join-Path $temp "Moying-ui-$id")) {
        Remove-Item -LiteralPath $work -Force -Recurse
    }
}
