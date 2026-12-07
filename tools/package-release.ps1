<#
.SYNOPSIS
    Builds the ready-to-run app folder, and optionally the release zip.

        tools\package-release.ps1 -Version v2.1.0            # dist\LedSpeedDisplay-v2.1.0.zip
        tools\package-release.ps1 -AppOnly -OutDir <folder>  # just <folder>\app (used by install.ps1)

    The app folder holds the service and tray (framework-dependent .NET 8), the display firmware
    from firmware\release, and esptool.exe for flashing. Needs the .NET 8 SDK.
#>
[CmdletBinding()]
param(
    [string]$Version = 'dev',
    [string]$OutDir,
    [switch]$AppOnly
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
if (-not $OutDir) { $OutDir = Join-Path $repo 'dist' }

$stage = if ($AppOnly) { $OutDir } else { Join-Path $OutDir "LedSpeedDisplay-$Version" }
$app = Join-Path $stage 'app'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Path $app -Force | Out-Null

foreach ($project in 'LedSpeedDisplay.Service', 'LedSpeedDisplay.Tray') {
    dotnet publish (Join-Path $repo "pc\src\$project") -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=true -p:DebugType=none -o $app --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "Building $project failed." }
}

$firmware = Join-Path $repo 'firmware\release'
if (-not (Test-Path (Join-Path $firmware 'firmware.json'))) { throw 'firmware\release is missing. Run firmware\build-release.ps1.' }
Copy-Item $firmware (Join-Path $app 'firmware') -Recurse

$esptool = & (Join-Path $PSScriptRoot 'get-esptool.ps1') | Select-Object -Last 1
Copy-Item $esptool (Join-Path $app 'esptool.exe')
Copy-Item (Join-Path (Split-Path $esptool) 'LICENSE') (Join-Path $app 'esptool-LICENSE.txt')

if ($AppOnly) { return $app }

foreach ($file in 'install.ps1', 'uninstall.ps1', 'README.md') {
    Copy-Item (Join-Path $repo $file) $stage
}
Copy-Item (Join-Path $repo 'wiring') (Join-Path $stage 'wiring') -Recurse

$zip = Join-Path $OutDir "LedSpeedDisplay-$Version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path $stage -DestinationPath $zip
Write-Host "Release: $zip"
return $zip
