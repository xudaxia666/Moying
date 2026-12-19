#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$ProgramDirectory,
    [switch]$CheckCapture,
    [string]$TestPipe,
    [string]$TestKey
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
$binary = (Resolve-Path -LiteralPath (Join-Path $ProgramDirectory 'Moying.dll')).Path
$assembly = [Reflection.Assembly]::LoadFrom($binary)
$workerType = $assembly.GetType('NTLauncher.ElevatedScreenshotHotKey', $true)
$keyType = $assembly.GetType('NTLauncher.Shortcut', $true)
$static = [Reflection.BindingFlags]'NonPublic,Static'
$instance = [Reflection.BindingFlags]'NonPublic,Instance'

# 两端都运行在普通权限的独立 PowerShell 进程中。仅替换提权启动方式，使用产品的管道、系统注册和消息循环。
if ($TestPipe) {
    $key = [Activator]::CreateInstance($keyType, @([NTLauncher.KeyModifiers]::None, [Windows.Forms.Keys]$TestKey))
    $workerType.GetMethod('Serve', $static).Invoke($null, @($TestPipe, $key))
    exit 0
}
if ($CheckCapture) {
    Add-Type -AssemblyName UIAutomationClient
    # WinForms SendKeys 不支持 F23，用 Windows 输入队列验证注册、跨进程通知和选区打开的完整链路。
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class TestMoyingInput {
    [StructLayout(LayoutKind.Explicit, Size=40)]
    private struct Input {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public ushort key;
        [FieldOffset(12)] public uint flags;
    }
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] data, int size);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    public static bool PressF23(IntPtr window) {
        if (IntPtr.Size != 8 || GetForegroundWindow() != window) { return false; }
        var down = new Input { type = 1, key = 0x86 };
        var up = down;
        up.flags = 2;
        return SendInput(2, new[] { down, up }, Marshal.SizeOf<Input>()) == 2;
    }
}
'@
}

function Assert-HotKeyTest([bool]$ok, [string]$message) {
    if (!$ok) { throw "未通过 $message" }
    Write-Output "通过 $message"
}
function Get-HotKeyField($owner, [string]$name) {
    $owner.GetType().GetField($name, $instance).GetValue($owner)
}
function Wait-HotKeyCondition([scriptblock]$condition) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        [Windows.Forms.Application]::DoEvents()
        if (& $condition) { return $true }
        Start-Sleep -Milliseconds 20
    } while ($watch.ElapsedMilliseconds -lt 10000)
    return $false
}
function New-TestWorkerConnection($shortcut) {
    $name = [Guid]::NewGuid().ToString('N')
    $start = [Diagnostics.ProcessStartInfo]::new([Environment]::ProcessPath)
    $start.CreateNoWindow = $true
    $start.UseShellExecute = $false
    foreach ($item in @('-NoProfile','-NonInteractive','-STA','-File',$PSCommandPath,
        '-ProgramDirectory',(Split-Path $binary),'-TestPipe',$name,'-TestKey',$shortcut.ToString())) {
        $start.ArgumentList.Add($item)
    }
    return $workerType.GetMethod('ConnectAsync', $static).Invoke($null, @($shortcut, $name, $start))
}
function New-TestWorker {
    $connection = New-TestWorkerConnection $registry.ScreenshotKey
    return $connection.GetAwaiter().GetResult()
}
function Start-TestListener {
    $worker = New-TestWorker
    $registry.EnableElevated($worker)
    $formType.GetMethod('RefreshHome', $instance).Invoke($form, @())
    return $formType.GetMethod('ListenForAdminShotAsync', $instance).Invoke($form, @($worker))
}
function Test-KeyAvailable([Windows.Forms.Keys]$key) {
    if (![NTLauncher.HotKey]::RegisterHotKey([IntPtr]::Zero, 111, [NTLauncher.KeyModifiers]::NoRepeat, $key)) { return $false }
    [void][NTLauncher.HotKey]::UnregisterHotKey([IntPtr]::Zero, 111)
    return $true
}
function Test-Selection([string]$where) {
    if (!$CheckCapture) { return }
    $form.Activate()
    [System.Windows.Automation.AutomationElement]::FromHandle($form.Handle).SetFocus()
    if (!(Wait-HotKeyCondition { [TestMoyingInput]::GetForegroundWindow() -eq $form.Handle })) {
        throw '测试窗口未取得焦点，不发送按键'
    }
    # 仅发送已被本次测试占用的 F23。截图选区一出现便取消，不写剪贴板或图片文件。
    if (![TestMoyingInput]::PressF23($form.Handle)) { throw '未能向隔离窗口发送 F23' }
    Assert-HotKeyTest (Wait-HotKeyCondition { (Get-HotKeyField $form 'picker').Visible }) "$where 按键弹出选区"
    $picker = Get-HotKeyField $form 'picker'
    Assert-HotKeyTest ($picker.GetType().GetProperty('Mode', $instance).GetValue($picker).ToString() -eq 'Screenshot') "$where 仅触发截图"
    $picker.Close()
    [Windows.Forms.Application]::DoEvents()
}

$id = [Guid]::NewGuid().ToString('N')
$temp = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path
$work = Join-Path $temp "Moying-hotkey-$id"
$testStartupPath = "Software\Moying-hotkey-$id"
$oldContext = [Threading.SynchronizationContext]::Current
$oldBase = [AppContext]::BaseDirectory
$form = $null
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $ini = Join-Path $work 'config.ini'
    Set-Content -LiteralPath $ini -Encoding utf8BOM -Value @'
[General]
EnableHotKey=true
EnableScreenShot=true
HotKey=F23
[Recording]
HotKey=F22
PauseHotKey=F21
'@
    $before = (Get-FileHash $ini).Hash
    [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY', $work + '\')
    $formType = $assembly.GetType('NTLauncher.Form1', $true)
    $form = [Activator]::CreateInstance($formType, $instance, $null, @($false), $null)
    $form.Opacity = 0
    $form.ShowInTaskbar = $false
    $form.Show()
    [Windows.Forms.Application]::DoEvents()
    $registry = Get-HotKeyField $form 'shortcuts'
    $menu = Get-HotKeyField $form 'trayAdminShot'
    Assert-HotKeyTest ($menu.Enabled -and !$menu.Checked -and $registry.ScreenshotKey.ToString() -eq 'F23' -and
        !(Get-HotKeyField $form 'hotkeyError')) '普通启动仅注册配置键，管理员选项默认关闭'
    # 实际请求必须直达图形程序，不从 cmd、PowerShell 或 dotnet 控制台宿主中转。
    $pipeName = [Guid]::NewGuid().ToString('N')
    $info = $workerType.GetMethod('CreateStartInfo', $static).Invoke($null, @($registry.ScreenshotKey, $pipeName))
    Assert-HotKeyTest ($info.UseShellExecute -and $info.Verb -eq 'runas' -and
        $info.FileName -eq (Join-Path $work 'Moying.exe') -and
        ($info.ArgumentList -join ' ') -eq "--screenshot-hotkey $pipeName F23") '只对墨影热键助手请求 Windows 提权'
    $run = $workerType.GetMethod('RunWorker', $static)
    Assert-HotKeyTest ($run.Invoke($null, (,([string[]]@('--screenshot-hotkey','bad','F23')))) -ne 0) '拒绝非法辅助进程参数'
    $aborted = New-TestWorker
    (Get-HotKeyField $aborted 'pipe').Dispose()
    $failed = $false
    try { $registry.EnableElevated($aborted) } catch { $failed = $true }
    Assert-HotKeyTest ($failed -and !$registry.Elevated -and !(Test-KeyAvailable 'F23')) '接手时断线自动回退'
    Test-Selection '普通注册'
    $listener = Start-TestListener
    Assert-HotKeyTest ($menu.Checked -and $registry.Elevated -and !(Test-KeyAvailable 'F23') -and
        !(Test-KeyAvailable 'F22') -and !(Test-KeyAvailable 'F21')) '接手后截图、录屏和暂停仍有注册'
    Test-Selection '辅助进程转发'
    $prefs = Get-HotKeyField $form 'prefs'
    $changed = $prefs.GetType().GetMethod('<Clone>$').Invoke($prefs, @())
    $changed.ScreenshotKey = 'F20'
    $failed = $false
    try { $registry.Apply($changed, [Action]{ throw '模拟写入失败' }) } catch { $failed = $_.Exception.GetBaseException().Message -eq '模拟写入失败' }
    Assert-HotKeyTest ($failed -and $registry.Elevated -and (Test-KeyAvailable 'F20') -and !(Test-KeyAvailable 'F23')) '保存失败保留辅助注册，撤销新键'
    $menu.PerformClick()
    Assert-HotKeyTest ((Wait-HotKeyCondition { $listener.IsCompletedSuccessfully }) -and !$menu.Checked -and
        !$registry.Elevated -and !(Test-KeyAvailable 'F23')) '手动关闭恢复普通注册'
    Test-Selection '关闭后'
    $listener = Start-TestListener
    (Get-HotKeyField $registry.Elevated 'pipe').Dispose()
    $finished = Wait-HotKeyCondition { $listener.IsCompleted -and !$registry.Elevated }
    if ($listener.IsFaulted) { throw $listener.Exception.GetBaseException() }
    Assert-HotKeyTest ($finished -and !$menu.Checked -and !(Test-KeyAvailable 'F23')) "意外断线恢复普通注册 $(Get-HotKeyField $form 'hotkeyError')"
    $listener = Start-TestListener
    $changed.ScreenshotKey = 'F22'
    $changed.RecordKey = 'F23'
    $errors = $registry.Apply($changed, [Action]{})
    Assert-HotKeyTest (!$errors.Count -and !$registry.Elevated -and $registry.ScreenshotKey.ToString() -eq 'F22' -and
        !(Test-KeyAvailable 'F23') -and (Wait-HotKeyCondition { $listener.IsCompletedSuccessfully })) '互换录屏键后收回旧截图键授权'
    $listener = Start-TestListener
    $changed.HotkeysEnabled = $false
    [void]$registry.Apply($changed, [Action]{})
    Assert-HotKeyTest ((Wait-HotKeyCondition { $listener.IsCompletedSuccessfully }) -and !$registry.Elevated -and
        (Test-KeyAvailable 'F22') -and (Test-KeyAvailable 'F23') -and (Test-KeyAvailable 'F21')) '关闭快捷键释放全部注册'
    [void]$registry.Apply($prefs, [Action]{})
    $listener = Start-TestListener
    $form.Dispose()
    Assert-HotKeyTest ((Wait-HotKeyCondition { $listener.IsCompletedSuccessfully }) -and (Test-KeyAvailable 'F23')) '退出主程序结束辅助进程并释放截图键'
    Assert-HotKeyTest ((Get-FileHash $ini).Hash -eq $before) '托盘临时授权不写入配置'

    # 通过真实保存和启动入口验证授权次数。注入的普通权限辅助进程只使用测试按键。
    [Threading.SynchronizationContext]::SetSynchronizationContext([Windows.Forms.WindowsFormsSynchronizationContext]::new())
    $startField = $formType.GetField('startAdminShot', $instance)
    $modeField = $formType.GetField('elevation', $instance)
    $confirmField = $formType.GetField('confirmAdminShot', $instance)
    # 模拟不同登录令牌和提示策略，不修改系统策略，也不代替用户接受 UAC。
    $events = [Collections.Generic.List[string]]::new()
    $decline = [System.Management.Automation.LanguagePrimitives]::ConvertTo({
        param($key)
        $events.Add("confirm-$key")
        return $false
    }, $confirmField.FieldType)
    # 助手是内部类型，预先构造准确的 Windows 取消错误，避免把脚本异常当成用户取消。
    $fromError = [Threading.Tasks.Task].GetMethod('FromException', 1, [type[]]@([Exception])).MakeGenericMethod($workerType)
    $canceled = $fromError.Invoke($null, @([ComponentModel.Win32Exception]::new(1223)))
    $cancelUac = [System.Management.Automation.LanguagePrimitives]::ConvertTo({
        param($key)
        $events.Add("runas-$key")
        return $canceled
    }, $startField.FieldType)
    foreach ($case in @(
        @{ Mode='ConfirmFirst'; Expected='confirm-F23'; Name='拒绝墨影确认后不发起提权' }
        @{ Mode='RequestWindows'; Expected='runas-F23'; Name='系统提示策略只请求一次 UAC，取消后保留普通截图键' }
        @{ Mode='AlreadyAdministrator'; Expected=''; Name='已提升时沿用原注册，不启动第二个管理员进程' }
        @{ Mode='ConfirmFirst'; NoKey=$true; Expected=''; Name='没有可用截图键时不询问也不提权' }
    )) {
        $events.Clear()
        $form = [Activator]::CreateInstance($formType, $instance, $null, @($true), $null)
        $prefs = Get-HotKeyField $form 'prefs'
        $prefs.AutoElevateScreenshotHotKey = $true
        if ($case.NoKey) { $prefs.ScreenshotKey = '' }
        $modeField.SetValue($form, [Enum]::Parse($modeField.FieldType, $case.Mode))
        $confirmField.SetValue($form, $decline)
        $startField.SetValue($form, $cancelUac)
        $form.Show()
        $done = Wait-HotKeyCondition { !(Get-HotKeyField $form 'requestingAdminShot') }
        $menu = Get-HotKeyField $form 'trayAdminShot'
        $alreadyAdmin = $case.Mode -eq 'AlreadyAdministrator'
        Assert-HotKeyTest ($done -and !$form.Visible -and ($events -join ',') -eq $case.Expected -and
            $menu.Checked -eq $alreadyAdmin -and $menu.Enabled -eq (!$alreadyAdmin -and !$case.NoKey) -and
            (Test-KeyAvailable 'F23') -eq [bool]$case.NoKey -and (Get-FileHash $ini).Hash -eq $before) $case.Name
        $form.Dispose()
        [Windows.Forms.Application]::DoEvents()
    }
    $requests = [Collections.Generic.List[string]]::new()
    $factory = [System.Management.Automation.LanguagePrimitives]::ConvertTo({
        param($key)
        $requests.Add($key.ToString())
        New-TestWorkerConnection $key
    }, $startField.FieldType)
    foreach ($silent in @($false, $true)) {
        $form = [Activator]::CreateInstance($formType, $instance, $null, @($silent), $null)
        $form.Opacity = 0
        $form.ShowInTaskbar = $false
        $startField.SetValue($form, $factory)
        if ($silent) {
            $modeField.SetValue($form, [Enum]::Parse($modeField.FieldType, 'ConfirmFirst'))
            $confirmField.SetValue($form, [System.Management.Automation.LanguagePrimitives]::ConvertTo({
                param($key)
                $requests.Add("confirm-$key")
                return $true
            }, $confirmField.FieldType))
        }
        $settings = Get-HotKeyField $form 'settings'
        $startup = [Activator]::CreateInstance($assembly.GetType('NTLauncher.StartupRegistration'),
            @([string](Join-Path $work 'Moying.exe'), $testStartupPath))
        $settings.GetType().GetField('startup', $instance).SetValue($settings, $startup)
        # 最终隐藏也可能已经闪过主界面，须从启动前记录每一次可见状态。
        $appearances = [Collections.Generic.List[bool]]::new()
        $form.add_VisibleChanged({ if ($form.Visible) { $appearances.Add($true) } })
        $form.Show()
        [Windows.Forms.Application]::DoEvents()
        $registry = Get-HotKeyField $form 'shortcuts'
        $menu = Get-HotKeyField $form 'trayAdminShot'
        if ($silent) {
            Assert-HotKeyTest ((Wait-HotKeyCondition { $menu.Checked }) -and $form.IsHandleCreated -and
                !$form.Visible -and !$appearances.Count -and ($requests -join ',') -eq 'F23,confirm-F23,F23') '托盘启动不闪现主窗口，同意后才申请授权'
        } else {
            Assert-HotKeyTest ($form.Visible -and $appearances.Count -eq 1) '普通启动正常显示主窗口'
        }
        $formType.GetMethod('ShowPage', $instance).Invoke($form, @($true))
        [Windows.Forms.Application]::DoEvents()
        $admin = Get-HotKeyField $settings 'autoAdminShot'
        $save = Get-HotKeyField $settings 'commit'
        $file = Get-HotKeyField $form 'settingsFile'
        if (!$silent) {
            $admin.Checked = $true
            Assert-HotKeyTest ($requests.Count -eq 0 -and !$file.Read().AutoElevateScreenshotHotKey) '编辑开关时不提前授权'
            $save.PerformClick()
            $active = Wait-HotKeyCondition { !(Get-HotKeyField $form 'requestingAdminShot') }
            if (!$menu.Checked) {
                Write-Output "saved=$($file.Read().AutoElevateScreenshotHotKey) requested=$($requests.Count) completed=$active key=$($registry.ScreenshotKey) feedback=$((Get-HotKeyField $settings 'feedback').Text) context=$([Threading.SynchronizationContext]::Current)"
            }
            Assert-HotKeyTest ($file.Read().AutoElevateScreenshotHotKey -and $menu.Checked -and $requests.Count -eq 1) '保存长期偏好后只请求一次授权'
            $menu.PerformClick()
            $save.PerformClick()
            Assert-HotKeyTest (!$registry.Elevated -and $file.Read().AutoElevateScreenshotHotKey -and
                $requests.Count -eq 1) '托盘临时关闭不改变偏好，重复保存不触发授权'
        } else {
            Assert-HotKeyTest ($form.Visible -and $settings.Visible -and $appearances.Count -eq 1 -and
                $admin.Checked -and $menu.Checked -and ($requests -join ',') -eq 'F23,confirm-F23,F23') '托盘首次打开设置仍保持显示，不重复授权'
            $admin.Checked = $false
            $save.PerformClick()
            Assert-HotKeyTest (!$file.Read().AutoElevateScreenshotHotKey -and !$menu.Checked -and !$registry.Elevated -and
                !(Test-KeyAvailable 'F23')) '关闭并保存后恢复普通截图键'
        }
        $form.Dispose()
        [Windows.Forms.Application]::DoEvents()
    }
}
finally {
    if ($form) { $form.Dispose() }
    [Threading.SynchronizationContext]::SetSynchronizationContext($oldContext)
    [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($testStartupPath, $false)
    [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY', $oldBase)
    if ((Resolve-Path -LiteralPath $work).Path -eq (Join-Path $temp "Moying-hotkey-$id")) {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
