# Build both plugins with the .NET Framework csc.exe that ships with Windows.
# Usage:
#   .\build.ps1 -GamePath "E:\Neowiz\Browndust2\BrownDust2_10000002"
param(
    [Parameter(Mandatory = $true)]
    [string]$GamePath
)

$ErrorActionPreference = 'Stop'

$root     = Split-Path -Parent $MyInvocation.MyCommand.Path
$managed  = Join-Path $GamePath 'BrownDust II_Data\Managed'
$core     = Join-Path $GamePath 'BepInEx\core'
$csc      = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$dist     = Join-Path $root 'dist'

if (-not (Test-Path $csc))     { throw "csc.exe not found: $csc" }
if (-not (Test-Path $managed)) { throw "Managed folder not found: $managed" }
if (-not (Test-Path $core))    { throw "BepInEx core not found: $core" }

New-Item -ItemType Directory -Force -Path $dist | Out-Null

$refs = @(
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.dll',
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Core.dll',
    (Join-Path $managed 'netstandard.dll'),
    (Join-Path $managed 'UnityEngine.CoreModule.dll'),
    (Join-Path $managed 'UnityEngine.dll'),
    (Join-Path $managed 'UnityEngine.UI.dll'),
    (Join-Path $managed 'UnityEngine.DirectorModule.dll'),
    (Join-Path $managed 'UnityEngine.IMGUIModule.dll'),
    (Join-Path $managed 'UnityEngine.TextRenderingModule.dll'),
    (Join-Path $managed 'UnityEngine.InputLegacyModule.dll'),
    (Join-Path $managed 'Unity.InputSystem.dll'),
    (Join-Path $managed 'TheraBytes.BetterUi.Runtime.dll'),
    (Join-Path $managed 'Unity.Timeline.dll'),
    (Join-Path $managed 'Google.Protobuf.dll'),
    (Join-Path $managed 'spine-csharp.dll'),
    (Join-Path $managed 'spine-unity.dll'),
    (Join-Path $managed 'Assembly-CSharp.dll'),
    (Join-Path $core 'BepInEx.dll'),
    (Join-Path $core '0Harmony.dll')
)

$projects = @(
    @{ Name = 'VariantSwitcher'; Out = 'BDXVariantProbe.dll'; Src = 'src\VariantSwitcher\Plugin.cs' },
    @{ Name = 'ModSwitcher';     Out = 'BDXModSwap.dll';      Src = 'src\ModSwitcher\Plugin.cs' }
)

foreach ($p in $projects) {
    $args = @('/nologo', '/target:library', '/platform:anycpu', "/out:$dist\$($p.Out)")
    foreach ($r in $refs) { $args += "/r:$r" }
    $args += (Join-Path $root $p.Src)

    Write-Host "Building $($p.Name) ..."
    & $csc $args
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $($p.Name)" }
}

Write-Host "`nDone. Output:"
Get-ChildItem $dist | Select-Object Name, Length | Format-Table -AutoSize
