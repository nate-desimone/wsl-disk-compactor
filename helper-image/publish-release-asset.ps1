# Copyright (c) 2026 Intel Corporation
# SPDX-License-Identifier: MIT
#Requires -Version 5.1
<#
.SYNOPSIS
    Uploads a file to a GitHub release as a release asset.

.DESCRIPTION
    Finds the release by tag name or numeric ID, then uploads the file with the GitHub REST API.
    Draft releases work too. If the release already has an asset with the same name, the script stops unless -Replace is given.
    Needs network access to api.github.com and uploads.github.com. Does not need administrator rights.

.PARAMETER Path
    The file to upload. The asset takes the name of the file.

.PARAMETER Release
    The tag name (Ex: v1.0.0) or the numeric ID of the release. A tag name is looked up among the 100 newest releases.

.PARAMETER Repository
    The repository as owner/name. Defaults to the origin remote of this checkout.

.PARAMETER Token
    A GitHub token that can write to the contents of the repository (a fine-grained token needs "Contents: Read and write").
    Defaults to the GITHUB_TOKEN environment variable. If that is empty, the script uses the password of the machine entry for
    api.github.com, or else github.com, in ~\_netrc or ~\.netrc (Ex: "machine api.github.com login not-used password <token>",
    on one line or several). Prefer these over -Token, because other processes can read command-line arguments.

.PARAMETER Replace
    Deletes an existing asset with the same name before the upload.

.PARAMETER Proxy
    HTTP proxy for the requests. Defaults to the https_proxy environment variable.

.EXAMPLE
    $env:GITHUB_TOKEN = '<token>'
    .\publish-release-asset.ps1 -Path .\out\oss-sources.tar.gz -Release v1.0.0
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    [Parameter(Mandatory)][string]$Release,
    [string]$Repository,
    [string]$Token = $env:GITHUB_TOKEN,
    [switch]$Replace,
    [string]$Proxy = $(if ($env:https_proxy) { $env:https_proxy } else { $env:HTTPS_PROXY })
)

$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 slows uploads down a lot when it draws the progress bar.
$ProgressPreference = 'SilentlyContinue'
# GitHub rejects anything older than TLS 1.2, which Windows PowerShell 5.1 can leave off.
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path

function Get-OriginRepository {
    $url = & git -C $ScriptDir remote get-url origin 2>$null
    if ($LASTEXITCODE -eq 0 -and $url -match 'github\.com[:/]([^/]+/[^/]+?)(?:\.git)?$') {
        return $Matches[1]
    }
    throw 'Cannot read the GitHub repository from the origin remote. Pass -Repository owner/name.'
}

# Returns the password of the first host name that has a machine entry in ~\_netrc or ~\.netrc. Does not support macdef.
function Get-NetrcPassword([string[]]$HostNames) {
    foreach ($name in '_netrc', '.netrc') {
        $netrc = Join-Path $HOME $name
        if (-not (Test-Path -LiteralPath $netrc -PathType Leaf)) { continue }
        $text = (Get-Content -LiteralPath $netrc | Where-Object { $_ -notmatch '^\s*#' }) -join "`n"
        $words = $text -split '\s+' | Where-Object { $_ }
        $entries = @()
        for ($i = 0; $i -lt $words.Count; $i++) {
            switch ($words[$i]) {
                'machine' { $entries += @{ Machine = $words[++$i] } }
                'default' { $entries += @{ Machine = '' } }
                'password' { if ($entries.Count) { $entries[-1].Password = $words[++$i] } }
                { $_ -in 'login', 'account' } { $i++ }
            }
        }
        foreach ($hostName in $HostNames) {
            $entry = $entries | Where-Object { $_.Machine -eq $hostName -and $_.Password } | Select-Object -First 1
            if ($entry) { return $entry.Password }
        }
    }
}

function Invoke-GitHub([string]$Method, [string]$Uri, [hashtable]$Extra = @{}) {
    $request = @{
        Method  = $Method
        Uri     = $Uri
        Headers = @{
            Authorization          = "Bearer $Token"
            Accept                 = 'application/vnd.github+json'
            'X-GitHub-Api-Version' = '2022-11-28'
        }
    } + $Extra
    if ($Proxy) { $request.Proxy = $Proxy }
    try {
        $response = Invoke-RestMethod @request
        # Windows PowerShell 5.1 returns a JSON array as one object, so emit its items one at a time.
        $response
    } catch {
        $detail = $_.ErrorDetails.Message
        # Windows PowerShell 5.1 leaves ErrorDetails empty, so read the body of the error response instead.
        if (-not $detail -and $_.Exception.Response) {
            $detail = (New-Object IO.StreamReader $_.Exception.Response.GetResponseStream()).ReadToEnd()
        }
        if (-not $detail) { $detail = $_.Exception.Message }
        throw "$Method $Uri failed: $detail"
    }
}

if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "$Path is not a file." }
if (-not $Token) { $Token = Get-NetrcPassword 'api.github.com', 'github.com' }
if (-not $Token) { throw 'No GitHub token. Set the GITHUB_TOKEN environment variable, add a machine entry for api.github.com to ~\_netrc or ~\.netrc, or pass -Token.' }
if (-not $Repository) { $Repository = Get-OriginRepository }

$file = Get-Item -LiteralPath $Path
$api = "https://api.github.com/repos/$Repository"

if ($Release -match '^\d+$') {
    $info = Invoke-GitHub Get "$api/releases/$Release"
} else {
    # The tag endpoint does not return drafts, but the list does.
    $info = Invoke-GitHub Get "$api/releases?per_page=100" | Where-Object { $_.tag_name -eq $Release } | Select-Object -First 1
    if (-not $info) { throw "No release with the tag $Release in $Repository." }
}

$existing = $info.assets | Where-Object { $_.name -eq $file.Name } | Select-Object -First 1
if ($existing) {
    if (-not $Replace) { throw "The release already has an asset named $($file.Name). Use -Replace to overwrite it." }
    Write-Host "Deleting the existing asset $($file.Name)..."
    Invoke-GitHub Delete "$api/releases/assets/$($existing.id)" | Out-Null
}

# upload_url is a URI template that ends in {?name,label}.
$uploadUrl = $info.upload_url -replace '\{\?.*\}$', ''
$uploadUri = '{0}?name={1}' -f $uploadUrl, [Uri]::EscapeDataString($file.Name)

Write-Host "Uploading $($file.Name) ($($file.Length) bytes) to $Repository release $($info.tag_name)..."
$asset = Invoke-GitHub Post $uploadUri @{ InFile = $file.FullName; ContentType = 'application/octet-stream' }

if ($asset.state -ne 'uploaded' -or $asset.size -ne $file.Length) {
    throw "GitHub reports the asset as $($asset.state) with $($asset.size) bytes, but the file has $($file.Length) bytes."
}
Write-Host "Done: $($asset.browser_download_url)"
