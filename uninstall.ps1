#Requires -Version 5.1
<#
.SYNOPSIS
    Removes LED Speed Display v2. Keeps settings unless -RemoveSettings is given.

        powershell -ExecutionPolicy Bypass -File .\uninstall.ps1 [-RemoveSettings]
#>
[CmdletBinding()]
param(
    [string]$InstallDir = "$env:ProgramFiles\LED Speed Display",
    [switch]$RemoveSettings
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'LedSpeedDisplay'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host 'Please run this from PowerShell opened with "Run as Administrator".' -ForegroundColor Yellow
    exit 1
}

if (Get-Service $ServiceName -ErrorAction SilentlyContinue) {
    Write-Host 'Stopping and removing the service'
    Stop-Service $ServiceName -Force -ErrorAction SilentlyContinue
    sc.exe delete $ServiceName | Out-Null
}

Get-Process LedSpeedDisplay.Tray -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name 'LedSpeedDisplayTray' -ErrorAction SilentlyContinue

if (Test-Path $InstallDir) {
    Write-Host "Removing $InstallDir"
    Start-Sleep -Seconds 1  # let the service process exit
    Remove-Item $InstallDir -Recurse -Force
}

$dataDir = Join-Path $env:ProgramData 'LedSpeedDisplay'
if ($RemoveSettings -and (Test-Path $dataDir)) {
    Write-Host "Removing settings and logs in $dataDir"
    Remove-Item $dataDir -Recurse -Force
}

Write-Host 'LED Speed Display removed.' -ForegroundColor Green
if (-not $RemoveSettings) { Write-Host "Settings were kept in $dataDir." }
