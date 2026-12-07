<#
.SYNOPSIS
    Makes sure tools\esptool\esptool.exe exists: Espressif's official esptool, pinned to one
    version and checked against its SHA-256 before use. Prints the path to esptool.exe.
#>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'

$Version = 'v5.7.0'
$Url = "https://github.com/espressif/esptool/releases/download/$Version/esptool-$Version-windows-amd64.zip"
$Sha256 = 'c97911246149141eab535b3a6dd5367cd3c16ba17098bce27ac6af780708c9e9'

$dir = Join-Path $PSScriptRoot 'esptool'
$exe = Join-Path $dir 'esptool.exe'
$stamp = Join-Path $dir 'version.txt'

if ((Test-Path $exe) -and (Test-Path $stamp) -and ((Get-Content $stamp -Raw).Trim() -eq $Version)) {
    return $exe
}

Write-Host "Downloading esptool $Version from Espressif's GitHub releases..."
$tmp = Join-Path $env:TEMP "esptool-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    $zip = Join-Path $tmp 'esptool.zip'
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $Url -OutFile $zip -UseBasicParsing
    $actual = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $Sha256) { throw "esptool download failed its checksum (got $actual). Not using it." }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        foreach ($name in 'esptool.exe', 'LICENSE') {
            $entry = $archive.Entries | Where-Object { $_.Name -eq $name } | Select-Object -First 1
            if (-not $entry) { throw "esptool archive has no $name" }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $dir $name), $true)
        }
    } finally { $archive.Dispose() }
    Set-Content -Path $stamp -Value $Version
} finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
return $exe
