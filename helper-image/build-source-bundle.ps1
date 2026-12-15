# Copyright (c) 2026 Intel Corporation
# SPDX-License-Identifier: MIT
#Requires -Version 5.1
<#
.SYNOPSIS
    Builds out\oss-sources.tar.gz, the source code and build recipes for the GPL, LGPL, and MPL packages in the helper images.

.DESCRIPTION
    Reads the installed-package database from both helper images in out\. For every package origin that has a
    package under the GPL, LGPL, or MPL, it downloads the source archives from the Alpine distfiles mirror and
    checks them against the SHA-512 sums in the APKBUILD.
    It also downloads the APKBUILD and its patches from aports at the commit that built the package.
    Run build-helper.ps1 first. The ARM64 image has to be built on an ARM64 machine and copied to out\.
    Needs network access to distfiles.alpinelinux.org and gitlab.alpinelinux.org. Does not need administrator rights.

.PARAMETER Proxy
    HTTP proxy for the downloads. Defaults to the https_proxy environment variable.
#>
[CmdletBinding()]
param(
    [string]$Proxy = $(if ($env:https_proxy) { $env:https_proxy } else { $env:HTTPS_PROXY })
)

$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 slows downloads down a lot when it draws the progress bar.
$ProgressPreference = 'SilentlyContinue'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$OutDir = Join-Path $ScriptDir 'out'
$CacheDir = Join-Path $ScriptDir 'cache\oss-sources'
$DistDir = Join-Path $CacheDir 'distfiles'
$StageDir = Join-Path $CacheDir 'stage'
$OutBundle = Join-Path $OutDir 'oss-sources.tar.gz'
$Notices = Join-Path (Split-Path -Parent $ScriptDir) 'THIRD-PARTY-NOTICES.txt'
# The full path avoids a GNU tar earlier on PATH, which reads "D:" as a host name.
$Tar = Join-Path $env:SystemRoot 'System32\tar.exe'
# Matches GPL, LGPL, AGPL, and MPL. The MIT, BSD, Apache, and Zlib licenses in the images do not require us to provide source.
$SourceRequiredLicense = 'GPL|MPL'

function Invoke-Tar {
    & $Tar @args
    if ($LASTEXITCODE -ne 0) {
        throw "tar $($args -join ' ') failed with exit code $LASTEXITCODE"
    }
}

function Save-File([string]$Uri, [string]$Path) {
    $request = @{ Uri = $Uri; OutFile = $Path; UseBasicParsing = $true }
    if ($Proxy) { $request.Proxy = $Proxy }
    try {
        Invoke-WebRequest @request
    } catch {
        if (Test-Path $Path) { Remove-Item $Path -Force }
        throw
    }
}

function Test-Sha512([string]$Path, [string]$Expected) {
    return (Test-Path $Path) -and ((Get-FileHash $Path -Algorithm SHA512).Hash -eq $Expected.ToUpperInvariant())
}

if (-not (Test-Path $Tar)) {
    throw "$Tar was not found. Windows 10 version 1803 or later is required."
}
if (-not (Test-Path $Notices)) {
    throw "$Notices was not found. Run this script from a full checkout of the repository."
}

$images = @{}
foreach ($arch in 'x64', 'arm64') {
    $images[$arch] = Join-Path $OutDir "wsl-compactor-helper-$arch.tar.gz"
    if (-not (Test-Path $images[$arch])) {
        throw "$($images[$arch]) was not found. Run build-helper.ps1 on a machine of that architecture and copy its out\ folder here."
    }
}

# Packages come from the v<major>.<minor> branch of the release that the image is based on.
$release = @(Invoke-Tar -xzOf $images['x64'] ./etc/alpine-release)[0]
if ($release -notmatch '^(\d+\.\d+)\.\d+') {
    throw "Cannot read the Alpine version from /etc/alpine-release in $($images['x64']): '$release'"
}
$DistfilesUrl = "https://distfiles.alpinelinux.org/distfiles/v$($Matches[1])"

# One entry per package origin, which is the aports directory name.
$sources = @{}
foreach ($arch in 'x64', 'arm64') {
    $pkg = $ver = $origin = $commit = $license = $null
    # The trailing empty line closes the last record.
    foreach ($line in (@(Invoke-Tar -xzOf $images[$arch] ./lib/apk/db/installed) + '')) {
        # The apk db uses both P: and p:, so the match has to be case-sensitive.
        switch -CaseSensitive -Regex ($line) {
            '^P:(.+)$' { $pkg = $Matches[1] }
            '^V:(.+)$' { $ver = $Matches[1] }
            '^L:(.+)$' { $license = $Matches[1] }
            '^o:(.+)$' { $origin = $Matches[1] }
            '^c:(.+)$' { $commit = $Matches[1] }
            '^\s*$' {
                if ($pkg) {
                    if (-not $commit) { throw "$pkg has no aports commit in the $arch image." }
                    if (-not $sources.ContainsKey($origin)) {
                        $sources[$origin] = [pscustomobject]@{
                            Version        = $ver
                            Commit         = $commit
                            SourceRequired = $false
                            Packages       = New-Object 'System.Collections.Generic.SortedSet[string]'
                        }
                    }
                    $entry = $sources[$origin]
                    if ($entry.Version -ne $ver -or $entry.Commit -ne $commit) {
                        throw "$origin is $($entry.Version) at $($entry.Commit) in one place and $ver at $commit in another ($pkg, $arch image)."
                    }
                    if ($license -cmatch $SourceRequiredLicense) { $entry.SourceRequired = $true }
                    [void]$entry.Packages.Add($pkg)
                }
                $pkg = $ver = $origin = $commit = $license = $null
            }
        }
    }
}
$required = @($sources.Keys | Where-Object { $sources[$_].SourceRequired } | Sort-Object)
Write-Host "$($required.Count) of $($sources.Count) package origins in the helper images have a license that requires source code"

New-Item -ItemType Directory -Force -Path $OutDir, $DistDir | Out-Null
if (Test-Path $StageDir) { Remove-Item $StageDir -Recurse -Force }
$root = Join-Path $StageDir 'oss-sources'
New-Item -ItemType Directory -Force -Path $root | Out-Null

try {
    Copy-Item $Notices $root
    $manifest = New-Object 'System.Collections.Generic.List[string]'
    $linkCount = 0

    foreach ($origin in $required) {
        $entry = $sources[$origin]
        $dir = Join-Path $root "$origin-$($entry.Version)"
        $recipe = Join-Path $dir 'recipe'
        New-Item -ItemType Directory -Force -Path $recipe | Out-Null
        Write-Host "$origin $($entry.Version)"

        # The apk db does not say whether a package is in main or community, so try both.
        $aports = Join-Path $CacheDir "aports-$origin.tar.gz"
        $repo = $null
        foreach ($candidate in 'main', 'community') {
            $uri = "https://gitlab.alpinelinux.org/alpine/aports/-/archive/$($entry.Commit)/aports-$($entry.Commit).tar.gz?path=$candidate/$origin"
            try {
                Save-File $uri $aports
            } catch {
                $response = $_.Exception.Response
                if ($response -and [int]$response.StatusCode -eq 404) { continue }
                throw
            }
            $repo = $candidate
            break
        }
        if (-not $repo) {
            throw "aports commit $($entry.Commit) has neither main/$origin nor community/$origin."
        }
        # Windows cannot create symlinks without a privilege, so tar skips them and each one is replaced by a copy of its target.
        $links = @{}
        $excludes = @()
        foreach ($line in @(Invoke-Tar -tvzf $aports)) {
            if ($line -match '^l\S+(?:\s+\S+){7}\s+(\S+) -> (\S+)$') {
                $links[($Matches[1] -split '/', 4)[3]] = $Matches[2]
                $excludes += "--exclude=$($Matches[1])"
            }
        }
        # The archive nests the files as aports-<commit>-<path>/<repo>/<origin>/.
        Invoke-Tar -xzf $aports -C $recipe --strip-components 3 @excludes
        Remove-Item $aports -Force
        foreach ($link in $links.Keys) {
            $linkPath = Join-Path $recipe $link
            $target = Join-Path (Split-Path -Parent $linkPath) $links[$link]
            if (-not (Test-Path -LiteralPath $target -PathType Leaf)) { throw "$origin recipe link $link points to $($links[$link]), which is not a file." }
            Copy-Item -LiteralPath $target -Destination $linkPath
        }
        $linkCount += $links.Count

        $apkbuild = Join-Path $recipe 'APKBUILD'
        if (-not (Test-Path $apkbuild)) { throw "$repo/$origin at $($entry.Commit) has no APKBUILD." }

        foreach ($line in Get-Content $apkbuild) {
            if ($line -notmatch '^([0-9a-f]{128})\s+(\S+)\s*$') { continue }
            $expected = $Matches[1]
            $name = $Matches[2]

            # Patches and other files that live in the recipe directory are checked where they are.
            $local = Join-Path $recipe $name
            if (Test-Path $local) {
                if (-not (Test-Sha512 $local $expected)) { throw "SHA-512 mismatch for $origin recipe file $name." }
                continue
            }

            $cached = Join-Path $DistDir $name
            if (-not (Test-Sha512 $cached $expected)) {
                try {
                    Save-File "$DistfilesUrl/$name" $cached
                } catch {
                    throw "Could not download $name from $DistfilesUrl/: $($_.Exception.Message)"
                }
                if (-not (Test-Sha512 $cached $expected)) {
                    Remove-Item $cached -Force
                    throw "SHA-512 mismatch for $name. The APKBUILD expects $expected."
                }
            }
            Copy-Item $cached $dir
        }

        $manifest.Add(('{0}-{1}  {2}/{0}@{3}  {4}' -f $origin, $entry.Version, $repo, $entry.Commit, ($entry.Packages -join ', ')))
    }

    $header = @(
        "Source code for the packages in the WSL Disk Compactor helper images (Alpine $release) that",
        'are licensed under the GPL, LGPL, or MPL. Each directory holds the upstream source archives,',
        'and in recipe/** the APKBUILD and patches from aports at the commit that built the package.'
    )
    if ($linkCount) { $header += 'Symbolic links in recipe/** are replaced by copies of their targets.' }
    $header += '', 'Directory  aports path@commit  Packages'
    $text = (($header + $manifest) -join "`n") + "`n"
    [System.IO.File]::WriteAllText((Join-Path $root 'MANIFEST.txt'), $text, (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "Compressing to $OutBundle"
    Invoke-Tar -czf $OutBundle -C $StageDir oss-sources
}
finally {
    if (Test-Path $StageDir) { Remove-Item $StageDir -Recurse -Force -ErrorAction SilentlyContinue }
}

$bundle = Get-Item $OutBundle
Write-Host ('Built {0} ({1:N1} MB, sha256 {2})' -f $bundle.FullName, ($bundle.Length / 1MB), (Get-FileHash $bundle.FullName -Algorithm SHA256).Hash)
