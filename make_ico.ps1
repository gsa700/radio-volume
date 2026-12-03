# Radio Volume - Copyright (C) 2026 David Erickson
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Draws app.ico(the white radio mark on a blue rounded square) at every size Windows asks for.
# Run:  powershell -File make_ico.ps1
Add-Type -AssemblyName System.Drawing

function New-PointF([single]$x, [single]$y) { New-Object System.Drawing.PointF $x, $y }

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$images = @()
foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.ScaleTransform($s / 64.0, $s / 64.0)   # the drawing below is laid out on a 64 x 64 grid

    # Background: rounded square with a top-to-bottom blue gradient.
    $r = 14; $d = 2 * $r; $x = 2; $y = 2; $w = 60; $h = 60
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-PointF 0 0), (New-PointF 0 64), `
        ([System.Drawing.Color]::FromArgb(64, 168, 245)), ([System.Drawing.Color]::FromArgb(22, 92, 196))
    $g.FillPath($brush, $path)

    # The radio mark, the same shape Theme.DrawRadio draws for the tray icon (a 16 x 16 grid),
    # placed in the middle of the square at 2.75x.
    $g.TranslateTransform(10, 9.5)
    $g.ScaleTransform(2.75, 2.75)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), 1.5
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
    # [single] casts matter: without them PowerShell picks the integer overloads and rounds the shape.
    $g.DrawLine($pen, [single]4.5, [single]1.5, [single]4.5, [single]5.5)   # antenna
    [single]$rx = 1.5; [single]$ry = 5.5; [single]$rw = 13; [single]$rh = 9; [single]$rd = 4   # body
    $body = New-Object System.Drawing.Drawing2D.GraphicsPath
    $body.AddArc($rx, $ry, $rd, $rd, [single]180, [single]90)
    $body.AddArc([single]($rx + $rw - $rd), $ry, $rd, $rd, [single]270, [single]90)
    $body.AddArc([single]($rx + $rw - $rd), [single]($ry + $rh - $rd), $rd, $rd, [single]0, [single]90)
    $body.AddArc($rx, [single]($ry + $rh - $rd), $rd, $rd, [single]90, [single]90)
    $body.CloseFigure()
    $g.DrawPath($pen, $body)
    $track = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(90, 255, 255, 255)), 2.2   # level bar
    $track.StartCap = 'Round'; $track.EndCap = 'Round'
    $g.DrawLine($track, [single]4.5, [single]10, [single]11.5, [single]10)
    $fill = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), 2.2
    $fill.StartCap = 'Round'; $fill.EndCap = 'Round'
    $g.DrawLine($fill, [single]4.5, [single]10, [single]9, [single]10)

    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $images += , $ms.ToArray()
    $bmp.Dispose()
}

# Assemble the .ico: header, one 16-byte directory entry per size, then the PNG data.
$out = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $out
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$images[$i].Length); $bw.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $bw.Write($img) }
$target = Join-Path $PSScriptRoot 'app.ico'
[System.IO.File]::WriteAllBytes($target, $out.ToArray())
"Wrote $target ($($out.Length) bytes)"
