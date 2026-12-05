# Draws the VRPL logo: a VR headset with a measure trace across its visor, white thin lines on NewLink's blue-violet
# gradient (#6d86ff to #a77cf6). Writes assets\vrpl.ico (program, window and installer icon; 16 to 256 px: 256 as PNG,
# the others as 32-bit bitmaps) and assets\logo.png (512 px, README). assets\logo.svg is the same drawing by hand: keep
# both in step. Coordinates below are in a 150 x 150 box.
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
$assets = Join-Path $PSScriptRoot "..\assets"

function Add-Quad($path, [single[]]$p0, [single[]]$q, [single[]]$p2) {
    # quadratic Bezier as a cubic one
    $c1x = $p0[0] + 2 / 3 * ($q[0] - $p0[0]); $c1y = $p0[1] + 2 / 3 * ($q[1] - $p0[1])
    $c2x = $p2[0] + 2 / 3 * ($q[0] - $p2[0]); $c2y = $p2[1] + 2 / 3 * ($q[1] - $p2[1])
    $path.AddBezier($p0[0], $p0[1], [single]$c1x, [single]$c1y, [single]$c2x, [single]$c2y, $p2[0], $p2[1])
}

function New-Logo([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = "AntiAlias"
    $g.PixelOffsetMode = "HighQuality"
    $g.Clear([System.Drawing.Color]::Transparent)
    $k = $s / 150.0
    # rounded square with the gradient
    $r = [single](34 * $k * 2); $w = [single]($s - 0.5)
    $sq = New-Object System.Drawing.Drawing2D.GraphicsPath
    $sq.AddArc(0, 0, $r, $r, 180, 90); $sq.AddArc($w - $r, 0, $r, $r, 270, 90)
    $sq.AddArc($w - $r, $w - $r, $r, $r, 0, 90); $sq.AddArc(0, $w - $r, $r, $r, 90, 90); $sq.CloseFigure()
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0, 0)), ([System.Drawing.PointF]::new($s, [single]($s * 0.6))),
        ([System.Drawing.Color]::FromArgb(0x6d, 0x86, 0xff)), ([System.Drawing.Color]::FromArgb(0xa7, 0x7c, 0xf6))
    $g.FillPath($grad, $sq)
    # The glyph is drawn larger on small icons so it stays readable in the taskbar and the title bar.
    $zoom = if ($s -le 24) { 1.45 } elseif ($s -le 48) { 1.3 } else { 1.12 }
    $m = New-Object System.Drawing.Drawing2D.Matrix
    $m.Translate([single]($s / 2), [single]($s / 2))
    $m.Scale([single]($k * $zoom), [single]($k * $zoom))
    $m.Translate(-75, -77)
    $hs = New-Object System.Drawing.Drawing2D.GraphicsPath
    Add-Quad $hs @(38, 62) @(38, 50) @(50, 50); $hs.AddLine(50, 50, 100, 50)
    Add-Quad $hs @(100, 50) @(112, 50) @(112, 62); $hs.AddLine(112, 62, 112, 92)
    Add-Quad $hs @(112, 92) @(112, 104) @(100, 104); $hs.AddLine(100, 104, 88, 104)
    Add-Quad $hs @(88, 104) @(82, 104) @(79, 97); $hs.AddLine(79, 97, 75, 90); $hs.AddLine(75, 90, 71, 97)
    Add-Quad $hs @(71, 97) @(68, 104) @(62, 104); $hs.AddLine(62, 104, 50, 104)
    Add-Quad $hs @(50, 104) @(38, 104) @(38, 92); $hs.CloseFigure()
    $tr = New-Object System.Drawing.Drawing2D.GraphicsPath
    $tr.AddLines([System.Drawing.PointF[]]@([System.Drawing.PointF]::new(50, 84), [System.Drawing.PointF]::new(62, 84), [System.Drawing.PointF]::new(70, 68),
        [System.Drawing.PointF]::new(80, 90), [System.Drawing.PointF]::new(88, 76), [System.Drawing.PointF]::new(100, 76)))
    $hs.Transform($m); $tr.Transform($m)
    $pw = [single][Math]::Max(1.3, 6 * $k * $zoom * $(if ($s -le 24) { 1.25 } else { 1 }))
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), $pw
    $pen.LineJoin = "Round"; $pen.StartCap = "Round"; $pen.EndCap = "Round"
    $g.DrawPath($pen, $hs)
    $g.DrawPath($pen, $tr)
    $g.Dispose()
    return $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$frames = foreach ($s in $sizes) {
    $bmp = New-Logo $s
    $ms = New-Object System.IO.MemoryStream
    if ($s -ge 256) {
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    } else {
        # Classic 32-bit DIB (BGRA, bottom-up, then an empty AND mask): readable by every icon reader, .NET's included.
        $bw2 = New-Object System.IO.BinaryWriter $ms
        $bw2.Write([uint32]40); $bw2.Write([int32]$s); $bw2.Write([int32]($s * 2)); $bw2.Write([uint16]1); $bw2.Write([uint16]32)
        $bw2.Write([uint32]0); $bw2.Write([uint32]($s * $s * 4)); $bw2.Write([int32]0); $bw2.Write([int32]0); $bw2.Write([uint32]0); $bw2.Write([uint32]0)
        for ($y = $s - 1; $y -ge 0; $y--) {
            for ($x = 0; $x -lt $s; $x++) { $c = $bmp.GetPixel($x, $y); $bw2.Write([byte]$c.B); $bw2.Write([byte]$c.G); $bw2.Write([byte]$c.R); $bw2.Write([byte]$c.A) }
        }
        $maskRow = [int]([Math]::Ceiling($s / 32.0) * 4)
        $bw2.Write((New-Object byte[] ($maskRow * $s)))
        $bw2.Flush()
    }
    $bmp.Dispose()
    , $ms.ToArray()
}
$out = Join-Path $assets "vrpl.ico"
$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $frames[$i].Length
    $bw.Write([byte]($s % 256)); $bw.Write([byte]($s % 256)); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$len); $bw.Write([uint32]$offset)
    $offset += $len
}
foreach ($f in $frames) { $bw.Write($f) }
$bw.Close()
Write-Host "wrote $out"

$png = New-Logo 512
$png.Save((Join-Path $assets "logo.png"), [System.Drawing.Imaging.ImageFormat]::Png)
$png.Dispose()
Write-Host "wrote $(Join-Path $assets 'logo.png')"
