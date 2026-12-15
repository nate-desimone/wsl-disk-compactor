# Copyright (c) 2026 Intel Corporation
# SPDX-License-Identifier: MIT
#Requires -Version 5.1
<#
.SYNOPSIS
    Renders the icon SVGs and packs them into src\WslDiskCompactor\Assets\WslDiskCompactor.ico.

.DESCRIPTION
    Headless Microsoft Edge rasterizes each SVG at the frame sizes it is drawn for. The .ico gets
    32-bit BMP frames up to 64 px and a PNG frame at 256 px, which is what Windows expects.

.PARAMETER Preview
    Also writes out\preview.png, which shows every frame on light and dark backgrounds, both at
    actual size and enlarged.
#>
[CmdletBinding()]
param(
    [switch]$Preview,
    [string]$Edge = (@("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe",
                       "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") |
                     Where-Object { Test-Path $_ } | Select-Object -First 1)
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$OutDir = Join-Path $ScriptDir 'out'
$IconFile = Join-Path $ScriptDir '..\src\WslDiskCompactor\Assets\WslDiskCompactor.ico'

# Frame size (px) -> the SVG whose pixel grid suits it best. 40 px is the 20 px design doubled,
# which stays sharp where scaling the 32 px design by 1.25 would blur every edge.
$Frames = @{
    16  = 'icon-16.svg'
    20  = 'icon-20.svg'
    24  = 'icon-24.svg'
    32  = 'icon-32.svg'
    40  = 'icon-20.svg'
    48  = 'icon-48.svg'
    64  = 'icon-48.svg'
    256 = 'icon-48.svg'
}

function ConvertTo-SvgDataUri([string]$Path, [int]$Size) {
    [xml]$svg = Get-Content -LiteralPath $Path -Raw
    # Resize the viewport, not the bitmap, so every frame is drawn from vectors.
    $svg.DocumentElement.SetAttribute('width', $Size)
    $svg.DocumentElement.SetAttribute('height', $Size)
    return 'data:image/svg+xml;base64,' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($svg.OuterXml))
}

# Returns a hashtable of frame size -> PNG bytes. Edge here never writes --dump-dom output to a pipe,
# so all frames go side by side on one transparent page, which is screenshotted and then cropped.
function Invoke-EdgeRender([string]$WorkDir) {
    $gap = 8
    $x = 0
    $slots = @{}
    $images = foreach ($size in ($Frames.Keys | Sort-Object)) {
        $slots[$size] = $x
        $uri = ConvertTo-SvgDataUri (Join-Path $ScriptDir $Frames[$size]) $size
        "<img src=`"$uri`" style=`"position:absolute;left:${x}px;top:0;width:${size}px;height:${size}px`">"
        $x += $size + $gap
    }
    $height = ($Frames.Keys | Measure-Object -Maximum).Maximum
    $page = Join-Path $WorkDir 'render.html'
    $shot = Join-Path $WorkDir 'render.png'
    [IO.File]::WriteAllText($page, "<!DOCTYPE html><html><body style=`"margin:0`">$($images -join '')</body></html>")

    $process = Start-Process -FilePath $Edge -Wait -PassThru -WindowStyle Hidden -ArgumentList @(
        '--headless=new', '--disable-gpu', '--no-first-run', '--hide-scrollbars',
        "--user-data-dir=`"$(Join-Path $WorkDir 'profile')`"",
        '--force-device-scale-factor=1', '--force-color-profile=srgb', '--default-background-color=00000000',
        "--window-size=$x,$height", '--virtual-time-budget=5000', "--screenshot=`"$shot`"", "`"$(([Uri]$page).AbsoluteUri)`"")
    if (-not (Test-Path $shot)) {
        throw "Edge did not write a screenshot (exit code $($process.ExitCode))."
    }

    $sheet = New-Object Drawing.Bitmap $shot
    try {
        $pngs = @{}
        foreach ($size in $Frames.Keys) {
            $frame = $sheet.Clone((New-Object Drawing.Rectangle $slots[$size], 0, $size, $size), [Drawing.Imaging.PixelFormat]::Format32bppArgb)
            $stream = New-Object IO.MemoryStream
            $frame.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
            $frame.Dispose()
            $pngs[$size] = $stream.ToArray()
        }
        return $pngs
    } finally {
        $sheet.Dispose()
    }
}

function Read-Bitmap([byte[]]$Png) {
    # GDI+ reads from the stream for the life of the bitmap, so the stream stays open.
    return New-Object Drawing.Bitmap (New-Object IO.MemoryStream (, $Png))
}

# A 32-bit BMP icon frame: header, bottom-up BGRA rows, then a 1-bpp AND mask (1 = transparent).
function ConvertTo-IconDib([byte[]]$Png) {
    $bitmap = Read-Bitmap $Png
    try {
        $w = $bitmap.Width
        $h = $bitmap.Height
        $data = $bitmap.LockBits((New-Object Drawing.Rectangle 0, 0, $w, $h),
            [Drawing.Imaging.ImageLockMode]::ReadOnly, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $pixels = New-Object byte[] ($w * $h * 4)
        [Runtime.InteropServices.Marshal]::Copy($data.Scan0, $pixels, 0, $pixels.Length)
        $bitmap.UnlockBits($data)
    } finally {
        $bitmap.Dispose()
    }

    $maskStride = [int][Math]::Floor(($w + 31) / 32) * 4
    $stream = New-Object IO.MemoryStream
    $writer = New-Object IO.BinaryWriter $stream
    $writer.Write([int]40)
    $writer.Write([int]$w)
    $writer.Write([int]($h * 2))
    $writer.Write([int16]1)
    $writer.Write([int16]32)
    $writer.Write([int]0)
    $writer.Write([int]($pixels.Length + $maskStride * $h))
    $writer.Write([int]0); $writer.Write([int]0); $writer.Write([int]0); $writer.Write([int]0)
    for ($y = $h - 1; $y -ge 0; $y--) {
        $writer.Write($pixels, $y * $w * 4, $w * 4)
    }
    for ($y = $h - 1; $y -ge 0; $y--) {
        $row = New-Object byte[] $maskStride
        for ($x = 0; $x -lt $w; $x++) {
            if ($pixels[($y * $w + $x) * 4 + 3] -eq 0) {
                $row[$x -shr 3] = $row[$x -shr 3] -bor (0x80 -shr ($x -band 7))
            }
        }
        $writer.Write($row)
    }
    $writer.Flush()
    return , $stream.ToArray()
}

function Write-Icon([hashtable]$Pngs, [string]$Path) {
    # Largest first, because code that only reads the first frame then scales down instead of up.
    $sizes = @($Frames.Keys | Sort-Object -Descending)
    $images = @($sizes | ForEach-Object { if ($_ -ge 256) { , $Pngs[$_] } else { , (ConvertTo-IconDib $Pngs[$_]) } })

    $stream = New-Object IO.MemoryStream
    $writer = New-Object IO.BinaryWriter $stream
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $writer.Write([byte]($sizes[$i] % 256))
        $writer.Write([byte]($sizes[$i] % 256))
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$images[$i].Length)
        $writer.Write([uint32]$offset)
        $offset += $images[$i].Length
    }
    foreach ($image in $images) {
        $writer.Write($image)
    }
    $writer.Flush()
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Path) | Out-Null
    [IO.File]::WriteAllBytes($Path, $stream.ToArray())
}

function Write-Preview([hashtable]$Pngs, [string]$Path) {
    $zoom = 6
    $gap = 16
    $sizes = @($Frames.Keys | Sort-Object)
    $small = @($sizes | Where-Object { $_ -le 48 })
    $width = [int][Math]::Max(($sizes | Measure-Object -Sum).Sum + $gap * ($sizes.Count + 1),
                         ($small | Measure-Object -Sum).Sum * $zoom + $gap * ($small.Count + 1))
    $bandHeight = 256 + 48 * $zoom + $gap * 3
    $sheet = New-Object Drawing.Bitmap $width, ($bandHeight * 2)
    $g = [Drawing.Graphics]::FromImage($sheet)
    try {
        $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::NearestNeighbor
        $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::Half
        $bands = @([Drawing.Color]::FromArgb(0xF3, 0xF3, 0xF3), [Drawing.Color]::FromArgb(0x20, 0x20, 0x20))
        for ($band = 0; $band -lt 2; $band++) {
            $top = $band * $bandHeight
            $brush = New-Object Drawing.SolidBrush $bands[$band]
            $g.FillRectangle($brush, 0, $top, $width, $bandHeight)
            $brush.Dispose()
            $x = $gap
            foreach ($size in $sizes) {
                $bitmap = Read-Bitmap $Pngs[$size]
                $g.DrawImage($bitmap, $x, $top + $gap + 256 - $size, $size, $size)
                $bitmap.Dispose()
                $x += $size + $gap
            }
            $x = $gap
            foreach ($size in $small) {
                $bitmap = Read-Bitmap $Pngs[$size]
                $g.DrawImage($bitmap, $x, $top + $gap * 2 + 256, $size * $zoom, $size * $zoom)
                $bitmap.Dispose()
                $x += $size * $zoom + $gap
            }
        }
    } finally {
        $g.Dispose()
    }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Path) | Out-Null
    $sheet.Save($Path, [Drawing.Imaging.ImageFormat]::Png)
    $sheet.Dispose()
}

if (-not $Edge -or -not (Test-Path $Edge)) {
    throw 'Microsoft Edge was not found. Pass its path with -Edge.'
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('wsl-disk-compactor-icon-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $pngs = Invoke-EdgeRender $work
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Icon $pngs $IconFile
Write-Host "Wrote $([IO.Path]::GetFullPath($IconFile))"
if ($Preview) {
    $previewFile = Join-Path $OutDir 'preview.png'
    Write-Preview $pngs $previewFile
    Write-Host "Wrote $previewFile"
}
