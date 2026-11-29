# Иконки PWA из маскота Оттиса: бумажный фон + Оттис по центру. Запуск (Windows PowerShell 5 или pwsh на Windows):
#   powershell -ExecutionPolicy Bypass -File web/scripts/make-icons.ps1
Add-Type -AssemblyName System.Drawing
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'public/ottis.png'
$out = Join-Path $root 'public/icons'
New-Item -ItemType Directory -Force $out | Out-Null
$ottis = [System.Drawing.Image]::FromFile($src)
$paper = [System.Drawing.ColorTranslator]::FromHtml('#f4ebe0')
$ink = [System.Drawing.ColorTranslator]::FromHtml('#3a2a20')

function Make-Icon([int]$size, [double]$scale, [string]$name, [bool]$frame) {
  $bmp = New-Object System.Drawing.Bitmap $size, $size
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = 'AntiAlias'; $g.InterpolationMode = 'HighQualityBicubic'; $g.PixelOffsetMode = 'HighQuality'
  $g.Clear($paper)
  if ($frame) {
    # уголки-«штамп», как у логотипа
    $pen = New-Object System.Drawing.Pen $ink, ([float]($size * 0.03))
    $m = [float]($size * 0.1); $l = [float]($size * 0.16); $e = [float]($size - $m)
    $g.DrawLines($pen, [System.Drawing.PointF[]]@((New-Object System.Drawing.PointF $m, ($m + $l)), (New-Object System.Drawing.PointF $m, $m), (New-Object System.Drawing.PointF ($m + $l), $m)))
    $g.DrawLines($pen, [System.Drawing.PointF[]]@((New-Object System.Drawing.PointF ($e - $l), $e), (New-Object System.Drawing.PointF $e, $e), (New-Object System.Drawing.PointF $e, ($e - $l))))
  }
  $w = $size * $scale; $h = $w * $ottis.Height / $ottis.Width
  if ($h -gt $size * $scale) { $h = $size * $scale; $w = $h * $ottis.Width / $ottis.Height }
  $g.DrawImage($ottis, [float](($size - $w) / 2), [float](($size - $h) / 2 + $size * 0.02), [float]$w, [float]$h)
  $bmp.Save((Join-Path $out $name), [System.Drawing.Imaging.ImageFormat]::Png)
  $g.Dispose(); $bmp.Dispose()
}

Make-Icon 192 0.62 'icon-192.png' $true
Make-Icon 512 0.62 'icon-512.png' $true
Make-Icon 512 0.5 'maskable-512.png' $false   # безопасная зона маски — 80 %, Оттис в 50 %
Make-Icon 180 0.62 'apple-touch-icon.png' $true
Make-Icon 64 0.8 'favicon-64.png' $false
$ottis.Dispose()
Get-ChildItem $out | Select-Object Name, Length
