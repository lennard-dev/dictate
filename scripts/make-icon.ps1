<#
.SYNOPSIS
  Draws the Scribe app icon (assets/scribe.ico): a rounded indigo square with a white
  voice waveform. Re-run after changing the design; the tray icons in TrayIcons.cs use
  the same shapes.
#>
param([string]$Out = (Join-Path $PSScriptRoot '..\assets\scribe.ico'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-RoundedRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-IconFrame([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    $inset = [single]($size * 0.04)
    $side = [single]($size - 2 * $inset)
    $bg = New-RoundedRect $inset $inset $side $side ([single]($size * 0.22))
    $top = [System.Drawing.Color]::FromArgb(255, 99, 102, 241)    # indigo 500
    $bottom = [System.Drawing.Color]::FromArgb(255, 79, 70, 229)  # indigo 600
    $rect = New-Object System.Drawing.RectangleF $inset, $inset, $side, $side
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, $top, $bottom, 90
    $g.FillPath($brush, $bg)

    # Waveform: 5 bars (3 at tiny sizes), rounded caps.
    if ($size -le 20) { $heights = @(0.40, 0.78, 0.40) } else { $heights = @(0.30, 0.62, 0.92, 0.62, 0.30) }
    $n = $heights.Count
    $area = $side * 0.56
    $barW = [single]($area / ($n * 2 - 1))
    $x0 = [single]($size / 2 - $area / 2)
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    for ($i = 0; $i -lt $n; $i++) {
        $h = [single]([Math]::Max($barW, $side * 0.56 * $heights[$i]))
        $bx = [single]($x0 + $i * 2 * $barW)
        $by = [single]($size / 2 - $h / 2)
        $bar = New-RoundedRect $bx $by $barW $h ([single]($barW / 2))
        $g.FillPath($white, $bar)
    }
    $g.Dispose()
    return $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$pngs = foreach ($s in $sizes) {
    $bmp = New-IconFrame $s
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , $ms.ToArray()
}

# ICO container with PNG-compressed frames (supported since Windows Vista).
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
$fs = [System.IO.File]::Create($Out)
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $dim = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $w.Write($p) }
$w.Dispose()
Write-Host "Wrote $Out"
