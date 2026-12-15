#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$ProgramDirectory,
    [switch]$CheckWindowsOcr
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath (Join-Path $ProgramDirectory 'Moying.dll')).Path)
$ocr = $assembly.GetType('NTLauncher.LocalOcr', $true)
$flags = [Reflection.BindingFlags]'Static,Public,NonPublic'
$token = [Threading.CancellationToken]::None

function Assert-Recognition([string]$name, [string]$actual, [string]$expected) {
    if ($actual -cne $expected) { throw "$name 期望「$expected」，实际「$actual」" }
    Write-Output "通过 $name"
}

function Assert-WordReview([string]$name, [string]$raw, [string]$other, [string]$expected,
    [int]$gap = 3, [int]$offset = 0, [int]$center = 25) {
    # 固定词框，避免系统语言包或字体更新改变边界用例。
    $x = 0
    $words = @(foreach ($word in $raw.Split(' ')) {
        $width = $word.Length * 12
        @{ Text = $word; X = $x; Y = 10; Width = $width; Height = 30 }
        $x += $width + $gap
    })
    $review = @(@{ Text = $other; Left = $offset; Right = $x - $gap + $offset; CenterY = $center })
    $json = @{ Text = $raw; Words = $words; Review = $review } | ConvertTo-Json -Depth 5 -Compress
    $line = [Text.Json.JsonSerializer]::Deserialize($json, $assembly.GetType('NTLauncher.LocalOcr+LineData'))
    $text = $ocr.GetMethod('LineText', $flags).Invoke($null, @($line))
    Assert-Recognition $name $text $expected
}

Assert-WordReview '英文窄缝' 'sta rts' 'starts' 'starts'
Assert-WordReview '断词内部的形近字' 't0 m 0 rrow.' 'tomorrow.' 'tomorrow.'
Assert-WordReview '大写 I 与小写 l' 'PIease' 'Please' 'Please'
Assert-WordReview '真正的空格' 'some time' 'sometime' 'some time' -gap 12
Assert-WordReview '独立冠词' 'a way' 'away' 'a way'
Assert-WordReview '保留完整的字母数字编号' 'ab0cd' 'abocd' 'ab0cd'
Assert-WordReview '复核不得改变数字' 'order 1001' 'order' 'order 1001'
Assert-WordReview '复核不得吞掉原词' 'train leaves' 'leaves' 'train leaves'
Assert-WordReview '位置错开的复核词' 'sta rts' 'starts' 'sta rts' -offset 14
Assert-WordReview '复核行错位' 'sta rts' 'starts' 'sta rts' -center 66
Assert-WordReview '复核不得改写拼写' 'sta rts' 'stares' 'sta rts'
Assert-WordReview '复核不得删除标点' 'sta rts.' 'starts' 'sta rts.'

function New-OcrSample([string]$text, [float]$pixels, [string]$family = 'Arial', [int]$scale = 1) {
    $bitmap = [Drawing.Bitmap]::new(693, 97, [Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $font = [Drawing.Font]::new($family, $pixels, [Drawing.FontStyle]::Regular, [Drawing.GraphicsUnit]::Pixel)
    try {
        $graphics.Clear([Drawing.Color]::White)
        [Windows.Forms.TextRenderer]::DrawText($graphics, $text, $font, [Drawing.Rectangle]::new(0, 0, 693, 97),
            [Drawing.Color]::Black, [Windows.Forms.TextFormatFlags]'HorizontalCenter,VerticalCenter,SingleLine')
    }
    finally { $font.Dispose(); $graphics.Dispose() }
    if ($scale -eq 1) { return $bitmap }
    # 复现 200% 桌面上按整数倍放大的旧式应用文字，不截取真实屏幕。
    $scaled = [Drawing.Bitmap]::new(693 * $scale, 97 * $scale)
    $graphics = [Drawing.Graphics]::FromImage($scaled)
    try {
        $graphics.InterpolationMode = 'NearestNeighbor'
        $graphics.PixelOffsetMode = 'Half'
        $graphics.DrawImage($bitmap, [Drawing.Rectangle]::new(0, 0, $scaled.Width, $scaled.Height))
    }
    finally { $graphics.Dispose(); $bitmap.Dispose() }
    return $scaled
}

if ($CheckWindowsOcr) {
    $read = $ocr.GetMethod('RecognizeAsync', $flags)
    $sentence = 'The meeting starts at nine tomorrow.'
    # 真实截图保留 Windows 字体边缘的子像素差异，内存中重绘相同字号无法完全复现。
    $image = [Drawing.Bitmap]::new((Join-Path $PSScriptRoot 'fixtures\english-200.png'))
    try {
        $text = $read.Invoke($null, @($image, $token)).GetAwaiter().GetResult()
        Assert-Recognition '200% 桌面实际选区' $text $sentence
    }
    finally { $image.Dispose() }
    foreach ($item in @(
        @('200% 英文断词和字母 o', $sentence, 37.21, 'Arial', 2),
        @('复核漏词时保留原词', 'The train leaves at noon tomorrow.', 37.21, 'Arial', 2),
        @('英文 I 与 l 形近字', 'Please confirm your email address.', 37.21, 'Arial', 2),
        @('原始字号英文', $sentence, 32, 'Arial', 1),
        @('普通英文', $sentence, 21, 'Arial', 1),
        @('中文', '会议时间明天上午九点', 28, 'Microsoft YaHei UI', 1),
        @('中英混排', '会议地点 Room 302', 28, 'Microsoft YaHei UI', 1),
        @('英文邮箱', 'support@example.com', 24, 'Arial', 1)
    )) {
        $image = New-OcrSample $item[1] $item[2] $item[3] $item[4]
        try {
            $text = $read.Invoke($null, @($image, $token)).GetAwaiter().GetResult()
            Assert-Recognition $item[0] $text $item[1]
        }
        finally { $image.Dispose() }
    }

    $image = New-OcrSample '13812345678' 28
    try {
        $lines = $ocr.GetMethod('RecognizeWordsAsync', $flags).Invoke($null, @($image, $token)).GetAwaiter().GetResult()
        $found = $assembly.GetType('NTLauncher.PrivacyRedaction').GetMethod('Find', $flags).Invoke($null, @($lines, $image.Size))
        if ($found.Count -ne 1 -or $found[0].Kind -ne '手机号' -or !$found[0].Bounds.Contains(346, 48)) {
            throw '隐私预览的手机号候选或原图坐标异常'
        }
        Write-Output '通过 隐私预览保留手机号和原图坐标'
    }
    finally { $image.Dispose() }
}
