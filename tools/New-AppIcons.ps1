#requires -Version 7
using namespace System.Drawing
using namespace System.Drawing.Drawing2D
using namespace System.IO
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing.Common

function Fill-RoundedBox($g,$brush,[int]$x,[int]$y,[int]$width,[int]$height,[int]$d) {
    $path = [GraphicsPath]::new()
    $path.AddArc($x,$y,$d,$d,180,90)
    $path.AddArc(($x+$width-$d),$y,$d,$d,270,90)
    $path.AddArc(($x+$width-$d),($y+$height-$d),$d,$d,0,90)
    $path.AddArc($x,($y+$height-$d),$d,$d,90,90)
    $path.CloseFigure()
    $g.FillPath($brush,$path)
    $path.Dispose()
}

function New-Frame([int]$size,[bool]$live) {
    $image = [Bitmap]::new($size,$size)
    $g = [Graphics]::FromImage($image)
    $g.SmoothingMode = [SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [PixelOffsetMode]::Half
    $g.ScaleTransform(($size/256.0),($size/256.0))
    $blue = [LinearGradientBrush]::new([Point]::new(0,0),[Point]::new(256,256),
        [Color]::FromArgb(16,113,216),[Color]::FromArgb(9,29,90))
    $navy = [SolidBrush]::new([Color]::FromArgb(7,38,99))
    $cyan = [SolidBrush]::new([Color]::FromArgb(71,248,222))
    $signal = [Pen]::new($cyan,16)
    $signal.StartCap = $signal.EndCap = [LineCap]::Round
    Fill-RoundedBox $g $blue 4 4 248 248 56
    $g.DrawArc($signal,20,40,176,176,230,80)
    $g.DrawArc($signal,52,72,112,112,232,76)
    $g.FillPolygon([Brushes]::White,[Point[]]@(
        [Point]::new(172,133),[Point]::new(219,106),[Point]::new(219,205),[Point]::new(172,178)))
    Fill-RoundedBox $g ([Brushes]::White) 36 104 126 104 24
    $g.FillEllipse($navy,64,120,72,72)
    $g.FillEllipse($cyan,80,136,40,40)
    if ($live) {
        $g.FillEllipse($navy,148,148,108,108)
        $g.FillEllipse([Brushes]::White,156,156,92,92)
        $g.FillEllipse([Brushes]::Red,164,164,76,76)
    }
    $signal.Dispose()
    $blue.Dispose()
    $navy.Dispose()
    $cyan.Dispose()
    $g.Dispose()
    $stream = [MemoryStream]::new()
    $image.Save($stream,[Imaging.ImageFormat]::Png)
    $image.Dispose()
    $bytes = $stream.ToArray()
    $stream.Dispose()
    return ,$bytes
}

# ICO directory followed by one transparent PNG per Windows DPI size.
$sizes = 16,20,24,32,40,48,64,96,128,256
foreach ($name in 'LanCamera','LanCameraLive') {
    $frames = foreach ($s in $sizes) { New-Frame $s ($name -eq 'LanCameraLive') }
    $file = Join-Path $PSScriptRoot "../src/Icons/$name.ico"
    $writer = [BinaryWriter]::new([File]::Create($file))
    try {
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]$sizes.Count)
        $offset = 6 + 16 * $sizes.Count
        for ($i=0; $i -lt $sizes.Count; $i++) {
            $dim = [byte]($sizes[$i] % 256)
            $writer.Write([byte[]]@($dim,$dim,0,0))
            $writer.Write([uint16]1)
            $writer.Write([uint16]32)
            $writer.Write([int]$frames[$i].Length)
            $writer.Write([int]$offset)
            $offset += $frames[$i].Length
        }
        foreach ($frame in $frames) { $writer.Write([byte[]]$frame) }
    } finally { $writer.Dispose() }
}
