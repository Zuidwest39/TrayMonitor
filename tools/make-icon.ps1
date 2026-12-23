Add-Type -AssemblyName System.Drawing
$icoPath = Join-Path (Split-Path $PSScriptRoot -Parent) 'app.ico'
$sizes = 16,24,32,48,64,128,256
$pngs = New-Object System.Collections.Generic.List[byte[]]
foreach ($sz in $sizes) {
  $bmp = [System.Drawing.Bitmap]::new($sz, $sz, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
  $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
  $g.Clear([System.Drawing.Color]::Transparent)
  $f = [single]$sz
  $r = $f * 0.22
  $pad = [Math]::Max(0.5, $f * 0.03)
  $rect = [System.Drawing.RectangleF]::new($pad, $pad, $f - 2*$pad, $f - 2*$pad)
  $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
  $d = 2*$r
  $path.AddArc($rect.X, $rect.Y, $d, $d, 180, 90)
  $path.AddArc($rect.Right-$d, $rect.Y, $d, $d, 270, 90)
  $path.AddArc($rect.Right-$d, $rect.Bottom-$d, $d, $d, 0, 90)
  $path.AddArc($rect.X, $rect.Bottom-$d, $d, $d, 90, 90)
  $path.CloseFigure()
  $c1 = [System.Drawing.Color]::FromArgb(255, 56, 189, 248)
  $c2 = [System.Drawing.Color]::FromArgb(255, 37, 99, 235)
  $brush = [System.Drawing.Drawing2D.LinearGradientBrush]::new($rect, $c1, $c2, [single]55)
  $g.FillPath($brush, $path)
  $penW = [single][Math]::Max(1.6, $f * 0.095)
  $pen = [System.Drawing.Pen]::new([System.Drawing.Color]::White, $penW)
  $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
  $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
  $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
  $pts = [System.Drawing.PointF[]]@(
    [System.Drawing.PointF]::new($f*0.18, $f*0.56),
    [System.Drawing.PointF]::new($f*0.34, $f*0.56),
    [System.Drawing.PointF]::new($f*0.43, $f*0.36),
    [System.Drawing.PointF]::new($f*0.54, $f*0.72),
    [System.Drawing.PointF]::new($f*0.63, $f*0.50),
    [System.Drawing.PointF]::new($f*0.82, $f*0.50)
  )
  $g.DrawLines($pen, $pts)
  $pen.Dispose(); $brush.Dispose(); $path.Dispose(); $g.Dispose()
  $ms = [System.IO.MemoryStream]::new()
  $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
  $pngs.Add($ms.ToArray())
  $bmp.Dispose(); $ms.Dispose()
}
$fs = [System.IO.File]::Create($icoPath)
$bw = [System.IO.BinaryWriter]::new($fs)
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16*$sizes.Count
for ($i=0; $i -lt $sizes.Count; $i++) {
  $sz = $sizes[$i]
  $dim = if ($sz -ge 256) { [byte]0 } else { [byte]$sz }
  $bw.Write($dim); $bw.Write($dim)
  $bw.Write([byte]0); $bw.Write([byte]0)
  $bw.Write([uint16]1); $bw.Write([uint16]32)
  $bw.Write([uint32]$pngs[$i].Length); $bw.Write([uint32]$offset)
  $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Flush(); $bw.Dispose(); $fs.Dispose()
Write-Output "ICO written: $icoPath ($((Get-Item $icoPath).Length) bytes)"

