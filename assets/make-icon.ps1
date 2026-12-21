# Draws the brick-wall icon at several sizes and writes assets\JobfulGamer.ico (PNG images inside an .ico).
Add-Type -AssemblyName System.Drawing
$sizes = 16, 24, 32, 48, 64, 128, 256
$images = foreach ($size in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $row = $size / 4.0; $brick = $size / 2.0
    $fill = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(214, 92, 64))
    $mortar = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(40, 20, 16)), ([Math]::Max(1, $size / 16.0))
    for ($r = 0; $r -lt 4; $r++) {
        $x = if ($r % 2 -eq 0) { 0 } else { -$brick / 2 }
        for (; $x -lt $size; $x += $brick) {
            $g.FillRectangle($fill, [single]$x, [single]($r * $row), [single]$brick, [single]$row)
            $g.DrawRectangle($mortar, [single]$x, [single]($r * $row), [single]$brick, [single]$row)
        }
    }
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , $ms.ToArray()
}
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
[System.IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'JobfulGamer.ico'), $out.ToArray())
"wrote JobfulGamer.ico"
