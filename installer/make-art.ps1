# Draws the installer artwork into installer\art: the side banner, the corner logo and the feature/tip slides
# shown while Snowfall installs. Slides use the screenshots in ..\screenshots (regenerate those with the app's
# --snapshot mode). Windows PowerShell 5.1 or later; uses System.Drawing.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path $PSScriptRoot
$out = Join-Path $PSScriptRoot 'art'
New-Item -ItemType Directory -Force $out | Out-Null
$logo = [Drawing.Image]::FromFile((Join-Path $root 'Snowfall\Assets\Snowfall.png'))

$blue = [Drawing.Color]::FromArgb(47, 140, 255)
$orange = [Drawing.Color]::FromArgb(255, 149, 0)
$ink = [Drawing.Color]::FromArgb(28, 28, 30)
$grey = [Drawing.Color]::FromArgb(72, 72, 76)

function New-Canvas([int]$w, [int]$h) {
    $bmp = New-Object Drawing.Bitmap $w, $h, ([Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.InterpolationMode = 'HighQualityBicubic'; $g.TextRenderingHint = 'AntiAlias'
    $g.PixelOffsetMode = 'Half'   # otherwise antialiasing blends row 0 and column 0 with the black starting bitmap
    return $bmp, $g
}

function Fill-Gradient($g, [int]$w, [int]$h, $top, $bottom) {
    $b = New-Object Drawing.Drawing2D.LinearGradientBrush (New-Object Drawing.Rectangle 0, 0, $w, $h), $top, $bottom, 90
    $g.FillRectangle($b, 0, 0, $w, $h); $b.Dispose()
}

function Rounded([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object Drawing.Drawing2D.GraphicsPath
    $p.AddArc($x, $y, 2 * $r, 2 * $r, 180, 90); $p.AddArc($x + $w - 2 * $r, $y, 2 * $r, 2 * $r, 270, 90)
    $p.AddArc($x + $w - 2 * $r, $y + $h - 2 * $r, 2 * $r, 2 * $r, 0, 90); $p.AddArc($x, $y + $h - 2 * $r, 2 * $r, 2 * $r, 90, 90)
    $p.CloseFigure(); return $p
}

# ---- side banner (Welcome / Finished pages) and corner logo
$w = 328; $h = 628
$bmp, $g = New-Canvas $w $h
Fill-Gradient $g $w $h ([Drawing.Color]::FromArgb(60, 150, 255)) ([Drawing.Color]::FromArgb(18, 70, 170))
$g.DrawImage($logo, [int](($w - 210) / 2), 150, 210, 210)
$center = New-Object Drawing.StringFormat; $center.Alignment = 'Center'
$g.DrawString('Snowfall', (New-Object Drawing.Font 'Segoe UI Semibold', 40, ([Drawing.GraphicsUnit]::Pixel)), [Drawing.Brushes]::White, (New-Object Drawing.RectangleF 0, 385, $w, 60), $center)
$g.DrawString("Fan control & RGB`nwithout MSI Center", (New-Object Drawing.Font 'Segoe UI', 20, ([Drawing.GraphicsUnit]::Pixel)),
    (New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(220, 235, 255))), (New-Object Drawing.RectangleF 0, 445, $w, 70), $center)
$bmp.Save((Join-Path $out 'wizard.bmp'), [Drawing.Imaging.ImageFormat]::Bmp); $g.Dispose(); $bmp.Dispose()

$bmp, $g = New-Canvas 110 110
$g.Clear([Drawing.Color]::White); $g.DrawImage($logo, 7, 7, 96, 96)
$bmp.Save((Join-Path $out 'small.bmp'), [Drawing.Imaging.ImageFormat]::Bmp); $g.Dispose(); $bmp.Dispose()

# ---- slides: 1200x630, text on the left, a screenshot (or the logo) on the right
$slides = @(
    @('FEATURE', 'Everything at a glance', 'overview',
      'Every temperature, load and fan on one page. Switch between Silent, Balanced, Performance and Full Speed from the toolbar or the tray.'),
    @('FEATURE', 'Draw your own curves', 'fan',
      'Drag points to shape a curve for each fan header. Hysteresis and separate spin-up and spin-down rates stop fans hunting every time the CPU boosts.'),
    @('FEATURE', 'Let the Labs tune it', 'labs',
      'The Thermal Lab loads your CPU and GPU at each fan speed. The Noise Lab has you rate how loud each step is. One click turns both into tuned presets.'),
    @('FEATURE', 'Smooth RGB, no MSI Center', 'lighting',
      "Snowfall talks to MSI's lighting chip directly. Breathing, Wave, Meteor, Lightning and their rainbow versions run on the chip itself, perfectly smooth."),
    @('FEATURE', 'Just ask', 'assistant',
      'The built-in assistant runs on Claude Code. Tell it your PC is too loud and it reads the sensors, reshapes the curves and saves a preset.'),
    @('TIP', 'Quit MSI Center for good', $null,
      'MSI Center fights Snowfall for your fans and lights. Set its services to Manual and disable the scheduled task that relaunches LEDKeeper2, or it comes back after every reboot.'),
    @('TIP', "Closing the window doesn't stop it", $null,
      'Snowfall keeps your curves running from the notification area. Right-click the snowflake to switch presets, or Quit to hand every fan back to the BIOS.'),
    @('TIP', 'Fan control needs PawnIO', $null,
      "Snowfall reaches the fan controller through the PawnIO driver. If it says no fans can be controlled, install PawnIO from pawnio.eu and restart Snowfall.")
)

$labelFont = New-Object Drawing.Font 'Segoe UI Semibold', 18, ([Drawing.GraphicsUnit]::Pixel)
$titleFont = New-Object Drawing.Font 'Segoe UI Semibold', 42, ([Drawing.GraphicsUnit]::Pixel)
$bodyFont = New-Object Drawing.Font 'Segoe UI', 24, ([Drawing.GraphicsUnit]::Pixel)
$W = 1200; $H = 630; $textW = 450
for ($i = 0; $i -lt $slides.Count; $i++) {
    $kind, $title, $shot, $body = $slides[$i]
    $bmp, $g = New-Canvas $W $H
    Fill-Gradient $g $W $H ([Drawing.Color]::FromArgb(250, 251, 253)) ([Drawing.Color]::FromArgb(226, 233, 244))

    # text block, vertically centred
    $titleH = $g.MeasureString($title, $titleFont, $textW).Height
    $bodyH = $g.MeasureString($body, $bodyFont, $textW).Height
    $y = ($H - (30 + $titleH + 18 + $bodyH)) / 2
    $accent = if ($kind -eq 'TIP') { $orange } else { $blue }
    $g.FillRectangle((New-Object Drawing.SolidBrush $accent), 64, $y + 4, 6, 18)
    $g.DrawString($kind, $labelFont, (New-Object Drawing.SolidBrush $accent), 78, $y)
    $g.DrawString($title, $titleFont, (New-Object Drawing.SolidBrush $ink), (New-Object Drawing.RectangleF 64, ($y + 30), $textW, $titleH))
    $g.DrawString($body, $bodyFont, (New-Object Drawing.SolidBrush $grey), (New-Object Drawing.RectangleF 64, ($y + 30 + $titleH + 18), $textW, $bodyH))

    # picture on the right
    if ($shot) {
        $src = [Drawing.Image]::FromFile((Join-Path $root "screenshots\$shot.png"))
        $crop = New-Object Drawing.Rectangle 0, 0, $src.Width, ([Math]::Min($src.Height, [int]($src.Width * 760 / 1180)))
        $iw = 600; $ih = [int]($iw * $crop.Height / $crop.Width); $ix = 560; $iy = [int](($H - $ih) / 2)
        for ($s = 6; $s -ge 1; $s--) {   # soft shadow
            $p = Rounded ($ix - $s + 4) ($iy - $s + 8) ($iw + 2 * $s) ($ih + 2 * $s) 14
            $g.FillPath((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(10, 0, 0, 0))), $p); $p.Dispose()
        }
        $clip = Rounded $ix $iy $iw $ih 10
        $g.SetClip($clip)
        $g.DrawImage($src, (New-Object Drawing.Rectangle $ix, $iy, $iw, $ih), $crop, [Drawing.GraphicsUnit]::Pixel)
        $g.ResetClip()
        $g.DrawPath((New-Object Drawing.Pen ([Drawing.Color]::FromArgb(60, 0, 0, 0)), 1), $clip); $clip.Dispose(); $src.Dispose()
    }
    else {
        $g.FillEllipse((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(30, $accent))), 700, 135, 360, 360)
        $g.DrawImage($logo, 760, 195, 240, 240)
    }
    $bmp.Save((Join-Path $out "slide$($i + 1).bmp"), [Drawing.Imaging.ImageFormat]::Bmp); $g.Dispose(); $bmp.Dispose()
}
$logo.Dispose()
"Wrote $($slides.Count) slides, wizard.bmp and small.bmp to $out"
