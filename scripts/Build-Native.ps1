<#
.SYNOPSIS
    使用 .NET 10 Native AOT 编译 ASCliper 原生可执行文件（Windows x64），并可选直接运行。

.DESCRIPTION
    将 ASCliper.Worker、ASCliper.App（及可选 ASCliper.Cli）以 Native AOT 编译至单目录
    dist\ASCliper-native-run\（不写入 PORTABLE.txt，直接沿用本机偏好设置与模型目录），
    自动同步仓库内已下载的 FFmpeg 运行时，并清理非 win-x64 平台冗余库。

.EXAMPLE
    .\scripts\Build-Native.ps1
    .\scripts\Build-Native.ps1 -Run
    .\scripts\Build-Native.ps1 -IncludeCli -Run
#>
[CmdletBinding()]
param(
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",

    [string]$OutputDir = "",

    [string]$FfmpegPath = "",

    [switch]$IncludeCli,

    [switch]$Run
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "dist\ASCliper-native-run"
} elseif (-not [System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir = Join-Path $repoRoot $OutputDir
}

Write-Host "=== ASCliper Native AOT Builder ===" -ForegroundColor Cyan
Write-Host "Configuration : $Configuration"
Write-Host "OutputDir     : $OutputDir"

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

function Invoke-NativePublish([string]$projectRelPath) {
    $projPath = Join-Path $repoRoot $projectRelPath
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
    if ($LASTEXITCODE -ne 0) {
        throw "Native AOT 编译失败：$projectRelPath (ExitCode=$LASTEXITCODE)"
    }
}

Invoke-NativePublish "src\ASCliper.Worker\ASCliper.Worker.csproj"
Invoke-NativePublish "src\ASCliper.App\ASCliper.App.csproj"
if ($IncludeCli) {
    Invoke-NativePublish "src\ASCliper.Cli\ASCliper.Cli.csproj"
}

# 清理非 Windows x64 冗余原生库与调试符号，保持原生运行目录精简
$nonWinPatterns = @("linux-*", "macos-*", "win-arm64", "win-x86")
$runtimesDir = Join-Path $OutputDir "runtimes"
if (Test-Path $runtimesDir) {
    foreach ($pat in $nonWinPatterns) {
        Get-ChildItem -Path $runtimesDir -Directory -Filter $pat -Recurse -ErrorAction SilentlyContinue |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
}
Get-ChildItem -Path $OutputDir -File -ErrorAction SilentlyContinue |
    Where-Object { $_.Extension -eq ".pdb" -or $_.Name -eq "ggml-metal.metal" -or $_.Name -like "*.runtimeconfig.json" } |
    Remove-Item -Force -ErrorAction SilentlyContinue

# 自动同步本地已下载的 FFmpeg 运行时（若输出目录尚无 ffmpeg.exe）
$destFfmpegExe = Join-Path $OutputDir "runtimes\ffmpeg\ffmpeg.exe"
if (-not (Test-Path $destFfmpegExe)) {
    $ffmpegSource = $FfmpegPath
    if ([string]::IsNullOrWhiteSpace($ffmpegSource)) {
        $candidates = @(
            (Join-Path $repoRoot "runtimes\ffmpeg\ffmpeg.exe"),
            (Join-Path $repoRoot "src\ASCliper.App\bin\Release\net10.0\runtimes\ffmpeg\ffmpeg.exe"),
            (Join-Path $repoRoot "src\ASCliper.App\bin\Debug\net10.0\runtimes\ffmpeg\ffmpeg.exe")
        )
        $ffmpegSource = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    }

    if (-not [string]::IsNullOrWhiteSpace($ffmpegSource) -and (Test-Path $ffmpegSource)) {
        $ffmpegDest = Join-Path $OutputDir "runtimes\ffmpeg"
        New-Item -ItemType Directory -Path $ffmpegDest -Force | Out-Null
        $item = Get-Item -Path $ffmpegSource
        if ($item.PSIsContainer) {
            Get-ChildItem -Path $item.FullName -File -ErrorAction SilentlyContinue |
                Where-Object { $_.Extension -in @(".exe", ".dll") } |
                ForEach-Object { Copy-Item $_.FullName -Destination $ffmpegDest -Force }
        } else {
            Copy-Item -Path $item.FullName -Destination (Join-Path $ffmpegDest "ffmpeg.exe") -Force
            $dllPatterns = @("avcodec-*.dll", "avformat-*.dll", "avutil-*.dll", "avfilter-*.dll", "avdevice-*.dll", "swresample-*.dll", "swscale-*.dll", "postproc-*.dll")
            foreach ($pat in $dllPatterns) {
                Get-ChildItem -Path $item.DirectoryName -Filter $pat -File -ErrorAction SilentlyContinue |
                    ForEach-Object { Copy-Item $_.FullName -Destination $ffmpegDest -Force }
            }
        }
        Write-Host "-> Synced FFmpeg runtime into runtimes\ffmpeg\" -ForegroundColor Green
    }
}

$appExe = Join-Path $OutputDir "ASCliper.App.exe"
$workerExe = Join-Path $OutputDir "ASCliper.Worker.exe"
$appMb = if (Test-Path $appExe) { [Math]::Round((Get-Item $appExe).Length / 1MB, 2) } else { 0 }
$workerMb = if (Test-Path $workerExe) { [Math]::Round((Get-Item $workerExe).Length / 1MB, 2) } else { 0 }
Write-Host "=== Native AOT ready: App=$appMb MB, Worker=$workerMb MB ($OutputDir) ===" -ForegroundColor Green

if ($Run) {
    if (-not (Test-Path $appExe)) {
        throw "未找到原生编译输出：$appExe"
    }
    $proc = Start-Process -FilePath $appExe -WorkingDirectory $OutputDir -PassThru
    Write-Host "-> Launched Native ASCliper.App.exe (PID=$($proc.Id))" -ForegroundColor Cyan
}
