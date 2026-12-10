# Generate app.ico for the tray.
#
#   powershell -ExecutionPolicy Bypass -File deploy\make-icon.ps1
#
# The icon is a dark rounded tile with a pulse waveform, drawn at several sizes
# and packed into one .ico. Entries are classic 32bpp DIB images rather than PNG
# because walk loads icons with LoadIconWithScaleDown, which rejects PNG
# compressed entries.

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing

$sizes = @(16, 24, 32, 48, 256)
$images = @()

foreach ($size in $sizes) {

    $bitmap = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)

    $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $graphics.Clear([System.Drawing.Color]::Transparent)

    $inset = [math]::Max(0.5, $size * 0.035)
    $radius = $size * 0.20
    $diameter = $radius * 2

    $path = New-Object System.Drawing.Drawing2D.GraphicsPath

    $path.AddArc($inset, $inset, $diameter, $diameter, 180, 90)
    $path.AddArc($size - $inset - $diameter, $inset, $diameter, $diameter, 270, 90)
    $path.AddArc($size - $inset - $diameter, $size - $inset - $diameter, $diameter, $diameter, 0, 90)
    $path.AddArc($inset, $size - $inset - $diameter, $diameter, $diameter, 90, 90)
    $path.CloseFigure()

    $background = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 13, 17, 23))
    $graphics.FillPath($background, $path)

    $borderWidth = [math]::Max(0.75, $size * 0.025)
    $border = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 44, 56, 71), $borderWidth)
    $graphics.DrawPath($border, $path)

    $waveWidth = [math]::Max(1.4, $size * 0.075)
    $wave = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 69, 224, 200), $waveWidth)

    $wave.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $wave.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $wave.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round

    $points = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF(($size * 0.15), ($size * 0.56))),
        (New-Object System.Drawing.PointF(($size * 0.31), ($size * 0.56))),
        (New-Object System.Drawing.PointF(($size * 0.41), ($size * 0.30))),
        (New-Object System.Drawing.PointF(($size * 0.52), ($size * 0.76))),
        (New-Object System.Drawing.PointF(($size * 0.62), ($size * 0.44))),
        (New-Object System.Drawing.PointF(($size * 0.71), ($size * 0.56))),
        (New-Object System.Drawing.PointF(($size * 0.85), ($size * 0.56)))
    )

    $graphics.DrawLines($wave, $points)

    $wave.Dispose()
    $border.Dispose()
    $background.Dispose()
    $path.Dispose()
    $graphics.Dispose()

    # Read the pixels back as 32bpp BGRA, which is what a DIB icon stores.

    $rectangle = New-Object System.Drawing.Rectangle(0, 0, $size, $size)
    $locked = $bitmap.LockBits($rectangle, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)

    $stride = $locked.Stride
    $pixels = New-Object byte[] ($stride * $size)
    [System.Runtime.InteropServices.Marshal]::Copy($locked.Scan0, $pixels, 0, $pixels.Length)

    $bitmap.UnlockBits($locked)
    $bitmap.Dispose()

    # Each icon image is a BITMAPINFOHEADER, a bottom-up BGRA bitmap and a
    # one bit transparency mask. The mask stays zero because the alpha channel
    # already carries the shape.

    $maskStride = [math]::Floor(($size + 31) / 32) * 4
    $maskSize = $maskStride * $size
    $imageSize = ($size * 4 * $size) + $maskSize

    $stream = New-Object System.IO.MemoryStream
    $writer = New-Object System.IO.BinaryWriter($stream)

    $writer.Write([UInt32]40)
    $writer.Write([Int32]$size)
    $writer.Write([Int32]($size * 2))
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]32)
    $writer.Write([UInt32]0)
    $writer.Write([UInt32]$imageSize)
    $writer.Write([Int32]0)
    $writer.Write([Int32]0)
    $writer.Write([UInt32]0)
    $writer.Write([UInt32]0)

    for ($row = $size - 1; $row -ge 0; $row--) {

        $writer.Write($pixels, ($row * $stride), ($size * 4))
    }

    $writer.Write((New-Object byte[] $maskSize), 0, $maskSize)

    $writer.Flush()
    $images += ,$stream.ToArray()

    $writer.Dispose()
    $stream.Dispose()
}

$output = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter($output)

$writer.Write([UInt16]0)
$writer.Write([UInt16]1)
$writer.Write([UInt16]$images.Count)

$offset = 6 + (16 * $images.Count)

for ($index = 0; $index -lt $images.Count; $index++) {

    $size = $sizes[$index]
    $dimension = if ($size -ge 256) { 0 } else { $size }

    $writer.Write([Byte]$dimension)
    $writer.Write([Byte]$dimension)
    $writer.Write([Byte]0)
    $writer.Write([Byte]0)
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]32)
    $writer.Write([UInt32]$images[$index].Length)
    $writer.Write([UInt32]$offset)

    $offset += $images[$index].Length
}

foreach ($image in $images) {

    $writer.Write($image)
}

$writer.Flush()

$target = Join-Path (Split-Path -Parent $PSScriptRoot) 'app.ico'

[System.IO.File]::WriteAllBytes($target, $output.ToArray())

$writer.Dispose()
$output.Dispose()

Write-Output "wrote $target ($((Get-Item $target).Length) bytes)"
