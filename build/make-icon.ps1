# Generates assets\app.ico (multi-size, PNG-compressed) with no external tools.
param(
    [string]$Output = (Join-Path (Split-Path -Parent $PSScriptRoot) 'assets\app.ico')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing

function New-LogoBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality

    $s = $size / 256.0

    function RoundedRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
        $path = New-Object System.Drawing.Drawing2D.GraphicsPath
        $d = $r * 2
        $path.AddArc($x, $y, $d, $d, 180, 90)
        $path.AddArc(($x + $w - $d), $y, $d, $d, 270, 90)
        $path.AddArc(($x + $w - $d), ($y + $h - $d), $d, $d, 0, 90)
        $path.AddArc($x, ($y + $h - $d), $d, $d, 90, 90)
        $path.CloseFigure()
        return $path
    }

    # Background tile
    $bgPath = RoundedRect (16 * $s) (16 * $s) (224 * $s) (224 * $s) (52 * $s)
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(0, 0)),
        (New-Object System.Drawing.PointF($size, $size)),
        [System.Drawing.Color]::FromArgb(255, 59, 130, 246),
        [System.Drawing.Color]::FromArgb(255, 29, 78, 216))
    $g.FillPath($bgBrush, $bgPath)

    # Page
    $pagePath = RoundedRect (76 * $s) (46 * $s) (104 * $s) (164 * $s) (10 * $s)
    $g.FillPath([System.Drawing.Brushes]::White, $pagePath)

    # Text lines
    $lineBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 191, 219, 254))
    $g.FillRectangle($lineBrush, (94 * $s), (86 * $s), (68 * $s), (9 * $s))
    $g.FillRectangle($lineBrush, (94 * $s), (108 * $s), (68 * $s), (9 * $s))
    $g.FillRectangle($lineBrush, (94 * $s), (130 * $s), (46 * $s), (9 * $s))

    # Faint "scan" beam across the page
    $beamBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(235, 255, 255, 255))
    $beam = RoundedRect (62 * $s) (152 * $s) (132 * $s) (14 * $s) (7 * $s)
    $g.FillPath($beamBrush, $beam)

    # Blue dot under the beam, like a scanner light
    $dotBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 96, 165, 250))
    $g.FillEllipse($dotBrush, (118 * $s), (182 * $s), (20 * $s), (20 * $s))

    $g.Dispose()
    return $bmp
}

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$images = @{}
foreach ($size in $sizes) { $images[$size] = New-LogoBitmap $size }

$dir = Split-Path -Parent $Output
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }

$fs = [System.IO.File]::Create($Output)
$bw = New-Object System.IO.BinaryWriter($fs)

function Write-Png([System.Drawing.Bitmap]$bmp) {
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bytes = $ms.ToArray()
    $ms.Dispose()
    # The comma stops PowerShell from unrolling the byte array into single bytes.
    return ,$bytes
}

$payloads = @()
foreach ($size in $sizes) { $payloads += ,(Write-Png $images[$size]) }

# ICONDIR
$bw.Write([uint16]0)   # reserved
$bw.Write([uint16]1)   # type: icon
$bw.Write([uint16]$sizes.Count)

$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $size = $sizes[$i]
    $data = $payloads[$i]
    $bw.Write([byte]($(if ($size -ge 256) { 0 } else { $size })))
    $bw.Write([byte]($(if ($size -ge 256) { 0 } else { $size })))
    $bw.Write([byte]0)   # palette
    $bw.Write([byte]0)   # reserved
    $bw.Write([uint16]1) # planes
    $bw.Write([uint16]32)
    $bw.Write([uint32]$data.Length)
    $bw.Write([uint32]$offset)
    $offset += $data.Length
}
foreach ($data in $payloads) { $bw.Write($data) }

$bw.Flush()
$bw.Dispose()
$fs.Dispose()
foreach ($size in $sizes) { $images[$size].Dispose() }

Write-Host "Wrote $Output ($((Get-Item $Output).Length) bytes)"
