# Copyright (c) 2026 Intel Corporation
# SPDX-License-Identifier: MIT
#Requires -Version 5.1
<#
.SYNOPSIS
    Builds out\wsl-compactor-helper-<arch>.tar.gz, the Alpine rootfs that the app registers as a temporary WSL distro.

.DESCRIPTION
    Imports an Alpine minirootfs as a throwaway WSL distro, runs setup.sh in it, exports the result,
    gzips it, and unregisters the throwaway distro. Needs WSL 2 and network access to dl-cdn.alpinelinux.org.
    Does not need administrator rights.

    setup.sh runs inside the build distro, so each architecture has to be built on a machine of that
    architecture.

.PARAMETER Arch
    x64 or arm64. Defaults to this machine's architecture.

.PARAMETER WslVersion
    WSL version of the throwaway build distro. Use 1 on a machine that cannot run WSL 2, such as a VM without nested
    virtualization. The exported rootfs is a plain tarball, and the app imports it as WSL 2 either way.

.PARAMETER Proxy
    HTTP proxy for the download and for apk inside the build distro. Defaults to the https_proxy environment variable.
#>
[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64')]
    [string]$Arch,
    [ValidateSet(1, 2)]
    [int]$WslVersion = 2,
    [string]$Proxy = $(if ($env:https_proxy) { $env:https_proxy } else { $env:HTTPS_PROXY })
)

$ErrorActionPreference = 'Stop'
$env:WSL_UTF8 = '1'

# Checksums are in https://dl-cdn.alpinelinux.org/alpine/v3.25/releases/<alpine arch>/latest-releases.yaml
$Rootfs = @{
    x64   = @{ AlpineArch = 'x86_64';  Sha256 = '2ca566adec81d9e0002c2a50366c3a139236bfc9b5763165fd02809613bab568' }
    arm64 = @{ AlpineArch = 'aarch64'; Sha256 = 'd5b86450b26f7c28fd3a9384615e5b7054d1fb16addcabd8444478598dfb7672' }
}
$AlpineVersion = '3.25.0'
$AlpineBranch = 'v3.25'
$BuildDistro = 'WslDiskCompactor-Build'

# OSArchitecture still reports ARM64 when PowerShell itself is an emulated x64 process.
$hostArch = if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'arm64' } else { 'x64' }
if (-not $Arch) { $Arch = $hostArch }
if ($Arch -ne $hostArch) {
    throw "This is an $hostArch machine and WSL can only run $hostArch Linux here. Run build-helper.ps1 on an $Arch machine."
}

$AlpineArch = $Rootfs[$Arch].AlpineArch
$RootfsSha256 = $Rootfs[$Arch].Sha256
$RootfsName = "alpine-minirootfs-$AlpineVersion-$AlpineArch.tar.gz"
$RootfsUrl = "https://dl-cdn.alpinelinux.org/alpine/$AlpineBranch/releases/$AlpineArch/$RootfsName"

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$CacheDir = Join-Path $ScriptDir 'cache'
$OutDir = Join-Path $ScriptDir 'out'
$BuildDir = Join-Path $CacheDir 'build-distro'
$SetupScript = Join-Path $ScriptDir 'setup.sh'
$ExportTar = Join-Path $CacheDir 'helper-export.tar'
$OutImage = Join-Path $OutDir "wsl-compactor-helper-$Arch.tar.gz"
$ImageNotices = Join-Path $CacheDir "THIRD-PARTY-NOTICES-$Arch.txt"

# A simple function on purpose: an advanced one would bind -d to -Debug instead of passing it to wsl.exe.
function Invoke-Wsl {
    & wsl.exe @args
    if ($LASTEXITCODE -ne 0) {
        throw "wsl.exe $($args -join ' ') failed with exit code $LASTEXITCODE"
    }
}

function Get-DistroNames {
    $names = & wsl.exe --list --quiet 2>$null
    if ($LASTEXITCODE -ne 0) { return @() }
    return @($names | ForEach-Object { $_.Trim() } | Where-Object { $_ })
}

# automount is on by default, so the build distro sees the drive as /mnt/<letter>.
function ConvertTo-WslPath([string]$WindowsPath) {
    $full = [System.IO.Path]::GetFullPath($WindowsPath)
    return '/mnt/' + $full.Substring(0, 1).ToLowerInvariant() + $full.Substring(2).Replace('\', '/')
}

if (-not (Get-Command wsl.exe -ErrorAction SilentlyContinue)) {
    throw 'wsl.exe was not found. Install WSL 2 first.'
}

New-Item -ItemType Directory -Force -Path $CacheDir, $OutDir | Out-Null

$rootfs = Join-Path $CacheDir $RootfsName
if (-not (Test-Path $rootfs) -or (Get-FileHash $rootfs -Algorithm SHA256).Hash -ne $RootfsSha256.ToUpperInvariant()) {
    Write-Host "Downloading $RootfsName"
    $request = @{ Uri = $RootfsUrl; OutFile = $rootfs; UseBasicParsing = $true }
    if ($Proxy) { $request.Proxy = $Proxy }
    Invoke-WebRequest @request
    $actual = (Get-FileHash $rootfs -Algorithm SHA256).Hash
    if ($actual -ne $RootfsSha256.ToUpperInvariant()) {
        Remove-Item $rootfs -Force
        throw "SHA-256 mismatch for $RootfsName. Expected $RootfsSha256, got $actual."
    }
}

if ((Get-DistroNames) -contains $BuildDistro) {
    Write-Host "Removing the stale build distro $BuildDistro"
    Invoke-Wsl --unregister $BuildDistro
}

try {
    if (Test-Path $BuildDir) { Remove-Item $BuildDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $BuildDir | Out-Null

    Write-Host "Importing $BuildDistro"
    Invoke-Wsl --import $BuildDistro $BuildDir $rootfs --version $WslVersion

    Write-Host 'Running setup.sh'
    $proxyArgs = @()
    if ($Proxy) { $proxyArgs = @("http_proxy=$Proxy", "https_proxy=$Proxy") }
    Invoke-Wsl -d $BuildDistro -u root --exec /usr/bin/env @proxyArgs /bin/sh (ConvertTo-WslPath $SetupScript) (ConvertTo-WslPath $ImageNotices)

    Invoke-Wsl --terminate $BuildDistro

    Write-Host 'Exporting'
    if (Test-Path $ExportTar) { Remove-Item $ExportTar -Force }
    Invoke-Wsl --export $BuildDistro $ExportTar

    # Older wsl.exe builds cannot export tar.gz directly, so compress here.
    Write-Host "Compressing to $OutImage"
    $source = [System.IO.File]::OpenRead($ExportTar)
    try {
        $target = [System.IO.File]::Create($OutImage)
        try {
            $gzip = New-Object System.IO.Compression.GZipStream($target, [System.IO.Compression.CompressionLevel]::Optimal)
            try { $source.CopyTo($gzip) } finally { $gzip.Dispose() }
        } finally { $target.Dispose() }
    } finally { $source.Dispose() }
}
finally {
    if ((Get-DistroNames) -contains $BuildDistro) {
        & wsl.exe --unregister $BuildDistro | Out-Null
    }
    if (Test-Path $BuildDir) { Remove-Item $BuildDir -Recurse -Force -ErrorAction SilentlyContinue }
    if (Test-Path $ExportTar) { Remove-Item $ExportTar -Force -ErrorAction SilentlyContinue }
}

# The repository's THIRD-PARTY-NOTICES.txt lists these packages by hand. It is absent when only this folder was copied here.
$RepoNotices = Join-Path (Split-Path -Parent $ScriptDir) 'THIRD-PARTY-NOTICES.txt'
if (Test-Path $RepoNotices) {
    $listed = Get-Content $RepoNotices -Raw
    $missing = @(Get-Content $ImageNotices |
        Where-Object { $_ -match '^\S+-r\d+ (x86_64|aarch64) ' } |
        ForEach-Object { $_ -replace ' (x86_64|aarch64) ', ' ' } |
        Where-Object { -not $listed.Contains($_) })
    if ($missing) {
        Write-Warning ("THIRD-PARTY-NOTICES.txt does not match this image. Update these lines:`n" + ($missing -join "`n"))
    }
}

$image = Get-Item $OutImage
Write-Host ('Built {0} ({1:N1} MB, sha256 {2})' -f $image.FullName, ($image.Length / 1MB), (Get-FileHash $image.FullName -Algorithm SHA256).Hash)
