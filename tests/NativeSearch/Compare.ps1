#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$InstallDir,
    [Parameter(Mandatory)][string]$EverythingZip,
    [ValidateRange(2,100)][int]$Rounds=20
)

$ErrorActionPreference='Stop'
$install=(Resolve-Path -LiteralPath $InstallDir).Path
$zip=(Resolve-Path -LiteralPath $EverythingZip).Path
if (!(Test-Path -LiteralPath (Join-Path $install 'Moying.dll') -PathType Leaf)) { throw '请指定本机墨影安装目录' }
if ((Get-FileHash -LiteralPath $zip).Hash -ne '698DF475EC44E638F66F1B6A32D28FEA613CEC78D3B6310E6ABE53431EEB940C') {
    throw '需要与记录摘要匹配的 Everything 1.4.1.1032 x64 便携压缩包'
}
$manifest=Join-Path $PSScriptRoot '..\..\SearchEngine\Cargo.toml'
cargo test --release --locked --manifest-path $manifest
if ($LASTEXITCODE) { throw 'Rust 测试失败' }
cargo build --release --locked --manifest-path $manifest
if ($LASTEXITCODE) { throw 'Rust 构建失败' }
dotnet build (Join-Path $PSScriptRoot 'NativeSearch.csproj') -c Release --nologo
if ($LASTEXITCODE) { throw '对照程序构建失败' }
$tool=Join-Path $PSScriptRoot 'bin\Release\net10.0-windows\NativeSearch.exe'
& $tool selftest
if ($LASTEXITCODE) { throw 'DLL 交互测试失败' }

# 真实路径仅写入当前用户私有的临时目录。失败时仍执行 finally，不把 EFU、INI 或程序提交到仓库。
$parent=(Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path.TrimEnd('\')
$name='MoyingRust-'+[Guid]::NewGuid().ToString('N')
$work=Join-Path $parent $name
$dir=New-Item -ItemType Directory -Path $work
try {
    $acl=[Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    $sid=[Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    [IO.FileSystemAclExtensions]::SetAccessControl($dir,$acl)
    $exe=Join-Path $work 'Everything.exe'
    $archive=[IO.Compression.ZipFile]::OpenRead($zip)
    try { [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry('everything.exe'),$exe) }
    finally { $archive.Dispose() }
    if ((Get-AuthenticodeSignature -LiteralPath $exe).Status -ne 'Valid') { throw 'Everything 签名校验失败' }

    & $tool prepare $work $install
    if ($LASTEXITCODE) { throw '生成本地快照失败' }
    Write-Output ('snapshot SHA256 '+(Get-FileHash -LiteralPath (Join-Path $work 'data.snap')).Hash)
    foreach ($mode in 'verify','native-ui','managed-ui','everything','native','managed') {
        Write-Output "=== $mode ==="
        & $tool $mode $work $Rounds
        if ($LASTEXITCODE) { throw "$mode 对照失败" }
    }
}
finally {
    $actual=(Resolve-Path -LiteralPath $work).Path
    if ($actual -ne (Join-Path $parent $name) -or [IO.Path]::GetDirectoryName($actual) -ne $parent -or
        (Get-Item -LiteralPath $actual).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $actual -Force -Attributes ReparsePoint)) {
        throw "临时目录边界异常，停止清理 $actual"
    }
    # 程序只生成顶层文件；出现意外子目录时不执行递归清理。
    foreach ($file in Get-ChildItem -LiteralPath $actual -Force -File) {
        Remove-Item -LiteralPath $file.FullName -Force
    }
    [IO.Directory]::Delete($actual,$false)
}
