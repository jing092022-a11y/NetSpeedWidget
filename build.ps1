$ErrorActionPreference = 'Stop'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"
$outExe = Join-Path $dir "NetSpeedWidget.exe"
$src = Join-Path $dir "NetSpeedWidget.cs"
$manifest = Join-Path $dir "app.manifest"
$icon = Join-Path $dir "app.ico"
$petDir = Join-Path $dir "pets\calico"

$extraArgs = @()
if (Test-Path $icon) { $extraArgs += "/win32icon:$icon" }
foreach ($f in @("idle.png", "sleep.png", "run1.png", "run2.png", "run3.png", "run4.png", "petted.png", "eat.png", "grab.png", "alert.png", "blink.png", "groom.png", "stretch.png", "yawn.png", "hurt.png", "injured.png", "fall.png", "limp1.png", "limp2.png", "limp_jump.png")) {
    $fp = Join-Path $petDir $f
    if (Test-Path $fp) { $extraArgs += "/resource:$fp,calico_$f" }
}

& $csc /nologo /target:winexe /optimize+ /platform:anycpu `
    /win32manifest:$manifest `
    @extraArgs `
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
