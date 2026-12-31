param([switch]$Test, [switch]$TestOnly)
$ErrorActionPreference = 'Stop'
$net = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path -LiteralPath "$net\csc.exe")) {
    $net = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
}

function Write-MergeTxtIcon([string]$Path) {
    Add-Type -AssemblyName PresentationFramework
    $xaml = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'src\Main.xaml'))
    $view = [Windows.Markup.XamlReader]::Parse($xaml)
    $badge = $view.FindResource('Badge')
    $sizes = 16,24,32,48,64,128,256
    $images = foreach ($size in $sizes) {
        $visual = [Windows.Media.DrawingVisual]::new()
        $context = $visual.RenderOpen()
        $context.DrawImage($badge, [Windows.Rect]::new(0,0,$size,$size))
        $context.Close()
        $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size,$size,96,96,[Windows.Media.PixelFormats]::Pbgra32)
        $bitmap.Render($visual)
        $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
        $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
        $memory = [IO.MemoryStream]::new()
        $encoder.Save($memory)
        [pscustomobject]@{Size=$size; Bytes=$memory.ToArray()}
        $memory.Dispose()
    }
    $writer = [IO.BinaryWriter]::new([IO.File]::Create($Path))
    try {
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]$sizes.Length)
        $offset = 6 + 16 * $sizes.Length
        foreach ($image in $images) {
            $writer.Write([byte]($image.Size % 256))
            $writer.Write([byte]($image.Size % 256))
            $writer.Write([uint16]0)
            $writer.Write([uint16]1)
            $writer.Write([uint16]32)
            $writer.Write([int]$image.Bytes.Length)
            $writer.Write([int]$offset)
            $offset += $image.Bytes.Length
        }
        foreach ($image in $images) { $writer.Write([byte[]]$image.Bytes) }
    } finally { $writer.Dispose() }
}

$tempBase = Join-Path $env:TEMP ('MergeTxt-' + [Guid]::NewGuid().ToString('N'))
$icon = "$tempBase.ico"
$testExe = "$tempBase.exe"
Push-Location -LiteralPath $PSScriptRoot
try {
    $refs = 'WPF\PresentationCore.dll','WPF\PresentationFramework.dll','WPF\WindowsBase.dll','System.Xaml.dll'
    $references = $refs | ForEach-Object { '/r:' + (Join-Path $net $_) }
    if ($Test -or $TestOnly) {
        & "$net\csc.exe" /nologo /target:exe /optimize+ /out:$testExe /codepage:65001 /main:MergerTests /resource:src\Main.xaml,Main.xaml @references src\*.cs tests\*.cs
        if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed' }
        & $testExe
        if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
        if ($TestOnly) { return }
    }
    Write-MergeTxtIcon $icon
    $candidate = Join-Path $PSScriptRoot 'artifacts\v1.1.0\MergeTxt.exe'
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($candidate)) | Out-Null
    & "$net\csc.exe" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /out:$candidate /win32icon:$icon /resource:src\Main.xaml,Main.xaml @references src\*.cs
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
    Get-Item -LiteralPath $candidate | Select-Object FullName,Length
} finally {
    Pop-Location
    foreach ($path in @($testExe, $icon)) {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
}
