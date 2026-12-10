#Requires -Version 7.2
<#
.SYNOPSIS
    Verify cached default models and download missing or damaged files from pinned upstream revisions.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$CacheDirectory)

$ErrorActionPreference = 'Stop'
$CacheDirectory = [IO.Path]::GetFullPath($CacheDirectory)
$null = [IO.Directory]::CreateDirectory($CacheDirectory)
$files = Get-Content -LiteralPath "$PSScriptRoot/offline-models.json" -Raw | ConvertFrom-Json
$curl = (Get-Command curl -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$downloaded = 0
function Test-ModelDigest([string]$Path, $Item) {
    return (Test-Path -LiteralPath $Path -PathType Leaf) -and
        (Get-Item -LiteralPath $Path).Length -eq $Item.size -and
        (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -eq $Item.sha256
}

foreach ($item in $files) {
    if ($item.path -notmatch '^[a-z0-9_-]+/(onnx/)?[a-z0-9_.-]+$' -or $item.path.Contains('..') -or
        $item.url -notmatch '^https://huggingface\.co/[^/]+/[^/]+/resolve/[0-9a-f]{40}/' -or
        $item.sha256 -notmatch '^[0-9a-f]{64}$' -or $item.size -le 0) { throw 'Invalid model manifest.' }
    $path = Join-Path $CacheDirectory $item.path
    if (Test-ModelDigest $path $item) {
        Write-Host "Verified cache: $($item.path)"
        continue
    }
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    $temp = "$path.$([guid]::NewGuid().ToString('N')).part"
    Write-Host "Downloading $($item.path) ($($item.size) bytes)"
    try {
        & $curl --fail --silent --show-error --location --proto '=https' --proto-redir '=https' `
            --connect-timeout 30 --max-time 1800 --retry 4 --retry-all-errors --retry-delay 5 `
            --output $temp $item.url
        if ($LASTEXITCODE -ne 0 -or !(Test-ModelDigest $temp $item)) {
            throw "Download failed or size/SHA-256 mismatch: $($item.path)"
        }
        [IO.File]::Move($temp, $path, $true)
        $downloaded++
    } finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
    }
}
Write-Host "Verified $($files.Count) files. Downloaded $downloaded, reused $($files.Count - $downloaded)."
if ($env:GITHUB_STEP_SUMMARY) {
    "模型校验通过 $($files.Count) 个文件，下载 $downloaded 个，复用 $($files.Count - $downloaded) 个。" >> $env:GITHUB_STEP_SUMMARY
}
