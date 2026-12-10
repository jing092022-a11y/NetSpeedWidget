$ErrorActionPreference = 'Stop'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"
$outExe = Join-Path $dir "NetSpeedWidget.exe"
$src = Join-Path $dir "NetSpeedWidget.cs"
$manifest = Join-Path $dir "app.manifest"
$icon = Join-Path $dir "app.ico"

$iconArg = if (Test-Path $icon) { "/win32icon:$icon" } else { "" }

& $csc /nologo /target:winexe /optimize+ /platform:anycpu `
    /win32manifest:$manifest `
    $iconArg `
    /out:$outExe `
    /r:System.dll `
    /r:System.Core.dll `
    /r:System.Drawing.dll `
    /r:System.Windows.Forms.dll `
    /r:System.Xaml.dll `
    /r:"$wpf\WindowsBase.dll" `
    /r:"$wpf\PresentationCore.dll" `
    /r:"$wpf\PresentationFramework.dll" `
    $src

Write-Output ("Built successfully: " + $outExe + " (" + [math]::Round((Get-Item $outExe).Length / 1KB, 1) + " KB)")
