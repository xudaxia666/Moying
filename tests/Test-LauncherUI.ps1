#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$ProgramDirectory,
    [switch]$CheckCapture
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
function Set-LauncherKey($control, [System.Windows.Forms.Keys]$chord) {
    $message = [System.Windows.Forms.Message]::new()
    [void]$control.GetType().GetMethod('ProcessCmdKey', $flags).Invoke($control, @($message, $chord))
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
    [void]$shot.Focus()
    Set-LauncherKey $shot 'Back'
    Assert-LauncherUI ($settings.ActiveEditor -eq $shot -and $shot.Text -eq '') '键帽焦点与清除'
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
    Assert-LauncherUI ($keys.Expanded -and $shot.Text -eq 'Ctrl+Alt+S' -and $status.Text -like '*相同*') '返回设置后保留校验反馈'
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
    $open.PerformClick()
    Assert-LauncherUI ($keys.Expanded -and $shot.Text -eq 'Ctrl+Alt+A' -and $fps.Value -eq 30 -and $path.Text -eq $work) '取消后重新读入'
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
    (Get-LauncherField $header 'back').PerformClick()
    Assert-LauncherUI (!$author.Visible) '返回主界面后隐藏署名'
    Assert-LauncherUI ($open.Visible -and (Get-LauncherField $window 'files').Detail -eq $after.Folder) '返回后更新录屏目录'
    $traySettings = (Get-LauncherField $window 'menu').Items | Where-Object { $_.Text -eq '通用设置…' }
    $traySettings.PerformClick()
    Assert-LauncherUI ($settings.Visible -and $shot.Text -eq $after.ScreenshotKey -and $fps.Value -eq 60) '托盘进入设置回显'
    $tray.PerformClick()
    $tray.PerformClick()
    Assert-LauncherUI (!$tray.Expanded -and $save.Bottom -le $settings.Height -and $aboutButton.Visible -and
        $aboutButton.Top -ge (Get-LauncherField $settings 'scrolling').Bottom) '折叠后保留关于和保存入口'
    Assert-TitleBarPaint $header '设置全部折叠'
    (Get-LauncherField $header 'back').PerformClick()
    Assert-TitleBarPaint $header '返回首页'
    (Get-LauncherField $header 'minimize').PerformClick()
    Assert-LauncherUI ($window.WindowState -eq 'Minimized') '最小化'
    $traySettings.PerformClick()
    Assert-LauncherUI ($window.WindowState -eq 'Normal' -and $keys.Expanded) '托盘恢复窗口'
    Assert-TitleBarPaint $header '恢复后展开快捷键'
    (Get-LauncherField $header 'back').PerformClick()
    if ($CheckCapture) {
        # 仅验证进入和取消，选区内容不写入剪贴板或文件，不开始录制。
        foreach ($pair in @(@('shotTile','Screenshot'), @('recordTile','Recording'))) {
            (Get-LauncherField $window $pair[0]).PerformClick()
            $picker = Get-LauncherField $window 'picker'
            Assert-LauncherUI ($picker.Visible -and $picker.GetType().GetProperty('Mode', $flags).GetValue($picker).ToString() -eq $pair[1]) "进入 $($pair[1])"
            $picker.Close()
            [Windows.Forms.Application]::DoEvents()
            Assert-LauncherUI ($open.Visible) '取消选区返回首页'
        }
    }
    (Get-LauncherField $header 'close').PerformClick()
    Assert-LauncherUI (!$window.Visible -and !$window.IsDisposed) '关闭收至托盘'
}
finally {
    if ($window) { $window.Dispose() }
    [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY', $oldBase)
    [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($keyPath, $false)
    if ((Resolve-Path -LiteralPath $work).Path -eq (Join-Path $temp "Moying-ui-$id")) {
        Remove-Item -LiteralPath $work -Force -Recurse
    }
}
