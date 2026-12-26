# Downloads NSIS into installer\tools\nsis so building the installer needs no system-wide install.
# NSIS is zlib/libpng licensed and may be redistributed.
#
# Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File installer\get-nsis.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File installer\get-nsis.ps1 -NoProxy
#   powershell -NoProfile -ExecutionPolicy Bypass -File installer\get-nsis.ps1 -Proxy socks5h://127.0.0.1:1080
#
# Notes:
#   - Keep this file ASCII-only: Windows PowerShell 5.1 reads BOM-less scripts as ANSI.
#   - SourceForge is unreachable directly on some networks. By default the local proxy is
#     used only when something is listening on it; -NoProxy forces a direct download,
#     -Proxy pins an explicit proxy.
#   - The SHA-256 of the pinned archive is verified. Bump -Version and -Sha256 together.

param(
    [string]$Version = "3.13",
    [string]$Sha256 = "BA63DFFC4410EE89193E1CB5A41989991BD77C61068DA17E3156D136B7B0B3D8",
    [string]$Proxy = "socks5h://127.0.0.1:10808",
    [switch]$NoProxy
)

$ErrorActionPreference = "Stop"
$installerDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$outRoot = Join-Path $installerDir "tools\nsis"
$zipPath = Join-Path $outRoot ("nsis-{0}.zip" -f $Version)
$dirPath = Join-Path $outRoot ("nsis-{0}" -f $Version)
$makensis = Join-Path $dirPath "makensis.exe"

if (Test-Path $makensis) {
    Write-Host "NSIS already present: $makensis"
    exit 0
}

New-Item -ItemType Directory -Force -Path $outRoot | Out-Null

$url = "https://downloads.sourceforge.net/project/nsis/NSIS%203/$Version/nsis-$Version.zip"
$curlArgs = @("-sSL", "--fail", "--retry", "3", "-o", $zipPath)
if ($NoProxy) {
    Write-Host "Downloading (direct) $url"
}
elseif ($Proxy -and $PSBoundParameters.ContainsKey("Proxy")) {
    $curlArgs += @("--proxy", $Proxy)
    Write-Host "Downloading (proxy $Proxy) $url"
}
else {
    # Auto-detect: use the local proxy only when something accepts connections on it.
    $proxyInUse = $null
    if ($Proxy -match '//([^:/]+):(\d+)') {
        $client = New-Object System.Net.Sockets.TcpClient
        try {
            $pending = $client.BeginConnect($Matches[1], [int]$Matches[2], $null, $null)
            if ($pending.AsyncWaitHandle.WaitOne(500) -and $client.Connected) {
                $proxyInUse = $Proxy
            }
        }
        catch {
            $proxyInUse = $null
        }
        finally {
            $client.Close()
        }
    }
    if ($proxyInUse) {
        $curlArgs += @("--proxy", $proxyInUse)
        Write-Host "Downloading (proxy $proxyInUse detected) $url"
    }
    else {
        Write-Host "Downloading (direct) $url"
    }
}
$curlArgs += $url
& curl.exe @curlArgs
if ($LASTEXITCODE -ne 0) {
    throw "Download failed (curl exit $LASTEXITCODE). Check the network, or pass -Proxy / -NoProxy."
}
if (-not (Test-Path $zipPath)) {
    throw "Downloaded zip is missing: $zipPath"
}

$actual = (Get-FileHash $zipPath -Algorithm SHA256).Hash
if ($actual -ne $Sha256) {
    Remove-Item $zipPath -Force
    throw "SHA-256 mismatch for nsis-$Version.zip: expected $Sha256, got $actual."
}

Write-Host "Extracting to $outRoot"
Expand-Archive -Path $zipPath -DestinationPath $outRoot -Force
Remove-Item $zipPath -Force

if (-not (Test-Path $makensis)) {
    throw "makensis.exe not found at $makensis after extraction. Inspect the zip layout."
}
$versionOut = & $makensis /VERSION
Write-Host "NSIS $versionOut ready at $dirPath"
