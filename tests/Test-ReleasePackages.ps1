#requires -Version 7.4
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts'),
    [string]$SevenZip = '7z.exe'
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$version = ([xml](Get-Content -LiteralPath (Join-Path $root 'NTLauncher\NTLauncher.csproj') -Raw)).Project.PropertyGroup.Version | Where-Object { $_ }
$prefix = Join-Path $OutputDirectory "Moying-$version-win-x64"
$setup = "$prefix-Setup.exe"
$zip = "$prefix-Portable.zip"
foreach ($path in $setup, $zip) {
    $hash = (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant()
    $line = (Get-Content -LiteralPath "$path.sha256" -Raw).TrimEnd()
    if ($line -cne "$hash  $([IO.Path]::GetFileName($path))") { throw "摘要不符 $path" }
}
if ((Get-Item -LiteralPath $setup).VersionInfo.ProductVersion -ne $version) { throw '安装器版本不符' }

$temp = [IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path)
$work = Join-Path $temp ('Moying-pack-check-' + [Guid]::NewGuid().ToString('N'))
$installer = Join-Path $work 'installer'
$portable = Join-Path $work 'portable'
$null = New-Item -ItemType Directory -Path $work
try {
    # 只解包本次构建的两个制品，不执行安装器或修改卸载登记。
    & $SevenZip x -y -bd -bso0 "-o$installer" $setup
    if ($LASTEXITCODE) { throw '无法解开安装包' }
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $portable)
    $app = Join-Path $portable 'Moying'
    if (@(Get-ChildItem -LiteralPath $portable -Force).Count -ne 1 -or !(Test-Path -LiteralPath $app -PathType Container)) {
        throw 'ZIP 顶层应只有 Moying 文件夹'
    }
    $extra = @('免安装版说明.txt','msvcp140.dll','concrt140.dll','vcruntime140.dll','vcruntime140_1.dll')
    $required = @('Moying.exe','Moying.dll','Moying.sig','licenses\Moying-HotKey.txt','Moying.IndexSetup.exe','moying_search.dll','config.ini','coreclr.dll',
        'System.Windows.Forms.dll','ScreenRecorderLib.dll','bergamot.dll','licenses\Moying-Search.txt','THIRD-PARTY-NOTICES.md')
    foreach ($name in ($required + $extra)) {
        if (!(Test-Path -LiteralPath (Join-Path $app $name) -PathType Leaf)) { throw "免安装版缺少 $name" }
    }
    if ((Get-FileHash (Join-Path $app 'config.ini')).Hash -ne (Get-FileHash (Join-Path $root 'NTLauncher\config.ini')).Hash) {
        throw '免安装版配置必须与默认模板完全相同'
    }
    $files = Get-ChildItem -LiteralPath $app -Force -Recurse -File
    foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath($app, $file.FullName)
        if ($relative -match '(^|\\)(backup|TranslationModels|Search)(\\|$)|\.(pdb|bak|log|idx|snap|efu|tmp)$|(^|\\)options\.json$') {
            throw "发现非发布文件 $relative"
        }
        if ($relative -in $extra) { continue }
        $other = Join-Path $installer $relative
        if ((Get-FileHash -LiteralPath $other).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
            throw "安装包与免安装版文件不一致 $relative"
        }
    }
    foreach ($entry in Get-ChildItem -LiteralPath $installer -Force -Recurse -File) {
        $relative = [IO.Path]::GetRelativePath($installer, $entry.FullName)
        if ($relative.StartsWith('$PLUGINSDIR\') -or $relative -eq 'Uninstall-Moying.exe') { continue }
        if (!(Test-Path -LiteralPath (Join-Path $app $relative) -PathType Leaf)) { throw "安装包中的文件未进入 ZIP $relative" }
    }
    $dll = Join-Path $app 'Moying.dll'
    $assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($dll))
    $meta = $assembly.GetCustomAttributesData() | Where-Object {
        $_.AttributeType.Name -eq 'AssemblyMetadataAttribute' -and $_.ConstructorArguments[0].Value -eq 'IndexSetupSha256'
    }
    if ($meta.ConstructorArguments[1].Value -ne (Get-FileHash -LiteralPath (Join-Path $app 'Moying.IndexSetup.exe')).Hash) {
        throw '快速索引组件摘要不匹配'
    }
    if ($assembly.GetName().Version.ToString(3) -ne $version) { throw '主程序版本不符' }
    $oldBase = [AppContext]::BaseDirectory
    try {
        [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY', $app + '\')
        $expected = $assembly.GetType('NTLauncher.HotKeyTask').GetMethod('ExpectedImage',[Reflection.BindingFlags]'NonPublic,Static')
        $image = $expected.Invoke($null,@())
        if ($image.Length -lt 90 -or $image[-89] -ne 2) { throw '安装包未包含已签名的热键助手' }
        # 只改本次临时解压的副本，确认替换签名不能复用既有授权。
        $proof = Join-Path $app 'Moying.sig'
        $bytes = [IO.File]::ReadAllBytes($proof)
        $bytes[-1] = $bytes[-1] -bxor 1
        [IO.File]::WriteAllBytes($proof,$bytes)
        $rejected = $false
        try { [void]$expected.Invoke($null,@()) } catch { $rejected = $_.Exception.GetBaseException() -is [IO.InvalidDataException] }
        if (!$rejected) { throw '未拒绝损坏的热键发布签名' }
    } finally { [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$oldBase) }
    Write-Output "PASS $version ZIP $($files.Count) files, $($files.Count - $extra.Count) shared files identical"
    Get-FileHash -LiteralPath $setup,$zip,$dll,(Join-Path $app 'moying_search.dll') | Format-List Path,Hash
}
finally {
    $actual = (Resolve-Path -LiteralPath $work).Path
    if ($actual -ne $work -or [IO.Path]::GetDirectoryName($actual) -ne $temp -or
        (Get-Item -LiteralPath $actual).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $actual -Recurse -Force -Attributes ReparsePoint)) {
        throw "清理前核对临时目录失败 $work"
    }
    Remove-Item -LiteralPath $actual -Recurse -Force
    if (Test-Path -LiteralPath $actual) { throw "解包临时目录未清理 $actual" }
}
