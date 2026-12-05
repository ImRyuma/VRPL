# Draws the program icon (assets\vrpl.ico): a dark rounded square with a frame-time line and a green "recording" dot.
# Sizes 16 to 256: 256 stored as PNG, the others as 32-bit bitmaps. Run again after changing the drawing.
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
$out = Join-Path $PSScriptRoot "..\assets\vrpl.ico"
$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = "AntiAlias"
    $g.Clear([System.Drawing.Color]::Transparent)
    $r = [single]($s * 0.22)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $w = [single]($s - 1)
    $path.AddArc(0, 0, $r, $r, 180, 90); $path.AddArc($w - $r, 0, $r, $r, 270, 90)
    $path.AddArc($w - $r, $w - $r, $r, $r, 0, 90); $path.AddArc(0, $w - $r, $r, $r, 90, 90); $path.CloseFigure()
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.Point]::new(0, 0)), ([System.Drawing.Point]::new(0, $s)),
        ([System.Drawing.Color]::FromArgb(38, 52, 82)), ([System.Drawing.Color]::FromArgb(20, 26, 40))
    $g.FillPath($bg, $path)
    # frame-time line: steady, one spike, steady
    $pts = @(0.12, 0.62), @(0.30, 0.62), @(0.40, 0.58), @(0.48, 0.30), @(0.56, 0.70), @(0.64, 0.60), @(0.88, 0.60)
    $line = [System.Drawing.PointF[]]($pts | ForEach-Object { [System.Drawing.PointF]::new([single]($_[0] * $s), [single]($_[1] * $s)) })
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(235, 240, 250)), ([single][Math]::Max(1.2, $s * 0.075))
    $pen.LineJoin = "Round"; $pen.StartCap = "Round"; $pen.EndCap = "Round"
    $g.DrawLines($pen, $line)
    $d = [single]($s * 0.26)
    $dot = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(40, 200, 90))
    $g.FillEllipse($dot, [single]($s * 0.68), [single]($s * 0.08), $d, $d)
    $g.Dispose()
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
$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $pngs[$i].Length
    $bw.Write([byte]($s % 256)); $bw.Write([byte]($s % 256)); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$len); $bw.Write([uint32]$offset)
    $offset += $len
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Close()
Write-Host "wrote $out"
