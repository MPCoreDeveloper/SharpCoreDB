#requires -Version 5.1
<#
    Renders the LinkedIn promo images for the DiskANN announcement.

    Usage (from the repository root):
        powershell -ExecutionPolicy Bypass -File docs/promo/linkedin/make-images.ps1

    Output (next to this script):
        did-you-know-diskann.png   1200x1200  "Did you know SharpCoreDB also has ... DiskANN"
        one-file-vectors.png       1200x1200  "Your database shouldn't need a second database for vectors"

    Everything is drawn with System.Drawing (no external tooling), so the images are reproducible.
#>
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

$outDir = Split-Path -Parent $MyInvocation.MyCommand.Path

function New-Canvas([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    return @{ Bitmap = $bmp; Graphics = $g; Size = $size }
}

function Fill-Gradient($g, [int]$w, [int]$h, [string]$from, [string]$to, [single]$angle = 60) {
    $rect = New-Object System.Drawing.RectangleF 0, 0, $w, $h
    $c1 = [System.Drawing.ColorTranslator]::FromHtml($from)
    $c2 = [System.Drawing.ColorTranslator]::FromHtml($to)
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, $c1, $c2, $angle
    $g.FillRectangle($brush, $rect)
    $brush.Dispose()
}

function Add-DotGrid($g, [int]$w, [int]$h, [string]$color, [int]$step, [int]$dot) {
    $c = [System.Drawing.ColorTranslator]::FromHtml($color)
    $brush = New-Object System.Drawing.SolidBrush $c
    for ($x = $step; $x -lt $w; $x += $step) {
        for ($y = $step; $y -lt $h; $y += $step) {
            $g.FillEllipse($brush, $x, $y, $dot, $dot)
        }
    }
    $brush.Dispose()
}

function New-RoundPath([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function Draw-Chip($g, [single]$x, [single]$y, [single]$w, [single]$h, [string]$fill, [string]$stroke, [string]$text, [single]$fontSize, [string]$textColor) {
    $path = New-RoundPath $x $y $w $h 22
    $fillBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml($fill))
    $pen = New-Object System.Drawing.Pen ([System.Drawing.ColorTranslator]::FromHtml($stroke)), 2
    $g.FillPath($fillBrush, $path)
    $g.DrawPath($pen, $path)
    $font = New-Object System.Drawing.Font 'Segoe UI', $fontSize, ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
    $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml($textColor))
    $sf = New-Object System.Drawing.StringFormat
    $sf.Alignment = [System.Drawing.StringAlignment]::Center
    $sf.LineAlignment = [System.Drawing.StringAlignment]::Center
    $g.DrawString($text, $font, $brush, (New-Object System.Drawing.RectangleF $x, $y, $w, $h), $sf)
    $font.Dispose(); $brush.Dispose(); $sf.Dispose(); $fillBrush.Dispose(); $pen.Dispose(); $path.Dispose()
}

function Draw-Text($g, [single]$x, [single]$y, [single]$w, [string]$text, [single]$fontSize, [string]$color, [string]$style = 'Regular', [single]$lineHeightFactor = 1.12) {
    $fs = [System.Drawing.FontStyle]::$style
    $font = New-Object System.Drawing.Font 'Segoe UI', $fontSize, $fs, ([System.Drawing.GraphicsUnit]::Pixel)
    $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml($color))
    $sf = New-Object System.Drawing.StringFormat
    $size = $g.MeasureString($text, $font, [int]$w, $sf)
    $g.DrawString($text, $font, $brush, (New-Object System.Drawing.RectangleF $x, $y, $w, ($size.Height * $lineHeightFactor + 8)), $sf)
    $font.Dispose(); $brush.Dispose(); $sf.Dispose()
    return $size.Height
}

function Draw-CenteredText($g, [single]$x, [single]$y, [single]$w, [single]$h, [string]$text, [single]$fontSize, [string]$color) {
    $font = New-Object System.Drawing.Font 'Segoe UI', $fontSize, ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
    $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml($color))
    $sf = New-Object System.Drawing.StringFormat
    $sf.Alignment = [System.Drawing.StringAlignment]::Center
    $sf.LineAlignment = [System.Drawing.StringAlignment]::Center
    $g.DrawString($text, $font, $brush, (New-Object System.Drawing.RectangleF $x, $y, $w, $h), $sf)
    $font.Dispose(); $brush.Dispose(); $sf.Dispose()
}

function Draw-Tile($g, [single]$x, [single]$y, [single]$w, [single]$h, [string]$fill, [string]$stroke, [string]$big, [string]$bigColor, [string]$small, [string]$smallColor) {
    $path = New-RoundPath $x $y $w $h 26
    $fillBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml($fill))
    $pen = New-Object System.Drawing.Pen ([System.Drawing.ColorTranslator]::FromHtml($stroke)), 2
    $g.FillPath($fillBrush, $path)
    $g.DrawPath($pen, $path)
    Draw-CenteredText $g $x ($y + 42) $w 76 $big 46 $bigColor
    Draw-CenteredText $g $x ($y + 122) ($w - 16) 60 $small 22 $smallColor
    $fillBrush.Dispose(); $pen.Dispose(); $path.Dispose()
}

# ---------------------------------------------------------------------------
# Image 1 — "Did you know SharpCoreDB also has ... DiskANN"
# ---------------------------------------------------------------------------
$c = New-Canvas 1200
$g = $c.Graphics
Fill-Gradient $g 1200 1200 '#070B18' '#131C34' 55
Add-DotGrid $g 1200 1200 '#1B2740' 60 2

Draw-Chip $g 70 64 560 48 '#0F1A30' '#24344F' 'SHARPCOREDB  ·  .NET 11  ·  MIT' 20 '#8FA3C0'

$y = 150
$h = Draw-Text $g 70 $y 1060 'Did you know SharpCoreDB also has…' 52 '#FFFFFF' 'Bold'
$y += $h + 6
$y += Draw-Text $g 66 $y 1060 'DiskANN' 150 '#38BDF8' 'Bold'
$y += 4
$y += Draw-Text $g 72 $y 1040 'a Vamana graph vector index — in pure C#, inside one encrypted .scdb file.' 34 '#C7D2E5' 'Regular'
$y += 14

$chips = @(
    'CREATE VECTOR INDEX … USING DISKANN',
    '22.5× faster than the exact scan at 100K vectors*',
    'Incremental insert — no rebuild; tombstones + compaction',
    'GraphRAG + BM25 hybrid retrieval, fused by rank'
)
foreach ($chip in $chips) {
    Draw-Chip $g 70 $y 1060 76 '#0F1A30' '#24344F' $chip 28 '#E6EDF7'
    $y += 76 + 18
}

$y += 6
[void](Draw-Text $g 70 $y 1060 '* 100,000 × 128-dim vectors, 3 build passes, recall@10 73.0% vs the exact index — docs/Vectors/PERFORMANCE_NOTES.md' 20 '#7C8BA5' 'Regular')

Draw-CenteredText $g 70 1104 1060 40 'github.com/MPCoreDeveloper/SharpCoreDB' 26 '#E2E8F0'

$c.Bitmap.Save((Join-Path $outDir 'did-you-know-diskann.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $c.Bitmap.Dispose()

# ---------------------------------------------------------------------------
# Image 2 — "Your database shouldn't need a second database for vectors"
# ---------------------------------------------------------------------------
$c = New-Canvas 1200
$g = $c.Graphics
Fill-Gradient $g 1200 1200 '#0A0F1E' '#1B1230' 55
Add-DotGrid $g 1200 1200 '#1E1C3A' 60 2

Draw-Chip $g 70 64 420 48 '#141226' '#2C2A4A' 'SHARPCOREDB  ·  VECTORS' 20 '#A5B4FC'

$y = 150
$y += (Draw-Text $g 70 $y 1060 "Your database shouldn't need a second database for vectors." 60 '#FFFFFF' 'Bold') + 10
$y += (Draw-Text $g 72 $y 1040 'AES-256-GCM encrypted SQL, BM25 keyword search and a DiskANN (Vamana) vector index — in one .scdb file.' 32 '#C7D2E5' 'Regular') + 26

Draw-Tile $g 70 $y 336 210 '#141226' '#2C2A4A' '1 file' '#FBBF24' 'encrypted at rest' '#9FB0C8'
Draw-Tile $g 432 $y 336 210 '#141226' '#2C2A4A' '0 native' '#38BDF8' 'pure C# / .NET 11' '#9FB0C8'
Draw-Tile $g 794 $y 336 210 '#141226' '#2C2A4A' '3 engines' '#A78BFA' 'FLAT · HNSW · DISKANN' '#9FB0C8'
$y += 210 + 30
Draw-Chip $g 70 $y 1060 76 '#141226' '#2C2A4A' 'CREATE VECTOR INDEX vx ON docs(embedding) USING DISKANN;' 28 '#E6EDF7'
$y += 76 + 26

$y += (Draw-Text $g 70 $y 1060 'Measured, not claimed: 7.0× at 80.6% recall@10 over the exact scan, 22.5× at 73.0% — 100,000 vectors, 184 bytes per query.' 26 '#CBD5E1' 'Regular') + 8
[void](Draw-Text $g 70 $y 1060 'GraphRAG · hybrid BM25 + vector fusion · content-verified index artifacts · MIT' 24 '#8FA3C0' 'Regular')

Draw-CenteredText $g 70 1104 1060 40 'github.com/MPCoreDeveloper/SharpCoreDB' 26 '#E2E8F0'

$c.Bitmap.Save((Join-Path $outDir 'one-file-vectors.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $c.Bitmap.Dispose()

Write-Output "Written to $outDir"

