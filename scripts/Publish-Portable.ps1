<#
.SYNOPSIS
    构建 ASCliper 免 Python 绿色便携版（Windows x64）。

.DESCRIPTION
    支持输出两种加速版本：
      - Full      : 包含 NVIDIA CUDA 12 + DirectML + Vulkan + CPU 完整加速后端
      - Universal : 精简跨厂商通用版（DirectML + Vulkan + CPU，自动剔除 CUDA 原生大体积库）

    输出目录采用单目录便携布局：ASCliper.App.exe、ASCliper.Worker.exe 与 ASCliper.Cli.exe
    位于同一目录，并自动写入 PORTABLE.txt 使配置与缓存落地于 data/config 与 data/cache（与原生库 runtimes/ 清晰分离）。

.EXAMPLE
    .\scripts\Publish-Portable.ps1 -Edition Full -NativeAot -CreateZip
    .\scripts\Publish-Portable.ps1 -Edition Full -SelfContained -CreateZip
    .\scripts\Publish-Portable.ps1 -Edition Universal -NativeAot -FfmpegPath "C:\tools\ffmpeg.exe"
#>
[CmdletBinding()]
param(
    [ValidateSet("Full", "Universal")]
    [string]$Edition = "Full",

    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    [switch]$NativeAot,

    [switch]$SelfContained,

    [string]$OutputDir = "",

    [string]$FfmpegPath = "",

    [string[]]$CudaLibsDirs = @(),

    [switch]$SkipCli,

    [switch]$CreateZip
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $modeSuffix = if ($NativeAot) { "native" } elseif ($SelfContained) { "standalone" } else { "fx" }
    $OutputDir = Join-Path $repoRoot "dist\ASCliper-$($Edition.ToLowerInvariant())-win-x64-$modeSuffix"
} elseif (-not [System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir = Join-Path $repoRoot $OutputDir
}

Write-Host "=== ASCliper Portable Publisher ===" -ForegroundColor Cyan
Write-Host "Edition       : $Edition"
Write-Host "Configuration : $Configuration"
Write-Host "NativeAot     : $NativeAot"
Write-Host "SelfContained : $(if ($NativeAot) { 'True (Native AOT)' } else { $SelfContained })"
Write-Host "OutputDir     : $OutputDir"

if (Test-Path $OutputDir) {
    Remove-Item -Path $OutputDir -Recurse -Force
}
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$scArg = if ($SelfContained) { "true" } else { "false" }

function Invoke-DotnetPublish([string]$projectRelPath) {
    $projPath = Join-Path $repoRoot $projectRelPath
    if ($NativeAot) {
        Write-Host "-> Native AOT publishing $projectRelPath ..." -ForegroundColor Yellow
        & dotnet publish $projPath `
            -c $Configuration `
            -r win-x64 `
            -p:PublishAot=true `
            -p:DebugType=None `
            -p:DebugSymbols=false `
            -p:NativeDebugSymbols=false `
            -p:StripSymbols=true `
            -o $OutputDir
    } else {
        Write-Host "-> Publishing $projectRelPath ..." -ForegroundColor Yellow
        & dotnet publish $projPath `
            -c $Configuration `
            -r win-x64 `
            -p:PublishAot=false `
            --self-contained $scArg `
            -o $OutputDir `
            -p:DebugType=None `
            -p:DebugSymbols=false `
            -p:PublishSingleFile=false
    }
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish 失败：$projectRelPath (ExitCode=$LASTEXITCODE)"
    }
}

# 先发布 Worker（携带 ONNX 双运行时与 Whisper 多后端），再发布 App（与 Worker 同目录共享依赖）
Invoke-DotnetPublish "src\ASCliper.Worker\ASCliper.Worker.csproj"
Invoke-DotnetPublish "src\ASCliper.App\ASCliper.App.csproj"
if (-not $SkipCli) {
    Invoke-DotnetPublish "src\ASCliper.Cli\ASCliper.Cli.csproj"
}

# 清理非 Windows x64 冗余原生二进制（macOS/Linux/ARM Whisper 库与多余 PDB）
$nonWinPatterns = @("linux-*", "macos-*", "win-arm64", "win-x86")
$runtimesDir = Join-Path $OutputDir "runtimes"
if (Test-Path $runtimesDir) {
    foreach ($pat in $nonWinPatterns) {
        Get-ChildItem -Path $runtimesDir -Directory -Filter $pat -Recurse -ErrorAction SilentlyContinue |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
}
Get-ChildItem -Path $OutputDir -File -ErrorAction SilentlyContinue |
    Where-Object {
        $_.Extension -eq ".pdb" -or
        $_.Name -eq "ggml-metal.metal" -or
        ($NativeAot -and $_.Name -like "*.runtimeconfig.json")
    } |
    Remove-Item -Force -ErrorAction SilentlyContinue

# Universal 版本：剥离体积较大的 CUDA 原生加速库，保留 DirectML + Vulkan + CPU
if ($Edition -eq "Universal") {
    Write-Host "-> Stripping CUDA native binaries for Universal edition ..." -ForegroundColor Yellow
    $cudaTargets = @(
        (Join-Path $OutputDir "runtimes\onnx-cuda"),
        (Join-Path $OutputDir "runtimes\cuda12-libs"),
        (Join-Path $OutputDir "runtimes\cuda12"),
        (Join-Path $OutputDir "runtimes\cuda\win-x64")
    )
    foreach ($dir in $cudaTargets) {
        if (Test-Path $dir) {
            Remove-Item -Path $dir -Recurse -Force
        }
    }
    Get-ChildItem -Path (Join-Path $OutputDir "runtimes") -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match "cuda" } |
        Remove-Item -Force -ErrorAction SilentlyContinue
}

# 可选打包 FFmpeg（支持传 ffmpeg.exe 文件或目录，自动附带同目录 FFmpeg Shared DLL）
if (-not [string]::IsNullOrWhiteSpace($FfmpegPath) -and (Test-Path $FfmpegPath)) {
    $ffmpegDest = Join-Path $OutputDir "runtimes\ffmpeg"
    New-Item -ItemType Directory -Path $ffmpegDest -Force | Out-Null
    $itemInfo = Get-Item -Path $FfmpegPath
    if ($itemInfo.PSIsContainer) {
        $srcDir = $itemInfo.FullName
        Get-ChildItem -Path $srcDir -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Extension -in @(".exe", ".dll") } |
            ForEach-Object { Copy-Item $_.FullName -Destination $ffmpegDest -Force }
        Write-Host "-> Bundled FFmpeg binaries from directory $srcDir" -ForegroundColor Green
    } else {
        Copy-Item -Path $itemInfo.FullName -Destination (Join-Path $ffmpegDest "ffmpeg.exe") -Force
        $siblingDir = $itemInfo.DirectoryName
        $dllPatterns = @("avcodec-*.dll", "avformat-*.dll", "avutil-*.dll", "avfilter-*.dll", "avdevice-*.dll", "swresample-*.dll", "swscale-*.dll", "postproc-*.dll")
        foreach ($pat in $dllPatterns) {
            Get-ChildItem -Path $siblingDir -Filter $pat -File -ErrorAction SilentlyContinue |
                ForEach-Object { Copy-Item $_.FullName -Destination $ffmpegDest -Force }
        }
        Write-Host "-> Bundled ffmpeg.exe (and sibling Shared DLLs if present) from $($itemInfo.FullName)" -ForegroundColor Green
    }
}

# 可选打包 CUDA 12 / cuDNN 9 侧载运行库（仅 Full 版本）
if ($Edition -eq "Full" -and $CudaLibsDirs.Count -gt 0) {
    $cudaLibDest = Join-Path $OutputDir "runtimes\cuda12-libs"
    New-Item -ItemType Directory -Path $cudaLibDest -Force | Out-Null
    $patterns = @("cublas64_12.dll", "cublasLt64_12.dll", "cudnn64_9.dll", "cudnn_*64_9.dll", "cufft64_11.dll", "cudart64_12.dll", "nvrtc64_120_0.dll")
    foreach ($srcDir in $CudaLibsDirs) {
        if (-not (Test-Path $srcDir)) { continue }
        foreach ($pat in $patterns) {
            Get-ChildItem -Path $srcDir -Filter $pat -File -ErrorAction SilentlyContinue |
                ForEach-Object { Copy-Item $_.FullName -Destination $cudaLibDest -Force }
        }
    }
    Write-Host "-> Bundled CUDA 12 / cuDNN 9 redistributables into runtimes/cuda12-libs" -ForegroundColor Green
}

# 创建便携目录结构与便携标记文件（data/ 存放配置与缓存，避免与原生库目录 runtimes/ 名称重合）
foreach ($sub in @("models", "output", "data\cache", "data\config")) {
    New-Item -ItemType Directory -Path (Join-Path $OutputDir $sub) -Force | Out-Null
}

@"
ASCliper Portable Mode
Edition: $Edition
NativeAot: $NativeAot
SelfContained: $(if ($NativeAot) { "True" } else { $SelfContained })
BuiltAtUtc: $([DateTime]::UtcNow.ToString("O"))
"@ | Set-Content -Path (Join-Path $OutputDir "PORTABLE.txt") -Encoding UTF8

# 生成核心可执行文件校验清单
$manifestLines = @()
foreach ($exeName in @("ASCliper.App.exe", "ASCliper.Worker.exe", "ASCliper.Cli.exe")) {
    $exePath = Join-Path $OutputDir $exeName
    if (Test-Path $exePath) {
        $hash = (Get-FileHash -Path $exePath -Algorithm SHA256).Hash.ToLowerInvariant()
        $manifestLines += "$hash  $exeName"
    }
}
$manifestLines | Set-Content -Path (Join-Path $OutputDir "MANIFEST.sha256") -Encoding UTF8

$totalMb = [Math]::Round(((Get-ChildItem -Path $OutputDir -Recurse -File | Measure-Object -Property Length -Sum).Sum / 1MB), 1)
Write-Host "=== Portable package ready ($totalMb MB): $OutputDir ===" -ForegroundColor Green

if ($CreateZip) {
    $zipPath = "$OutputDir.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path "$OutputDir\*" -DestinationPath $zipPath -CompressionLevel Optimal
    $zipHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    "$zipHash  $(Split-Path $zipPath -Leaf)" | Set-Content -Path "$zipPath.sha256" -Encoding UTF8
    Write-Host "=== Archive created: $zipPath (SHA-256: $zipHash) ===" -ForegroundColor Green
}
