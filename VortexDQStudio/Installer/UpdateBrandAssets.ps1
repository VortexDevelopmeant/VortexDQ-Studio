$ErrorActionPreference = 'Stop'

$projectDirectory = Split-Path -Parent $PSScriptRoot
$assetsDirectory = Join-Path $projectDirectory 'Assets'
$profilePath = Join-Path $assetsDirectory 'Profile.png'

if (-not (Test-Path -LiteralPath $profilePath)) {
    throw "Profile artwork was not found: $profilePath"
}

Add-Type -AssemblyName System.Drawing
$profileImage = [System.Drawing.Image]::FromFile($profilePath)

function Write-ProfilePng {
    param(
        [System.Drawing.Image]$Image,
        [int]$Width,
        [int]$Height,
        [string]$Path,
        [System.Drawing.Color]$Background = [System.Drawing.Color]::Transparent
    )

    $bitmap = New-Object System.Drawing.Bitmap(
        $Width,
        $Height,
        [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.Clear($Background)
            $graphics.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
            $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $scale = [Math]::Min($Width / [double]$Image.Width, $Height / [double]$Image.Height)
            $drawWidth = [Math]::Max(1, [int][Math]::Round($Image.Width * $scale))
            $drawHeight = [Math]::Max(1, [int][Math]::Round($Image.Height * $scale))
            $x = [int][Math]::Floor(($Width - $drawWidth) / 2.0)
            $y = [int][Math]::Floor(($Height - $drawHeight) / 2.0)
            $graphics.DrawImage($Image, $x, $y, $drawWidth, $drawHeight)
        } finally {
            $graphics.Dispose()
        }

        $bitmap.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $bitmap.Dispose()
    }
}

function Get-ProfileIconFrame {
    param(
        [System.Drawing.Image]$Image,
        [int]$Size
    )

    $bitmap = New-Object System.Drawing.Bitmap(
        $Size,
        $Size,
        [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $memory = New-Object System.IO.MemoryStream
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.Clear([System.Drawing.Color]::Transparent)
            $graphics.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
            $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $side = [Math]::Min($Image.Width, $Image.Height)
            $sourceX = [int][Math]::Floor(($Image.Width - $side) / 2.0)
            $sourceY = [int][Math]::Floor(($Image.Height - $side) / 2.0)
            $graphics.DrawImage(
                $Image,
                (New-Object System.Drawing.Rectangle(0, 0, $Size, $Size)),
                (New-Object System.Drawing.Rectangle($sourceX, $sourceY, $side, $side)),
                [System.Drawing.GraphicsUnit]::Pixel)
        } finally {
            $graphics.Dispose()
        }

        $bitmap.Save($memory, [System.Drawing.Imaging.ImageFormat]::Png)
        return ,$memory.ToArray()
    } finally {
        $memory.Dispose()
        $bitmap.Dispose()
    }
}

function Write-ProfileIco {
    param(
        [System.Drawing.Image]$Image,
        [string]$Path
    )

    $sizes = @(16, 24, 32, 48, 64, 128, 256)
    $frames = foreach ($size in $sizes) {
        [pscustomobject]@{
            Size = $size
            Data = Get-ProfileIconFrame -Image $Image -Size $size
        }
    }

    $file = [System.IO.File]::Create($Path)
    $writer = New-Object System.IO.BinaryWriter($file)
    try {
        $writer.Write([UInt16]0)
        $writer.Write([UInt16]1)
        $writer.Write([UInt16]$frames.Count)
        $offset = 6 + (16 * $frames.Count)

        foreach ($frame in $frames) {
            $dimension = if ($frame.Size -eq 256) { [byte]0 } else { [byte]$frame.Size }
            $writer.Write($dimension)
            $writer.Write($dimension)
            $writer.Write([byte]0)
            $writer.Write([byte]0)
            $writer.Write([UInt16]1)
            $writer.Write([UInt16]32)
            $writer.Write([UInt32]$frame.Data.Length)
            $writer.Write([UInt32]$offset)
            $offset += $frame.Data.Length
        }

        foreach ($frame in $frames) {
            $writer.Write($frame.Data)
        }
    } finally {
        $writer.Dispose()
    }
}

try {
    $files = @(
        @{ Name = 'StoreLogo.png'; Width = 50; Height = 50 },
        @{ Name = 'Square44x44Logo.scale-200.png'; Width = 88; Height = 88 },
        @{ Name = 'Square44x44Logo.targetsize-24_altform-unplated.png'; Width = 24; Height = 24 },
        @{ Name = 'Square44x44Logo.targetsize-48_altform-lightunplated.png'; Width = 48; Height = 48 },
        @{ Name = 'Square150x150Logo.scale-200.png'; Width = 300; Height = 300 },
        @{ Name = 'LockScreenLogo.scale-200.png'; Width = 48; Height = 48 },
        @{
            Name = 'Wide310x150Logo.scale-200.png'
            Width = 620
            Height = 300
            Background = [System.Drawing.Color]::FromArgb(255, 8, 11, 22)
        },
        @{
            Name = 'SplashScreen.scale-200.png'
            Width = 1240
            Height = 600
            Background = [System.Drawing.Color]::FromArgb(255, 8, 11, 22)
        }
    )

    foreach ($file in $files) {
        $background = if ($file.ContainsKey('Background')) {
            $file.Background
        } else {
            [System.Drawing.Color]::Transparent
        }
        Write-ProfilePng `
            -Image $profileImage `
            -Width $file.Width `
            -Height $file.Height `
            -Path (Join-Path $assetsDirectory $file.Name) `
            -Background $background
    }

    Write-ProfileIco -Image $profileImage -Path (Join-Path $assetsDirectory 'AppIcon.ico')
    Write-Output 'App icons, Store logos, tiles, and splash image were generated from Assets\Profile.png.'
} finally {
    $profileImage.Dispose()
}
