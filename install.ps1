#Requires -Version 5.1
<#
.SYNOPSIS
    Builds and installs LED Speed Display v2: a Windows service plus a tray icon.

.DESCRIPTION
    Run from an elevated (Run as Administrator) PowerShell:

        powershell -ExecutionPolicy Bypass -File .\install.ps1

    It will:
      1. Remove the v1 PowerShell/NSSM service and its tray scheduled task, if present.
      2. Build the service and tray app with the .NET 8 SDK (skipped when run from a release zip,
         which already holds them in .\app and only needs the .NET 8 Desktop Runtime).
      3. Copy them to "C:\Program Files\LED Speed Display".
      4. Register the "LedSpeedDisplay" service (runs as LocalSystem, starts automatically).
      5. Start the tray icon at every sign-in.

    Settings live in C:\ProgramData\LedSpeedDisplay\config.json. Change them from the tray icon.
    Re-running this script upgrades in place and keeps your settings.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = "$env:ProgramFiles\LED Speed Display"
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'LedSpeedDisplay'
$RunKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$RunValue = 'LedSpeedDisplayTray'
$DataDir = Join-Path $env:ProgramData 'LedSpeedDisplay'
$Root = $PSScriptRoot

function Step($text) { Write-Host "==> $text" -ForegroundColor Cyan }

# --- Checks -----------------------------------------------------------------

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host 'Please run this from PowerShell opened with "Run as Administrator".' -ForegroundColor Yellow
    exit 1
}

# A release zip has the built app in .\app; a source checkout builds it first.
$Prebuilt = Test-Path (Join-Path $Root 'app\LedSpeedDisplay.Service.exe')
$hasDotnet = [bool](Get-Command dotnet -ErrorAction SilentlyContinue)
if ($Prebuilt) {
    if (-not $hasDotnet -or -not ((dotnet --list-runtimes) -match '^Microsoft\.WindowsDesktop\.App 8\.')) {
        Write-Host 'The .NET 8 Desktop Runtime is needed. Install it with:' -ForegroundColor Yellow
        Write-Host '    winget install Microsoft.DotNet.DesktopRuntime.8'
        exit 1
    }
}
elseif (-not $hasDotnet -or -not ((dotnet --list-sdks) -match '^8\.')) {
    Write-Host 'The .NET 8 SDK is needed to build. Install it with:' -ForegroundColor Yellow
    Write-Host '    winget install Microsoft.DotNet.SDK.8'
    Write-Host '(Or download the ready-built release zip from GitHub, which only needs the runtime.)'
    exit 1
}

# --- 1. Remove v1 -----------------------------------------------------------

$existing = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'" -ErrorAction SilentlyContinue
if ($existing -and ($existing.PathName -match 'nssm|powershell')) {
    Step 'Removing the v1 (PowerShell/NSSM) service'
    Stop-Service $ServiceName -Force -ErrorAction SilentlyContinue
    sc.exe delete $ServiceName | Out-Null
    $existing = $null

    # v1 kept settings as loose files; carry over brightness and the lock's network adapter.
    $config = @{}
    $brightnessFile = Join-Path $DataDir 'brightness-startup'
    if (Test-Path $brightnessFile) {
        $b = 0
        if ([int]::TryParse((Get-Content $brightnessFile -Raw).Trim(), [ref]$b)) { $config.brightness = $b }
    }
    $adapterFile = Join-Path $DataDir 'networkadapter'
    if (Test-Path $adapterFile) {
        $adapter = ((Get-Content $adapterFile -Raw) -split ',')[0].Trim()
        if ($adapter) { $config.lockNetworkAdapter = $adapter }
    }
    $configFile = Join-Path $DataDir 'config.json'
    if ($config.Count -gt 0 -and -not (Test-Path $configFile)) {
        $config | ConvertTo-Json | Set-Content -Path $configFile -Encoding UTF8
        Write-Host "    Kept your v1 settings: $($config.Keys -join ', ')"
    }

    # Make sure no v1 PowerShell loops are still running.
    Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" |
        Where-Object { $_.CommandLine -match 'LED Speed Display' } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
}
if (Get-ScheduledTask -TaskName 'LED Speed Display Systray' -ErrorAction SilentlyContinue) {
    Step 'Removing the v1 tray scheduled task'
    Unregister-ScheduledTask -TaskName 'LED Speed Display Systray' -Confirm:$false
}

# --- 2. Build ---------------------------------------------------------------

$staging = $null
if ($Prebuilt) {
    $publish = Join-Path $Root 'app'
}
else {
    Step 'Building (and fetching esptool for flashing the display)'
    $staging = Join-Path $env:TEMP "LedSpeedDisplay-publish-$([guid]::NewGuid().ToString('N'))"
    $publish = & (Join-Path $Root 'tools\package-release.ps1') -AppOnly -OutDir $staging | Select-Object -Last 1
}

# --- 3. Copy ----------------------------------------------------------------

if ($existing) {
    Step 'Stopping the running service'
    Stop-Service $ServiceName -Force
}
Get-Process LedSpeedDisplay.Tray -ErrorAction SilentlyContinue | Stop-Process -Force

Step "Installing to $InstallDir"
New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
$oldFirmware = Join-Path $InstallDir 'firmware'
if (Test-Path $oldFirmware) { Remove-Item $oldFirmware -Recurse -Force }
Copy-Item (Join-Path $publish '*') $InstallDir -Recurse -Force
if ($staging) { Remove-Item $staging -Recurse -Force }
New-Item -ItemType Directory -Path $DataDir -Force | Out-Null

# --- 4. Service -------------------------------------------------------------

$serviceExe = Join-Path $InstallDir 'LedSpeedDisplay.Service.exe'
if (-not $existing) {
    Step 'Registering the service'
    New-Service -Name $ServiceName -BinaryPathName "`"$serviceExe`"" -DisplayName 'LED Speed Display' `
        -Description 'Sends PC stats to the LED Speed Display and handles its TURBO button and key lock.' `
        -StartupType Automatic | Out-Null
    # Restart after 5 s if it ever crashes.
    sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
}
Start-Service $ServiceName

# --- 5. Tray ----------------------------------------------------------------

Step 'Setting up the tray icon'
$trayExe = Join-Path $InstallDir 'LedSpeedDisplay.Tray.exe'
Set-ItemProperty -Path $RunKey -Name $RunValue -Value "`"$trayExe`""
# Start it now, un-elevated, as the signed-in user.
Start-Process explorer.exe -ArgumentList "`"$trayExe`""

Write-Host ''
Write-Host 'Done. The display should show your CPU speed within a few seconds.' -ForegroundColor Green
Write-Host 'New ESP32? Plug it in, right-click the tray icon, choose "Display setup", select it and click "Install firmware".'
Write-Host "Right-click the tray icon to pick the TURBO power plan and the network adapter the key lock turns off."
Write-Host "Log: $DataDir\service.log"
