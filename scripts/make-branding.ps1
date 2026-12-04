<#
.SYNOPSIS
  Generates the branding assets from assets/branding/logo-4telecom.png:
  app.ico (program icon), WixUIBanner.bmp (493x58) and WixUIDialog.bmp (493x312) for the MSI dialogs.
  Re-run after replacing the logo. Output: assets/branding/.
#>
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
$dir = Join-Path (Split-Path -Parent $PSScriptRoot) "assets\branding"
$logo = [Drawing.Image]::FromFile((Join-Path $dir "logo-4telecom.png"))
$green = [Drawing.Color]::FromArgb(0xB1, 0xC9, 0x03)
$dark = [Drawing.Color]::FromArgb(0x1A, 0x17, 0x1B)
$markWidth = 49   # the green "4" occupies the first 49 columns of the 400x46 logo

function New-Canvas([int]$w, [int]$h, [Drawing.Color]$bg) {
    $bmp = New-Object Drawing.Bitmap $w, $h, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = "AntiAlias"; $g.InterpolationMode = "HighQualityBicubic"; $g.PixelOffsetMode = "HighQuality"; $g.TextRenderingHint = "AntiAliasGridFit"
    $g.Clear($bg)
    return @($bmp, $g)
}
# The green "4" traced as a polygon in logo pixel coordinates (49 x 46), so it stays sharp at any size.
$markPoints = @(7,0, 12.5,0, 22,3, 18.6,22.6, 25,22.6, 25,9.4, 40,9.4, 40,22.6, 48.6,22.6, 48.6,37, 40,37, 40,46, 25,46, 25,37, 0,37, 7,0)
function Draw-Mark($g, [float]$x, [float]$y, [float]$h) {
    $k = $h / 46.0
    $pts = for ($i = 0; $i -lt $markPoints.Count; $i += 2) { New-Object Drawing.PointF ($x + $markPoints[$i] * $k), ($y + $markPoints[$i + 1] * $k) }
    $g.FillPolygon((New-Object Drawing.SolidBrush $green), [Drawing.PointF[]]$pts)
}
function Save-Bmp($bmp, $name) {
    # MSI dialogs need a plain 24-bit bitmap.
    $flat = New-Object Drawing.Bitmap $bmp.Width, $bmp.Height, ([Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [Drawing.Graphics]::FromImage($flat); $g.Clear([Drawing.Color]::White); $g.DrawImage($bmp, 0, 0, $bmp.Width, $bmp.Height); $g.Dispose()
    $flat.Save((Join-Path $dir $name), [Drawing.Imaging.ImageFormat]::Bmp); $flat.Dispose()
}

# --- Banner (top of the inner dialogs): title text sits on the left, mark on the right.
$c = New-Canvas 493 58 ([Drawing.Color]::White); $bmp = $c[0]; $g = $c[1]
Draw-Mark $g 440 10 38
$pen = New-Object Drawing.Pen $green, 3; $g.DrawLine($pen, 0, 56, 493, 56)
$g.Dispose(); Save-Bmp $bmp "WixUIBanner.bmp"; $bmp.Dispose()

# --- Dialog (welcome/finish): left panel 164 px with the brand, right side stays white for the text.
$c = New-Canvas 493 312 ([Drawing.Color]::White); $bmp = $c[0]; $g = $c[1]
$panel = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(0xF3, 0xF5, 0xEC)); $g.FillRectangle($panel, 0, 0, 164, 312)
$g.FillRectangle((New-Object Drawing.SolidBrush $green), 160, 0, 4, 312)
Draw-Mark $g 42 46 104
$g.DrawImage($logo, (New-Object Drawing.RectangleF 12, 176, 140, (140 * $logo.Height / $logo.Width)))
$font = New-Object Drawing.Font "Segoe UI", 7.5
$fmt = New-Object Drawing.StringFormat; $fmt.Alignment = "Center"
$g.DrawString("4TS CTI für Vodia`n$([char]0xA9) 2026 Four Telecom", $font, (New-Object Drawing.SolidBrush $dark), (New-Object Drawing.RectangleF 4, 262, 152, 40), $fmt)
$g.Dispose(); Save-Bmp $bmp "WixUIDialog.bmp"; $bmp.Dispose()

# --- Icons: 32-bit DIB entries (PNG only for 256 px, as Windows and System.Drawing expect).
$sizes = 16, 20, 24, 32, 40, 48, 64, 256
function Write-Ico([string]$name, [scriptblock]$draw) {
$pngs = foreach ($s in $sizes) {
    $c = New-Canvas $s $s ([Drawing.Color]::Transparent); $bmp = $c[0]; $g = $c[1]
    & $draw $g $s
    $g.Dispose()
    $ms = New-Object IO.MemoryStream
    if ($s -ge 256) { $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png) }
    else {
        $w2 = New-Object IO.BinaryWriter $ms
        $w2.Write([uint32]40); $w2.Write([int32]$s); $w2.Write([int32]($s * 2)); $w2.Write([uint16]1); $w2.Write([uint16]32)
        $w2.Write([uint32]0); $w2.Write([uint32]0); $w2.Write([int32]0); $w2.Write([int32]0); $w2.Write([uint32]0); $w2.Write([uint32]0)
        for ($y = $s - 1; $y -ge 0; $y--) { for ($x = 0; $x -lt $s; $x++) { $p = $bmp.GetPixel($x, $y); $w2.Write([byte]$p.B); $w2.Write([byte]$p.G); $w2.Write([byte]$p.R); $w2.Write([byte]$p.A) } }
        $maskRow = [int]([Math]::Ceiling($s / 32.0) * 4)
        $w2.Write((New-Object byte[] ($maskRow * $s)))   # AND mask all zero: alpha channel decides
        $w2.Flush()
    }
    $bmp.Dispose(); , $ms.ToArray()
}
$out = New-Object IO.MemoryStream; $bw = New-Object IO.BinaryWriter $out
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $d = [byte]($(if ($s -ge 256) { 0 } else { $s }))
    $bw.Write($d); $bw.Write($d); $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$pngs[$i].Length); $bw.Write([uint32]$offset); $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
[IO.File]::WriteAllBytes((Join-Path $dir $name), $out.ToArray())
}

# Window icon: green "4" centred on a transparent square.
Write-Ico "app.ico" { param($g, $s) $h = $s * 0.94; $w = $h * $markWidth / 46.0; Draw-Mark $g (($s - $w) / 2) (($s - $h) / 2) $h }

# Tray / program / Start menu icon: white handset on a coloured disc (designed on a 32 px grid, scaled).
# Red = logged in, CTI/TAPI active; grey = not logged in / inactive. The tray app shows these files.
function Draw-Handset($g, [int]$s, [Drawing.Color]$disc) {
    $k = $s / 32.0
    $g.FillEllipse((New-Object Drawing.SolidBrush $disc), 1 * $k, 1 * $k, 30 * $k, 30 * $k)
    $path = New-Object Drawing.Drawing2D.GraphicsPath
    $path.AddArc(7 * $k, 6 * $k, 18 * $k, 20 * $k, 120, 120)
    $pen = New-Object Drawing.Pen ([Drawing.Color]::White), ([Math]::Max(1.5, 4.5 * $k))
    $pen.StartCap = "Round"; $pen.EndCap = "Round"
    $g.DrawPath($pen, $path)
    $white = New-Object Drawing.SolidBrush ([Drawing.Color]::White)
    $g.FillEllipse($white, 6 * $k, 5 * $k, 9 * $k, 9 * $k)
    $g.FillEllipse($white, 6 * $k, 18 * $k, 9 * $k, 9 * $k)
}
Write-Ico "tray-active.ico" { param($g, $s) Draw-Handset $g $s ([Drawing.Color]::FromArgb(0xD3, 0x2F, 0x2F)) }
Write-Ico "tray-inactive.ico" { param($g, $s) Draw-Handset $g $s ([Drawing.Color]::FromArgb(0x80, 0x80, 0x80)) }
$logo.Dispose()
Write-Host "Branding assets written to $dir"
