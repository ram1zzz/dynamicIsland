# Рисует значок приложения Assets\app.ico (несколько размеров, каждый отрисован отдельно).
# Запуск: powershell -ExecutionPolicy Bypass -File .\make-icon.ps1
Add-Type -AssemblyName System.Drawing
Set-Location $PSScriptRoot

function New-RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = [Math]::Min($r * 2, [Math]::Min($w, $h))
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-IconPng([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    # Фон: скруглённый квадрат с диагональным градиентом
    $m = [Math]::Max(0.5, $s * 0.03)
    $bg = New-RoundRect $m $m ($s - 2 * $m) ($s - 2 * $m) ($s * 0.24)
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush (
        (New-Object System.Drawing.PointF 0, 0), (New-Object System.Drawing.PointF $s, $s),
        [System.Drawing.Color]::FromArgb(255, 0x4F, 0x7C, 0xFF), [System.Drawing.Color]::FromArgb(255, 0xB0, 0x5C, 0xFF))
    $g.FillPath($grad, $bg)

    # Мягкий блик сверху
    $shine = New-Object System.Drawing.Drawing2D.LinearGradientBrush (
        (New-Object System.Drawing.PointF 0, 0), (New-Object System.Drawing.PointF 0, ($s + 1)),
        [System.Drawing.Color]::FromArgb(60, 255, 255, 255), [System.Drawing.Color]::FromArgb(0, 255, 255, 255))
    $g.FillPath($shine, $bg)

    # Островок: чёрная «таблетка»
    $pw = $s * 0.64; $ph = [Math]::Max(4, $s * 0.22)
    $px = ($s - $pw) / 2; $py = $s * 0.30
    $pill = New-RoundRect $px $py $pw $ph ($ph / 2)
    $g.FillPath([System.Drawing.Brushes]::Black, $pill)

    # «Камера» и зелёный индикатор (на самых маленьких размерах — только индикатор)
    $dot = $ph * 0.42
    $cy = $py + ($ph - $dot) / 2
    if ($s -ge 24) {
        $cam = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 0x2A, 0x2A, 0x3A))
        $g.FillEllipse($cam, $px + $pw - $ph * 0.5 - $dot / 2, $cy, $dot, $dot)
    }
    $green = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 0x34, 0xC7, 0x59))
    $g.FillEllipse($green, $px + $ph * 0.5 - $dot / 2, $cy, $dot, $dot)

    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    return , $ms.ToArray()
}

# Собираем ICO: заголовок + каталог + PNG-картинки
$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$images = foreach ($s in $sizes) { , (New-IconPng $s) }

New-Item -ItemType Directory -Force 'Assets' | Out-Null
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $b = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$b); $w.Write([byte]$b); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'Assets\app.ico'), $out.ToArray())

# Превью для проверки глазами
[System.IO.File]::WriteAllBytes((Join-Path $env:TEMP 'di-shots\icon-256.png'), $images[-1])
[System.IO.File]::WriteAllBytes((Join-Path $env:TEMP 'di-shots\icon-32.png'), $images[3])
[System.IO.File]::WriteAllBytes((Join-Path $env:TEMP 'di-shots\icon-16.png'), $images[0])
Write-Host "Готово: Assets\app.ico"
