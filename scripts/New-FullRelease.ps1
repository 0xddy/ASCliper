#Requires -Version 7.2
<#
.SYNOPSIS
    Run tests, publish the three Native AOT programs and build one checked Windows x64 Full ZIP.
    Always stage in a new directory. Installed programs, models and caches are never used for packaging.
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory = "",
    [string]$FfmpegArchive = "",
    [ValidatePattern('^full-[0-9]+\.[0-9]+$')]
    [string]$ReleaseTag = "full-0.0"
)

$ErrorActionPreference = "Stop"
if (-not $IsWindows) { throw "Windows x64 with the Native AOT toolchain is required." }
$root = (Resolve-Path -LiteralPath "$PSScriptRoot\..").Path
if (!$OutputDirectory) { $OutputDirectory = Join-Path $root "dist\releases" }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$work = Join-Path $OutputDirectory ([guid]::NewGuid().ToString("N"))
$null = New-Item -ItemType Directory -Path $work
$package = Join-Path $work "ASCliper-full-win-x64-native"
$ffmpegUrl = "https://github.com/GyanD/codexffmpeg/releases/download/7.1.1/ffmpeg-7.1.1-full_build-shared.zip"
$ffmpegHash = "9F28727E8B472A04C1D2E520AAA425DCA82721B995139B35710091130EA6E699"
if (!$FfmpegArchive) {
    $FfmpegArchive = Join-Path $work "ffmpeg.zip"
    Invoke-WebRequest -Uri $ffmpegUrl -OutFile $FfmpegArchive -MaximumRetryCount 3 -RetryIntervalSec 5
}
if ((Get-FileHash -LiteralPath $FfmpegArchive -Algorithm SHA256).Hash -ne $ffmpegHash) {
    throw "The FFmpeg 7.1.1 archive failed SHA-256 verification."
}
[IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path -LiteralPath $FfmpegArchive).Path, $work)
$ffRoot = Join-Path $work "ffmpeg-7.1.1-full_build-shared"
$ffmpeg = Join-Path $ffRoot "bin\ffmpeg.exe"
& $ffmpeg -hide_banner -version | Out-Null
if ($LASTEXITCODE -ne 0) { throw "FFmpeg failed its startup check." }

$oldTestFfmpeg = $env:ASCLIPER_TEST_FFMPEG_PATH
try {
    $env:ASCLIPER_TEST_FFMPEG_PATH = $ffmpeg
    & dotnet test "$root\ASCliper.slnx" -c Release --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw "Tests failed." }
} finally {
    $env:ASCLIPER_TEST_FFMPEG_PATH = $oldTestFfmpeg
}

& "$PSScriptRoot\Publish-Portable.ps1" -Edition Full -Configuration Release -NativeAot -OutputDir $package -FfmpegPath $ffmpeg
Copy-Item -LiteralPath "$ffRoot\LICENSE","$ffRoot\README.txt" -Destination "$package\runtimes\ffmpeg"
Copy-Item -LiteralPath "$root\README.md" -Destination $package
Set-Content -LiteralPath "$package/release-version.txt" -Value $ReleaseTag -Encoding ascii
& "$package\ASCliper.Cli.exe" scenes | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Packaged CLI failed its startup check." }
& "$package\runtimes\ffmpeg\ffmpeg.exe" -hide_banner -version | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Packaged FFmpeg failed its startup check." }

$zip = "$package.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($package, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
if ((Get-Item -LiteralPath $zip).Length -ge 2GB) { throw "ZIP exceeds the GitHub Release asset size limit." }
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    # The portable layout includes empty models, output and data directories.
    $files = $archive.Entries | Where-Object Name | ForEach-Object { $_.FullName.Replace('\','/') }
    $required = @(
        "ASCliper.App.exe", "ASCliper.Worker.exe", "ASCliper.Cli.exe", "release-version.txt", "PORTABLE.txt", "MANIFEST.sha256",
        "libSkiaSharp.dll", "libHarfBuzzSharp.dll", "runtimes/ffmpeg/ffmpeg.exe", "runtimes/ffmpeg/LICENSE",
        "runtimes/ffmpeg/avcodec-61.dll", "runtimes/ffmpeg/avformat-61.dll", "runtimes/ffmpeg/avutil-59.dll",
        "runtimes/onnx-cuda/onnxruntime.dll", "runtimes/onnx-cuda/onnxruntime_providers_cuda.dll",
        "runtimes/onnx-directml/onnxruntime.dll", "runtimes/cuda12/win-x64/ggml-cuda-whisper.dll",
        "runtimes/vulkan/win-x64/ggml-vulkan-whisper.dll", "runtimes/win-x64/whisper.dll"
    )
    foreach ($name in $required) {
        if ($files -notcontains $name) { throw "Incomplete Full package. Missing $name" }
    }
    if ($files -match '(^|/)(models|data|output|\.git|linux-[^/]+|macos-[^/]+|win-arm64|win-x86)/|\.(pdb|log|onnx|safetensors)$') {
        throw "Unexpected files in the Full package."
    }
} finally { $archive.Dispose() }

$digest = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "Full ZIP: $zip"
Write-Host "SHA-256: $digest"
if ($env:GITHUB_OUTPUT) {
    "zip=$zip" >> $env:GITHUB_OUTPUT
    "sha256=$digest" >> $env:GITHUB_OUTPUT
}
