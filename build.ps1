# Rebuilds "App Mixer.exe" with the C# compiler that ships with Windows. Nothing to install.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$src = Join-Path $root 'src'
$net = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$icon = Join-Path $src 'app.ico'

if (-not (Test-Path $icon)) {
    # Draw the icon: three faders at different heights.
    Add-Type -AssemblyName System.Drawing
    $images = foreach ($size in 16, 24, 32, 48, 256) {
        $bmp = New-Object System.Drawing.Bitmap $size, $size
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.Clear([System.Drawing.Color]::FromArgb(48, 52, 57))
        $slot = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(14, 15, 17))
        $u = $size / 16.0
        $caps = @(@(2, 8, 88, 181, 107), @(6.5, 3, 236, 234, 228), @(11, 6, 227, 179, 65))
        foreach ($c in $caps) {
            $g.FillRectangle($slot, [single](($c[0] + 1) * $u), [single](2 * $u), [single]$u, [single](12 * $u))
            $cap = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb($c[2], $c[3], $c[4]))
            $g.FillRectangle($cap, [single]($c[0] * $u), [single]($c[1] * $u), [single](3 * $u), [single](4 * $u))
        }
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $g.Dispose(); $bmp.Dispose()
        [pscustomobject]@{ Size = $size; Bytes = $ms.ToArray() }
    }
    $out = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter $out
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$images.Count)
    $offset = 6 + 16 * $images.Count
    foreach ($i in $images) {
        $w.Write([byte]($i.Size % 256)); $w.Write([byte]($i.Size % 256)); $w.Write([uint16]0)
        $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$i.Bytes.Length); $w.Write([uint32]$offset)
        $offset += $i.Bytes.Length
    }
    foreach ($i in $images) { $w.Write([byte[]]$i.Bytes) }
    [System.IO.File]::WriteAllBytes($icon, $out.ToArray())
}

$refs = @('System.dll', 'System.Core.dll', 'System.Xaml.dll', 'System.Windows.Forms.dll', 'WPF\WindowsBase.dll',
          'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll', 'WPF\UIAutomationProvider.dll', 'WPF\UIAutomationTypes.dll') |
        ForEach-Object { '/reference:' + (Join-Path $net $_) }
$code = Get-ChildItem $src -Filter *.cs | ForEach-Object { $_.FullName }

& (Join-Path $net 'csc.exe') /nologo /target:winexe /platform:x64 /optimize+ `
    "/out:$(Join-Path $root 'App Mixer.exe')" "/win32icon:$icon" "/win32manifest:$(Join-Path $src 'app.manifest')" `
    "/resource:$(Join-Path $src 'Theme.xaml'),Theme.xaml" $refs $code
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
Write-Host 'Built "App Mixer.exe"'
