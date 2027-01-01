<#
.SYNOPSIS
    Downloads and verifies the official libdatachannel Windows x64 DLL for ClipSync.Windows.
.DESCRIPTION
    Idempotently fetches libdatachannel v0.25.1 (windows-x64), verifies both archive and DLL
    SHA-256 checksums, and places datachannel.dll into dotnet/ClipSync.Windows/native/win-x64/.
#>
[CmdletBinding()]
param(
    [string]$OutputPath = ""
)

$ErrorActionPreference = "Stop"

$Version = "v0.25.1"
$ZipName = "libdatachannel-$Version-windows-x64.zip"
$DownloadUrl = "https://github.com/paullouisageneau/libdatachannel/releases/download/$Version/$ZipName"
$ExpectedZipSha256 = "561B77285CC2F248182611131FBEB5F7811EE881E39A80EF74E741FFC4E15D7B"
$ExpectedDllSha256 = "ADB4D87BDCBA97798475765879E171181853DAB09B0AD6BC334682D94A6687E7"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Resolve-Path (Join-Path $scriptDir "..\..")
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $repoRoot "dotnet\ClipSync.Windows\native\win-x64\datachannel.dll"
}

if (Test-Path $OutputPath) {
    $existingHash = (Get-FileHash -Path $OutputPath -Algorithm SHA256).Hash
    if ($existingHash -eq $ExpectedDllSha256) {
        Write-Host "libdatachannel $Version (win-x64) already present and verified: $OutputPath"
        exit 0
    }
    Write-Warning "Existing datachannel.dll checksum mismatch ($existingHash); re-downloading..."
}

$targetDir = Split-Path -Parent $OutputPath
New-Item -ItemType Directory -Force -Path $targetDir | Out-Null

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("clipsync-ldc-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

try {
    $zipPath = Join-Path $tempDir $ZipName
    Write-Host "Downloading $DownloadUrl ..."
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $DownloadUrl -OutFile $zipPath -UseBasicParsing

    $actualZipHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
    if ($actualZipHash -ne $ExpectedZipSha256) {
        throw "Archive SHA-256 mismatch! Expected $ExpectedZipSha256, got $actualZipHash."
    }

    $extractDir = Join-Path $tempDir "extract"
    Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force

    $dllFile = Get-ChildItem -Path $extractDir -Recurse -Filter "datachannel.dll" | Select-Object -First 1
    if ($null -eq $dllFile) {
        throw "datachannel.dll not found inside $ZipName."
    }

    $actualDllHash = (Get-FileHash -Path $dllFile.FullName -Algorithm SHA256).Hash
    if ($actualDllHash -ne $ExpectedDllSha256) {
        throw "DLL SHA-256 mismatch! Expected $ExpectedDllSha256, got $actualDllHash."
    }

    Copy-Item -Path $dllFile.FullName -Destination $OutputPath -Force
    Write-Host "Verified and installed datachannel.dll ($Version) -> $OutputPath"
}
finally {
    if (Test-Path $tempDir) {
        Remove-Item -Path $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
