#requires -Version 7.4
$ErrorActionPreference = 'Stop'
$id = [Guid]::NewGuid().ToString('N')
$tempRoot = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path
$work = Join-Path $tempRoot "Moying-test-$id"
$registryPath = "Software\Moying-test-$id"
$valueName = '墨影'
$legacyName = 'QQSSL_NTLauncher'
$registry = $null
$created = $false

function Assert-LauncherTest([bool] $condition, [string] $name) {
    if (!$condition) { throw "未通过 $name" }
    Write-Output "通过 $name"
}

function Invoke-LauncherBuild([string] $action, [string[]] $options) {
    dotnet $action $project -c Release -r win-x64 --no-self-contained -p:Platform=x64 @options
    if ($LASTEXITCODE -ne 0) { throw "dotnet $action 失败" }
}

try {
    # 只在独立项目、输出目录和临时注册表子项中验证，不运行托盘或操作真实 Run 项。
    $source = Join-Path $PSScriptRoot '..\NTLauncher'
    New-Item -ItemType Directory -Path $work | Out-Null
    $created = $true
    $copy = New-Item -ItemType Directory -Path (Join-Path $work 'NTLauncher')
    Get-ChildItem -LiteralPath $source -Exclude bin,obj | Copy-Item -Destination $copy.FullName -Recurse
    $engine = New-Item -ItemType Directory -Path (Join-Path $work 'SearchEngine')
    Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot '..\SearchEngine') -Exclude target | Copy-Item -Destination $engine.FullName -Recurse
    $helper = New-Item -ItemType Directory -Path (Join-Path $work 'HotKeyHelper')
    Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot '..\HotKeyHelper') -Exclude target | Copy-Item -Destination $helper.FullName -Recurse
    $project = Join-Path $copy.FullName 'NTLauncher.csproj'
    $build = Join-Path $copy.FullName 'bin\x64\Release\net8.0-windows\win-x64'
    $publish = Join-Path $work 'publish'
    $template = (Get-FileHash -LiteralPath (Join-Path $source 'config.ini')).Hash
    Invoke-LauncherBuild publish @('-o', $publish)
    foreach ($dir in @($build, $publish)) {
        $legacy = Get-ChildItem -LiteralPath $dir -Recurse -File | Where-Object {
            $_.Name -in 'QQScreenshot.exe','MMMojoCall.dll','MMMojoCallWrapper.dll','parent-ipc-core-x64.dll','NTLauncher.exe','NTLauncher.dll'
        }
        Assert-LauncherTest (!$legacy) "独立输出不含旧程序或经典截图组件 $dir"
        Assert-LauncherTest (Test-Path -LiteralPath (Join-Path $dir 'moying_search.dll')) "x64 输出包含原生搜索引擎 $dir"
        $exe = Get-Item -LiteralPath (Join-Path $dir 'Moying.exe')
        $version = $exe.VersionInfo
        Assert-LauncherTest ($version.ProductName -ceq '墨影' -and $version.FileDescription -ceq '墨影 · 截图与录屏') "墨影程序名称 $dir"
        # 托盘和管理员快捷键共用此入口。检查实际发布的 PE，防止误打成会分配命令行窗口的控制台程序。
        $stream = $exe.OpenRead()
        try {
            $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
            try { Assert-LauncherTest ($pe.PEHeaders.PEHeader.Subsystem -eq 'WindowsGui') "启动入口使用 Windows 图形子系统 $dir" }
            finally { $pe.Dispose() }
        }
        finally { $stream.Dispose() }
        $file = Join-Path $dir 'config.ini'
        Assert-LauncherTest ((Get-FileHash -LiteralPath $file).Hash -eq $template) "空目录初始化 $dir"
        Set-Content -LiteralPath $file -Value "[Screenshot]`r`nTextSize=30"
        (Get-Item -LiteralPath $file).LastWriteTime = (Get-Date).AddYears(-1)
    }
    $custom = (Get-FileHash -LiteralPath $file).Hash
    # 模拟从旧版升级，首次重新生成时旧清理清单中仍包含用户配置。
    $manifest = Get-ChildItem -LiteralPath (Join-Path $copy.FullName 'obj') -Recurse -Filter '*.FileListAbsolute.txt'
    Add-Content -LiteralPath $manifest.FullName -Value (Join-Path $build 'config.ini')
    $publishManifest = Get-ChildItem -LiteralPath (Join-Path $copy.FullName 'obj') -Recurse -Filter 'PublishOutputs.*.txt'
    Add-Content -LiteralPath $publishManifest.FullName -Value (Join-Path $publish 'config.ini')
    Invoke-LauncherBuild build @('--no-restore', '-t:Rebuild')
    Invoke-LauncherBuild publish @('--no-restore', '-o', $publish)
    foreach ($dir in @($build, $publish)) {
        Assert-LauncherTest ((Get-FileHash -LiteralPath (Join-Path $dir 'config.ini')).Hash -eq $custom) "保留旧配置 $dir"
    }

    # 解决方案有独立的平台映射，直接构建项目无法覆盖 Any CPU 误传给录屏库的问题。
    $solution = Join-Path $work 'QQScreenShotLauncher.sln'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\QQScreenShotLauncher.sln') -Destination $solution
    dotnet build $solution -c Release -p:Platform=x64 --no-restore
    Assert-LauncherTest ($LASTEXITCODE -eq 0) '独立解决方案 x64 构建'

    $assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Join-Path $build 'Moying.dll')))
    $identity = $assembly.GetType('NTLauncher.AppIdentity', $true)
    Assert-LauncherTest ($identity.GetField('Title').GetValue($null) -ceq $version.FileDescription -and
        (Split-Path -Leaf $identity.GetProperty('ExecutablePath').GetValue($null)) -ceq 'Moying.exe') '窗口标题和子进程入口与程序一致'
    Assert-LauncherTest ($assembly.GetManifestResourceNames() -contains 'NTLauncher.Resources.TranslationModels.json') '保留离线翻译模型清单'
    $type = $assembly.GetType('NTLauncher.StartupRegistration', $true)
    $registry = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($registryPath)
    $installed = Join-Path $work '安装 目录\Moying.exe'
    $dev = Join-Path $build 'Moying.exe'
    $currentCommand = '"' + $installed + '" --tray'
    $otherCommand = '"' + $dev + '" --tray'
    $startup = [Activator]::CreateInstance($type, @([string]$installed, $registryPath))
    $developer = [Activator]::CreateInstance($type, @([string]$dev, $registryPath))
    $save = [Action] {}
    $registry.SetValue($valueName, '"' + $installed + '"')
    $startup.Refresh()
    Assert-LauncherTest (!$startup.IsCurrent) '识别缺少托盘参数的登记'
    $registry.SetValue($valueName, $otherCommand, [Microsoft.Win32.RegistryValueKind]::ExpandString)
    $startup.Refresh()
    Assert-LauncherTest ($startup.HasEntry -and !$startup.IsCurrent -and $startup.CanEdit) '识别错误路径'
    $startup.Commit($false, $save)
    Assert-LauncherTest ($registry.GetValue($valueName) -eq $otherCommand) '不删除其他副本的登记'
    $failure = $false
    try { $startup.Commit($true, [Action] { throw '测试写入失败' }) } catch { $failure = $_.Exception.GetBaseException().Message -eq '测试写入失败' }
    Assert-LauncherTest ($failure -and $registry.GetValue($valueName) -eq $otherCommand -and
        $registry.GetValueKind($valueName) -eq 'ExpandString') '写入失败时恢复原启动命令及类型'
    $startup.Commit($true, $save)
    Assert-LauncherTest ($startup.IsCurrent -and $registry.GetValue($valueName) -eq $currentCommand) '显式修正启动路径'
    $developer.Refresh()
    $developer.Commit($true, $save)
    Assert-LauncherTest (!$developer.CanEdit -and $registry.GetValue($valueName) -eq $currentCommand) '开发目录不能覆盖安装版'
    $registry.SetValue($valueName, $otherCommand)
    $conflict = $false
    try { $startup.Commit($false, $save) } catch { $conflict = $_.Exception.GetBaseException() -is [IO.IOException] }
    Assert-LauncherTest ($conflict -and $registry.GetValue($valueName) -eq $otherCommand) '检测打开设置后的外部变更'
    $developer.Refresh()
    $developer.Commit($false, $save)
    Assert-LauncherTest (!$developer.CanEdit -and $null -eq $registry.GetValue($valueName)) '允许解除旧开发目录登记'
    $startup.Refresh()
    $startup.Commit($true, $save)
    $startup.Commit($false, $save)
    Assert-LauncherTest ($null -eq $registry.GetValue($valueName)) '正常开启和关闭自启动'

    $oldCommand = '"' + (Join-Path $work '旧 目录\NTLauncher.exe') + '" --tray'
    $registry.SetValue($legacyName, $oldCommand, [Microsoft.Win32.RegistryValueKind]::ExpandString)
    $startup.Refresh()
    $startup.Commit($false, $save)
    $developer.Refresh()
    $developer.Commit($true, $save)
    Assert-LauncherTest ($startup.HasLegacyEntry -and !$startup.IsCurrent -and
        $registry.GetValue($legacyName) -eq $oldCommand -and !$registry.GetValue($valueName)) '未明确开启或处于开发目录时保留旧登记'
    $failure = $false
    try { $startup.Commit($true, [Action] { throw '迁移失败' }) } catch { $failure = $_.Exception.GetBaseException().Message -eq '迁移失败' }
    Assert-LauncherTest ($failure -and $null -eq $registry.GetValue($valueName) -and
        $registry.GetValue($legacyName) -eq $oldCommand -and $registry.GetValueKind($legacyName) -eq 'ExpandString') '迁移失败恢复旧启动项'
    $registry.SetValue($legacyName, '"D:\Other.exe" --tray')
    $conflict = $false
    try { $startup.Commit($true, $save) } catch { $conflict = $_.Exception.GetBaseException() -is [IO.IOException] }
    Assert-LauncherTest ($conflict -and !$registry.GetValue($valueName)) '迁移前识别旧启动项并发变化'
    $startup.Refresh()
    $startup.Commit($true, $save)
    Assert-LauncherTest ($registry.GetValue($legacyName) -eq '"D:\Other.exe" --tray') '不删除与旧程序无关的命令'
    $startup.Commit($false, $save)
    $registry.SetValue($legacyName, $oldCommand)
    $startup.Refresh()
    $startup.Commit($true, $save)
    Assert-LauncherTest ($startup.IsCurrent -and !$startup.HasLegacyEntry -and
        $registry.GetValue($valueName) -ceq $currentCommand -and $null -eq $registry.GetValue($legacyName)) '迁移后只保留墨影启动项'
    $registry.SetValue($valueName, 1, [Microsoft.Win32.RegistryValueKind]::DWord)
    $startup.Refresh()
    $startup.Commit($true, $save)
    Assert-LauncherTest ($startup.ReadFailed -and !$startup.CanEdit -and $registry.GetValue($valueName) -eq 1) '保留无法识别的启动项'
}
finally {
    if ($registry) {
        $registry.Dispose()
        [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($registryPath)
    }
    if ($created -and (Resolve-Path -LiteralPath $work).Path -eq (Join-Path $tempRoot "Moying-test-$id")) {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
