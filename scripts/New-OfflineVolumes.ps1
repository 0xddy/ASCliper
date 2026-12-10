#Requires -Version 7.2
<#
.SYNOPSIS
    Combine the checked Windows build and the pinned model files into tested 1,900 MiB 7z volumes.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ProgramZip,
    [Parameter(Mandatory)][string]$ProgramSha256,
    [Parameter(Mandatory)][string]$CacheDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$SevenZip = '7z'
)
$ErrorActionPreference = 'Stop'
$ProgramZip = (Resolve-Path -LiteralPath $ProgramZip).Path
$CacheDirectory = (Resolve-Path -LiteralPath $CacheDirectory).Path
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if ((Get-FileHash -LiteralPath $ProgramZip -Algorithm SHA256).Hash -ne $ProgramSha256) {
    throw 'Program archive SHA-256 mismatch.'
}
$null = New-Item -ItemType Directory -Path $OutputDirectory
$stage = Join-Path $OutputDirectory 'ASCliper'
[IO.Compression.ZipFile]::ExtractToDirectory($ProgramZip, $stage)
$modelRoot = Join-Path $stage 'models'
if (Get-ChildItem -LiteralPath $modelRoot -File -Recurse -Force) { throw 'Unexpected models in program ZIP.' }
$manifest = Join-Path $PSScriptRoot 'offline-models.json'
$files = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
foreach ($item in $files) {
    if ($item.path -notmatch '^[a-z0-9_-]+/(onnx/)?[a-z0-9_.-]+$' -or $item.path.Contains('..')) { throw 'Invalid model path.' }
    $source = Join-Path $CacheDirectory $item.path
    $target = Join-Path $modelRoot $item.path
    if ((Get-Item -LiteralPath $source).Length -ne $item.size -or
        (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $item.sha256) {
        throw "Cached weight failed verification: $($item.path)"
    }
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
    # Reuse disk blocks on the runner. Only explicitly listed files enter the archive.
    try { $null = New-Item -ItemType HardLink -Path $target -Target $source -ErrorAction Stop }
    catch { [IO.File]::Copy($source, $target) }
}
$notices = Join-Path $stage 'model-licenses'
Copy-Item -LiteralPath "$PSScriptRoot/../docs/model-licenses" -Destination $notices -Recurse
Copy-Item -LiteralPath $manifest -Destination $notices
$archive = Join-Path $OutputDirectory 'ASCliper-Full.7z'
Push-Location -LiteralPath $OutputDirectory
try {
    & $SevenZip a -t7z -mx=1 -ms=off -mmt=2 -v1900m -bsp0 $archive ASCliper
    if ($LASTEXITCODE -ne 0) { throw '7-Zip creation failed.' }
    & $SevenZip t -bsp0 "$archive.001"
    if ($LASTEXITCODE -ne 0) { throw 'The split archive failed its extraction test.' }
} finally { Pop-Location }

$parts = @(Get-ChildItem -LiteralPath $OutputDirectory -File -Filter 'ASCliper-Full.7z.*' | Sort-Object Name)
if ($parts.Count -lt 2) { throw 'Missing archive volumes.' }
$hashes = for ($i=0; $i -lt $parts.Count; $i++) {
    $file = $parts[$i]
    if ($file.Name -ne ('ASCliper-Full.7z.{0:D3}' -f ($i+1)) -or $file.Length -le 0 -or $file.Length -gt 1900MB) {
        throw "Unexpected volume: $($file.Name)"
    }
    "$((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($file.Name)"
}
$hashes | Set-Content -LiteralPath "$OutputDirectory/SHA256SUMS" -Encoding utf8
$hashes | Write-Host
