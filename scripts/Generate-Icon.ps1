#Requires -Version 7.0
# Rebuild the checked-in ICO on Windows with pwsh -STA. No external tools or artwork.
using namespace System.Windows.Media
using namespace System.Windows.Media.Imaging
[CmdletBinding()]
param([switch] $Check, [string] $StoreDirectory)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore,WindowsBase
$source = "$PSScriptRoot/../assets/drawable/ic_launcher.xml"
[xml] $vector = Get-Content -LiteralPath $source -Raw
$tile, $symbol = $vector.vector.path
$bounds = [Geometry]::Parse($tile.pathData).Bounds
$mark = [Geometry]::Parse($symbol.pathData)
$background = [SolidColorBrush]::new([ColorConverter]::ConvertFromString($tile.fillColor))
$foreground = [SolidColorBrush]::new([ColorConverter]::ConvertFromString($symbol.fillColor))
# The Windows style guide uses the tile bounds as its view box and a radius of 18.
$sizes = 16,20,24,32,40,48,64,128,256
if ($StoreDirectory) {
    $sizes = 44,50,150,300
    $null = New-Item -ItemType Directory -Force -Path $StoreDirectory
}
$images = foreach ($size in $sizes) {
    $visual = [DrawingVisual]::new()
    $drawing = $visual.RenderOpen()
    $s = $size / $bounds.Width
    $drawing.PushTransform([MatrixTransform]::new($s, 0, 0, $s, -$bounds.X * $s, -$bounds.Y * $s))
    $drawing.DrawRoundedRectangle($background, $null, $bounds, 18, 18)
    $drawing.DrawGeometry($foreground, $null, $mark)
    $drawing.Pop()
    $drawing.Close()
    $bitmap = [RenderTargetBitmap]::new($size, $size, 96, 96, [PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $png = [PngBitmapEncoder]::new()
    $png.Frames.Add([BitmapFrame]::Create($bitmap))
    $image = [IO.MemoryStream]::new()
    $png.Save($image)
    if ($StoreDirectory) {
        $file = Join-Path $StoreDirectory "Logo$size.png"
        if ($Check) {
            function Get-LogoHash([byte[]] $bytes) {
                $stream = [IO.MemoryStream]::new($bytes)
                try {
                    $decoder = [PngBitmapDecoder]::new($stream, [BitmapCreateOptions]::PreservePixelFormat, [BitmapCacheOption]::OnLoad)
                    $frame = $decoder.Frames[0]
                    if ($frame.PixelWidth -ne $size -or $frame.PixelHeight -ne $size) { throw "Incorrect dimensions for $file" }
                    $pixels = [byte[]]::new($size * $size * 4)
                    $frame.CopyPixels($pixels, $size * 4, 0)
                    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($pixels))
                } finally { $stream.Dispose() }
            }
            if ((Get-LogoHash $image.ToArray()) -ne (Get-LogoHash ([IO.File]::ReadAllBytes($file)))) {
                throw "Regenerate $file with -StoreDirectory store/Assets"
            }
        } else {
            [IO.File]::WriteAllBytes($file, $image.ToArray())
        }
        $image.Dispose()
        continue
    }
    $image
}
if ($StoreDirectory) { return }

# ICO directory followed by nine individually rendered, transparent 32-bit PNGs.
$output = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($output)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Length)
    $offset = 6 + 16 * $sizes.Length
    for ($i = 0; $i -lt $sizes.Length; $i++) {
        $size = [byte]($sizes[$i] % 256)
        $writer.Write($size)
        $writer.Write($size)
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$images[$i].Length)
        $writer.Write([uint32]$offset)
        $offset += $images[$i].Length
    }
    foreach ($image in $images) { $writer.Write($image.ToArray()) }
    $file = "$PSScriptRoot/../src/BoostSSH/AppIcon.ico"
    if (!$Check) {
        [IO.File]::WriteAllBytes($file, $output.ToArray())
        return
    }

    # Compare decoded pixels. PNG metadata and compression may vary by Windows version.
    function Read-IconFrames([byte[]] $data) {
        $stream = [IO.MemoryStream]::new($data)
        try {
            $decoder = [IconBitmapDecoder]::new($stream, [BitmapCreateOptions]::PreservePixelFormat, [BitmapCacheOption]::OnLoad)
            if ($decoder.Frames.Count -ne $sizes.Length) { throw 'Unexpected icon directory size.' }
            foreach ($frame in $decoder.Frames) {
                if ($frame.PixelWidth -ne $frame.PixelHeight -or $frame.PixelWidth -notin $sizes) {
                    throw 'Unexpected icon dimensions.'
                }
                $source = [FormatConvertedBitmap]::new($frame, [PixelFormats]::Bgra32, $null, 0)
                $stride = $source.PixelWidth * 4
                [byte[]] $pixels = [byte[]]::new($stride * $source.PixelHeight)
                $source.CopyPixels($pixels, $stride, 0)
                [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($pixels))
            }
        } finally { $stream.Dispose() }
    }
    $expected = Read-IconFrames $output.ToArray()
    $actual = Read-IconFrames ([IO.File]::ReadAllBytes($file))
    if (Compare-Object $expected $actual) {
        throw 'AppIcon.ico differs from Android ic_launcher.xml. Run pwsh -STA -File scripts/Generate-Icon.ps1 and review the changes.'
    }
    Write-Output "Verified $($sizes.Length) Windows icon sizes against Android ic_launcher.xml."
} finally {
    foreach ($image in $images) { $image.Dispose() }
    $writer.Dispose()
}
