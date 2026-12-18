#requires -Version 7.4
param(
    [string]$MakeNsis,
    [string]$RuntimeVersion = '10.0.16',
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts')
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'NTLauncher\NTLauncher.csproj'
$version = ([xml](Get-Content $project -Raw)).Project.PropertyGroup.Version | Where-Object { $_ }
if ($version -notmatch '^\d+\.\d+\.\d+$' -or $RuntimeVersion -notmatch '^10\.0\.\d+$') { throw '版本号格式不正确' }
if (!$MakeNsis) {
    $MakeNsis = (Get-Command makensis.exe -ErrorAction SilentlyContinue).Source
    if (!$MakeNsis) {
        $MakeNsis = Join-Path ${env:ProgramFiles(x86)} 'NSIS\makensis.exe'
    }
}
$MakeNsis = (Resolve-Path -LiteralPath $MakeNsis).Path
$output = (New-Item -Path $OutputDirectory -ItemType Directory -Force).FullName
$filename = "Moying-$version-win-x64-Setup.exe"
$temp = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path
$id = [Guid]::NewGuid().ToString('N')
$work = (New-Item -Path (Join-Path $temp "Moying-build-$id") -ItemType Directory).FullName
$payload = Join-Path $work 'app'
try {
    # 每次从空目录发布。既不枚举本机安装目录，也不打包 bin 下的用户 INI、模型或凭证。
    dotnet restore $project -r win-x64 -p:Platform=x64 -p:MoyingInstaller=true -p:SelfContained=true `
        -p:RuntimeFrameworkVersion=$RuntimeVersion --nologo
    if ($LASTEXITCODE) { throw '无法还原墨影发布依赖' }
    $packages = (dotnet nuget locals global-packages --list) -replace '^.*?:\s+', ''
    $licenses = (New-Item -Path (Join-Path $payload 'licenses') -ItemType Directory).FullName
    $core = Join-Path $packages "microsoft.netcore.app.runtime.win-x64\$RuntimeVersion"
    $desktop = Join-Path $packages "microsoft.windowsdesktop.app.runtime.win-x64\$RuntimeVersion"
    Copy-Item (Join-Path $core 'LICENSE.TXT') (Join-Path $licenses 'DotNet.txt')
    Copy-Item (Join-Path $core 'THIRD-PARTY-NOTICES.TXT') (Join-Path $licenses 'DotNet-Notices.txt')
    Copy-Item (Join-Path $desktop 'LICENSE') (Join-Path $licenses 'WindowsDesktop.txt')
    Copy-Item (Join-Path $packages 'screenrecorderlib\7.0.1\LICENSE') (Join-Path $licenses 'ScreenRecorderLib.txt')
    Copy-Item (Join-Path $PSScriptRoot 'MPL-2.0.txt') $licenses
    $nsisLicense = Join-Path (Split-Path -Parent $MakeNsis) 'COPYING'
    if (!(Test-Path $nsisLicense)) { $nsisLicense = Join-Path (Split-Path -Parent $MakeNsis) '..\COPYING' }
    Copy-Item $nsisLicense (Join-Path $licenses 'NSIS.txt')
    Copy-Item (Join-Path $root 'LICENSE'),(Join-Path $root 'THIRD-PARTY-NOTICES.md') $payload

    # 主安装程序维持当前用户权限。只有用户在文件搜索中主动选择加速才启动独立安装器。
    $service = Join-Path $work 'index'
    $serviceSetup = Join-Path $work 'Moying.IndexSetup.exe'
    dotnet publish (Join-Path $root 'IndexService\Moying.IndexService.csproj') -c Release -r win-x64 --self-contained true `
        -p:MoyingRuntimeVersion=$RuntimeVersion -p:Version=$version -p:DebugType=None -p:DebugSymbols=false `
        -p:PublishTrimmed=true -p:TrimMode=partial -p:ContinuousIntegrationBuild=true -o $service --nologo
    if ($LASTEXITCODE -or !(Test-Path -LiteralPath (Join-Path $service 'Moying.IndexService.exe'))) { throw '索引服务发布失败' }
    $serviceConfig = Get-Content -LiteralPath (Join-Path $service 'Moying.IndexService.runtimeconfig.json') -Raw | ConvertFrom-Json
    if ($serviceConfig.runtimeOptions.includedFrameworks[0].version -ne $RuntimeVersion) { throw '服务运行时版本不符' }
    Copy-Item $licenses -Destination (Join-Path $service 'licenses') -Recurse
    $serviceDelete = Join-Path $work 'remove-index.nsh'
    $removeIndex = @(
        foreach ($file in Get-ChildItem -LiteralPath $service -File -Recurse) {
            'Delete "$INSTDIR\$Slot\' + [IO.Path]::GetRelativePath($service,$file.FullName) + '"'
        }
        foreach ($dir in Get-ChildItem -LiteralPath $service -Directory -Recurse | Sort-Object FullName -Descending) {
            'RMDir "$INSTDIR\$Slot\' + [IO.Path]::GetRelativePath($service,$dir.FullName) + '"'
        }
    )
    Set-Content -LiteralPath $serviceDelete -Value $removeIndex -Encoding utf8BOM
    & $MakeNsis /V2 /INPUTCHARSET UTF8 "/DVERSION=$version" "/DOUTPUT=$serviceSetup" "/DSERVICE=$service" `
        "/DDELETE_LIST=$serviceDelete" (Join-Path $PSScriptRoot 'IndexService.nsi')
    if ($LASTEXITCODE -or !(Test-Path -LiteralPath $serviceSetup)) { throw '快速索引组件打包失败' }

    $setupHash = (Get-FileHash -LiteralPath $serviceSetup -Algorithm SHA256).Hash
    dotnet publish $project -c Release -r win-x64 -p:Platform=x64 -p:MoyingInstaller=true --self-contained true `
        -p:RuntimeFrameworkVersion=$RuntimeVersion -p:MoyingIndexSetupHash=$setupHash -p:DebugType=None -p:DebugSymbols=false `
        -p:SatelliteResourceLanguages=zh-Hans -p:ContinuousIntegrationBuild=true -o $payload --nologo
    if ($LASTEXITCODE) { throw '墨影发布失败' }
    $config = Join-Path $payload 'config.ini'
    if ((Get-FileHash $config).Hash -ne (Get-FileHash (Join-Path $root 'NTLauncher\config.ini')).Hash) {
        throw '发布结果中的配置和源码模板不一致'
    }
    foreach ($required in 'Moying.exe','Moying.dll','coreclr.dll','System.Windows.Forms.dll','ScreenRecorderLib.dll','BergamotTranslatorSharp.dll','bergamot.dll') {
        if (!(Test-Path -LiteralPath (Join-Path $payload $required) -PathType Leaf)) { throw "发布缺少 $required" }
    }
    Get-ChildItem -LiteralPath $payload -Filter '*.pdb' -Recurse -File | Remove-Item -Force
    $configFile = Get-Content (Join-Path $payload 'Moying.runtimeconfig.json') -Raw | ConvertFrom-Json
    $frameworks = $configFile.runtimeOptions.includedFrameworks
    if ($frameworks.Count -lt 2 -or ($frameworks | Where-Object { $_.version -ne $RuntimeVersion })) {
        throw '桌面运行时与指定版本不符'
    }

    Copy-Item -LiteralPath $serviceSetup -Destination $payload

    # 卸载只按本次发布的相对路径逐个删除文件。普通 RMDir 遇到用户文件会保留目录。
    $deleteList = Join-Path $work 'uninstall.nsh'
    $commands = @(
        foreach ($file in Get-ChildItem -LiteralPath $payload -File -Recurse) {
            if ($file.FullName -ne $config) { 'Delete "$INSTDIR\' + [IO.Path]::GetRelativePath($payload, $file.FullName) + '"' }
        }
        foreach ($dir in Get-ChildItem -LiteralPath $payload -Directory -Recurse | Sort-Object FullName -Descending) {
            'RMDir "$INSTDIR\' + [IO.Path]::GetRelativePath($payload, $dir.FullName) + '"'
        }
    )
    Set-Content -LiteralPath $deleteList -Value $commands -Encoding utf8BOM
    $installer = Join-Path $work $filename
    & $MakeNsis /V2 /INPUTCHARSET UTF8 "/DVERSION=$version" "/DOUTPUT=$installer" "/DPAYLOAD=$payload" `
        "/DDELETE_LIST=$deleteList" (Join-Path $PSScriptRoot 'Moying.nsi')
    if ($LASTEXITCODE -or !(Test-Path $installer)) { throw 'NSIS 打包失败' }
    $hash = (Get-FileHash $installer -Algorithm SHA256).Hash.ToLowerInvariant()
    Copy-Item -LiteralPath $installer -Destination $output -Force
    Set-Content -LiteralPath (Join-Path $output "$filename.sha256") -Encoding ascii -Value "$hash  $filename"
    Write-Output (Join-Path $output $filename)
    Write-Output "SHA256  $hash"
}
finally {
    if ((Resolve-Path -LiteralPath $work).Path -eq (Join-Path $temp "Moying-build-$id")) {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
