#requires -Version 7.4
param([Parameter(Mandatory)][switch]$AllowTemporaryService, [string]$RuntimeVersion = '10.0.16')
$ErrorActionPreference='Stop'
if (!$AllowTemporaryService) { throw '需要明确允许临时系统服务' }
$id = [guid]::NewGuid().ToString('N')
$testName = 'MoyingTest' + $id
$temp = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path
$work = Join-Path $temp $testName
$project = Join-Path $work 'IndexService'
$shared = Join-Path $work 'NTLauncher\Search'
$output = Join-Path $work 'output'
$root = Split-Path -Parent $PSScriptRoot
New-Item -ItemType Directory -Path $work | Out-Null
try {
    New-Item -ItemType Directory -Path $project,$shared | Out-Null
    # 仅对这次测试的副本替换系统服务、管道和安装目录名称，生产服务与用户配置不参与。
    foreach ($source in Get-ChildItem -LiteralPath (Join-Path $root 'IndexService') -File) {
        $content = [IO.File]::ReadAllText($source.FullName).Replace('"MoyingIndex"',('"' + $testName + '"'))
        [IO.File]::WriteAllText((Join-Path $project $source.Name),$content)
    }
    foreach ($file in 'SearchAccess.cs','IndexProtocol.cs','IndexClient.cs','SearchStorage.cs','FileQuery.cs') {
        $content = [IO.File]::ReadAllText((Join-Path $root "NTLauncher\Search\$file"))
        $content = $content.Replace('"MoyingIndex"',('"' + $testName + '"')).Replace('Moying.Index.v1',"$testName.v1")
        $dest = if ($file -in 'SearchAccess.cs','IndexProtocol.cs') { $shared } else { $project }
        [IO.File]::WriteAllText((Join-Path $dest $file),$content)
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'NtfsProbe.cs') -Destination $project
    dotnet publish (Join-Path $project 'Moying.IndexService.csproj') -c Release -r win-x64 --self-contained true -o $output --nologo -v:q -p:RuntimeFrameworkVersion=$RuntimeVersion -p:StartupObject=Moying.IndexService.Probe
    if ($LASTEXITCODE) { throw '无法构建临时验收程序' }
    Write-Output "Test service $testName"
    & (Join-Path $output 'Moying.IndexService.exe') --probe
    if ($LASTEXITCODE) { throw "临时服务验证未通过 $LASTEXITCODE" }
} finally {
    # 宿主程序另有看门超时，即使客户端中断也会清理自己创建的系统服务和受保护副本。
    if ((Resolve-Path -LiteralPath $work).Path -eq (Join-Path $temp $testName) -and $testName -match '^MoyingTest[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $work -Force -Recurse
    }
}
