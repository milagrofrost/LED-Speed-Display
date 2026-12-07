<#
.SYNOPSIS
    Builds the firmware and merges it into one image the tray app can flash at offset 0x0:
    firmware\release\led-speed-display-esp32.bin plus firmware.json (version + SHA-256).
    Needs PlatformIO. Run this after changing the firmware, and commit the release folder.
#>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$fw = $PSScriptRoot
$pio = (Get-Command pio -ErrorAction SilentlyContinue).Source
if (-not $pio) { $pio = Join-Path $env:USERPROFILE '.platformio\penv\Scripts\pio.exe' }
if (-not (Test-Path $pio)) { throw 'PlatformIO (pio) not found.' }
$esptool = & (Join-Path $fw '..\tools\get-esptool.ps1') | Select-Object -Last 1

Push-Location $fw
try {
    & $pio run -e esp32 | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Firmware build failed.' }
    & $pio run -e esp32 -t idedata | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not read build layout.' }
} finally { Pop-Location }

$build = Join-Path $fw '.pio\build\esp32'
$ide = Get-Content (Join-Path $build 'idedata.json') -Raw | ConvertFrom-Json
$images = @($ide.extra.flash_images | ForEach-Object { $_.offset; $_.path })
$images += $ide.extra.application_offset, (Join-Path $build 'firmware.bin')

$version = (Select-String -Path (Join-Path $fw 'platformio.ini') -Pattern 'LSD_FW_VERSION=\\"([^\\"]+)\\"').Matches[0].Groups[1].Value
$outDir = Join-Path $fw 'release'
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$out = Join-Path $outDir 'led-speed-display-esp32.bin'

& $esptool --chip esp32 merge-bin -o $out --flash-mode dio --flash-freq 40m --flash-size 4MB @images | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Merging the firmware image failed.' }

[ordered]@{
    version = $version
    chip    = 'esp32'
    file    = 'led-speed-display-esp32.bin'
    sha256  = (Get-FileHash $out -Algorithm SHA256).Hash.ToLowerInvariant()
} | ConvertTo-Json | Set-Content (Join-Path $outDir 'firmware.json') -Encoding UTF8
Write-Host "Firmware $version -> $out"
