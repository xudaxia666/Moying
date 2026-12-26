#requires -Version 7.4
param(
    [string]$MakeNsis,
    [string]$VcRedistDirectory,
    [string]$RuntimeVersion = '10.0.16',
    [switch]$InitializeHotKeyKey,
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
# 免安装版使用 VS 的 x64 Release 可再发行组件，不从系统目录或现有安装目录收集 DLL。
if (!$VcRedistDirectory) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (!(Test-Path -LiteralPath $vswhere)) { throw '请用 -VcRedistDirectory 指定 Microsoft.VC143.CRT 目录' }
    $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Redist.14.Latest -property installationPath
    if (!$vs) { throw '未找到 Visual Studio 的 MSVC 可再发行组件' }
    $crtVersion = (Get-Content -LiteralPath (Join-Path $vs 'VC\Auxiliary\Build\Microsoft.VCRedistVersion.default.txt') -Raw).Trim()
    $VcRedistDirectory = Join-Path $vs "VC\Redist\MSVC\$crtVersion\x64\Microsoft.VC143.CRT"
}
$VcRedistDirectory = (Resolve-Path -LiteralPath $VcRedistDirectory).Path
if ($VcRedistDirectory -notmatch '\\x64\\Microsoft\.VC143\.CRT$') { throw '请选择 x64 Microsoft.VC143.CRT 发布目录' }
$runtimeFiles = @('msvcp140.dll','vcruntime140.dll','vcruntime140_1.dll','concrt140.dll')
foreach ($name in $runtimeFiles) {
    $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $VcRedistDirectory $name)
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation,') {
        throw "Microsoft x64 运行库签名验证失败 $name"
    }
}
# 首次打包显式建立墨影独立发布身份。后续构建找不到原密钥时不得自动换签。
function Write-HotKeySignature([string]$Directory) {
    $name = 'Moying.HotKey.Release.v1'
    $provider = [Security.Cryptography.CngProvider]::MicrosoftSoftwareKeyStorageProvider
    $key = $signer = $null
    try {
        if ([Security.Cryptography.CngKey]::Exists($name, $provider)) {
            $key = [Security.Cryptography.CngKey]::Open($name, $provider)
        } elseif ($InitializeHotKeyKey) {
            $options = [Security.Cryptography.CngKeyCreationParameters]::new()
            $options.Provider = $provider
            $options.KeyUsage = [Security.Cryptography.CngKeyUsages]::Signing
            $options.ExportPolicy = [Security.Cryptography.CngExportPolicies]::None
            $key = [Security.Cryptography.CngKey]::Create([Security.Cryptography.CngAlgorithm]::ECDsaP256, $name, $options)
        } else {
            throw '未找到墨影发布密钥。请使用原发布用户，首次建立发布身份时指定 -InitializeHotKeyKey。'
        }
        if ($key.IsMachineKey -or $key.IsEphemeral -or $key.KeySize -ne 256 -or
            $key.AlgorithmGroup -ne [Security.Cryptography.CngAlgorithmGroup]::ECDsa -or
            $key.KeyUsage -ne [Security.Cryptography.CngKeyUsages]::Signing -or
            $key.ExportPolicy -ne [Security.Cryptography.CngExportPolicies]::None) { throw '墨影发布密钥类型或权限不符' }
        $signer = [Security.Cryptography.ECDsaCng]::new($key)
        $public = $key.Export([Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob)
        $pair = [Convert]::FromHexString((Get-FileHash (Join-Path $Directory 'Moying.exe')).Hash +
            (Get-FileHash (Join-Path $Directory 'Moying.dll')).Hash)
        $algorithm = [Security.Cryptography.HashAlgorithmName]::SHA256
        $signature = $signer.SignData($pair, $algorithm, [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
        if ($public.Length -ne 72 -or $signature.Length -ne 64 -or !$signer.VerifyData($pair, $signature, $algorithm)) {
            throw '墨影热键发布签名校验失败'
        }
        [IO.File]::WriteAllBytes((Join-Path $Directory 'Moying.sig'), [byte[]]($public + $signature))
    } finally {
        if ($signer) { $signer.Dispose() }
        if ($key) { $key.Dispose() }
    }
}

$output = (New-Item -Path $OutputDirectory -ItemType Directory -Force).FullName
$filename = "Moying-$version-win-x64-Setup.exe"
$portableName = "Moying-$version-win-x64-Portable.zip"
$temp = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path
$id = [Guid]::NewGuid().ToString('N')
$work = (New-Item -Path (Join-Path $temp "Moying-build-$id") -ItemType Directory).FullName
$payload = Join-Path $work 'Moying'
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
    foreach ($required in 'Moying.exe','Moying.dll','moying_search.dll','licenses\Moying-Search.txt','coreclr.dll','System.Windows.Forms.dll','ScreenRecorderLib.dll','BergamotTranslatorSharp.dll','bergamot.dll') {
        if (!(Test-Path -LiteralPath (Join-Path $payload $required) -PathType Leaf)) { throw "发布缺少 $required" }
    }
    Get-ChildItem -LiteralPath $payload -Filter '*.pdb' -Recurse -File | Remove-Item -Force
    $configFile = Get-Content (Join-Path $payload 'Moying.runtimeconfig.json') -Raw | ConvertFrom-Json
    $frameworks = $configFile.runtimeOptions.includedFrameworks
    if ($frameworks.Count -lt 2 -or ($frameworks | Where-Object { $_.version -ne $RuntimeVersion })) {
        throw '桌面运行时与指定版本不符'
    }

    Copy-Item -LiteralPath $serviceSetup -Destination $payload
    Write-HotKeySignature $payload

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

    # 安装器完成后复用同一份发布内容，ZIP 仅多出本地 VC++ 依赖和解压说明。
    foreach ($name in $runtimeFiles) {
        Copy-Item -LiteralPath (Join-Path $VcRedistDirectory $name) -Destination $payload
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Portable-Readme.txt') -Destination (Join-Path $payload '免安装版说明.txt')
    $portable = Join-Path $work $portableName
    [IO.Compression.ZipFile]::CreateFromDirectory($payload, $portable, [IO.Compression.CompressionLevel]::Optimal, $true)
    foreach ($artifact in $installer, $portable) {
        $name = [IO.Path]::GetFileName($artifact)
        $hash = (Get-FileHash -LiteralPath $artifact -Algorithm SHA256).Hash.ToLowerInvariant()
        Copy-Item -LiteralPath $artifact -Destination $output -Force
        Set-Content -LiteralPath (Join-Path $output "$name.sha256") -Encoding ascii -Value "$hash  $name"
        Write-Output (Join-Path $output $name)
        Write-Output "SHA256  $hash"
    }
}
finally {
    if ((Resolve-Path -LiteralPath $work).Path -eq (Join-Path $temp "Moying-build-$id")) {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
