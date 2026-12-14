# 从透明原图打包多尺寸 ICO。小尺寸供窗口和托盘使用，256 像素层供资源管理器大图标使用。
$ErrorActionPreference = 'Stop'
$resources = Join-Path $PSScriptRoot '..\NTLauncher\Resources'
$source = Join-Path $resources 'NTLauncher.png'
$icon = Join-Path $resources 'NTLauncher.ico'
$temporary = Join-Path $resources ("NTLauncher-" + [Guid]::NewGuid().ToString('N') + '.ico')
$sizes = @(16, 20, 24, 28, 32, 40, 48, 64, 96, 128, 256)
$options = @('-hide_banner', '-loglevel', 'error', '-nostdin', '-i', $source, '-sws_flags', 'lanczos')
for ($i = 0; $i -lt $sizes.Length; $i++) {
    $n = $sizes[$i]
    $options += @('-map', '0:v:0', "-s:v:$i", "${n}x${n}")
    if ($n -eq 256) {
        $options += @("-c:v:$i", 'png', "-pix_fmt:v:$i", 'rgba')
    } else {
        $options += @("-c:v:$i", 'bmp', "-pix_fmt:v:$i", 'bgra')
    }
}
try {
    ffmpeg @options $temporary
    if ($LASTEXITCODE -ne 0) { throw '生成 Windows 图标失败' }
    Move-Item -LiteralPath $temporary -Destination $icon -Force
}
finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
}
