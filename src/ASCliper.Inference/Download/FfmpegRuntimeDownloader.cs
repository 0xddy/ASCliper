using System.IO.Compression;
using System.Runtime.InteropServices;

namespace ASCliper.Inference.Download;

public sealed record FfmpegPlatformPackage(
    string PlatformKey,
    string DisplayLabel,
    string ArchiveFileName,
    string DownloadUrl,
    string ApproxSizeText,
    long? ExpectedArchiveSizeBytes,
    string ExecutableFileName,
    bool IncludesSharedLibraries);

public sealed record FfmpegRuntimeStatus(
    bool IsReady,
    bool HasSharedDlls,
    string? ExecutablePath,
    string? SharedLibraryDirectory,
    string Summary);

/// <summary>
/// 跨平台 FFmpeg 运行时检测与自动下载安装器（支持 Windows x64/ARM64、Linux x64/ARM64、macOS ARM64/x64）：
/// 统一通过 <see cref="ModelDownloadManager"/> 下载（完整继承代理设置、断点续传、重试与节流进度），
/// 纯 C# 安全解压至 runtimes/ffmpeg/ 并在 Linux/macOS 自动赋予可执行权限 (0755)。
/// </summary>
public static class FfmpegRuntimeDownloader
{
    public const string ComponentId = "ffmpeg";
    public const string DisplayName = "FFmpeg 音视频运行时";

    public const string WindowsX64DownloadUrl =
        "https://github.com/GyanD/codexffmpeg/releases/download/7.1.1/ffmpeg-7.1.1-full_build-shared.zip";
    public const long WindowsX64ArchiveSizeBytes = 71_806_900L;

    public const string LinuxX64DownloadUrl =
        "https://ffmpeg.martin-riedl.de/redirect/latest/linux/amd64/release/ffmpeg.zip";
    public const string LinuxArm64DownloadUrl =
        "https://ffmpeg.martin-riedl.de/redirect/latest/linux/arm64/release/ffmpeg.zip";
    public const string MacOsArm64DownloadUrl =
        "https://ffmpeg.martin-riedl.de/redirect/latest/macos/arm64/release/ffmpeg.zip";
    public const string MacOsX64DownloadUrl =
        "https://ffmpeg.martin-riedl.de/redirect/latest/macos/amd64/snapshot/ffmpeg.zip";

    public static FfmpegPlatformPackage ResolveCurrentPlatformPackage() =>
        ResolvePlatformPackage(
            isWindows: OperatingSystem.IsWindows(),
            isMacOS: OperatingSystem.IsMacOS(),
            isLinux: OperatingSystem.IsLinux(),
            arch: RuntimeInformation.OSArchitecture);

    public static FfmpegPlatformPackage ResolvePlatformPackage(
        bool isWindows,
        bool isMacOS,
        bool isLinux,
        Architecture arch)
    {
        if (isWindows)
        {
            return new FfmpegPlatformPackage(
                PlatformKey: arch == Architecture.Arm64 ? "win-arm64" : "win-x64",
                DisplayLabel: "FFmpeg 7.1.1 (Windows Shared)",
                ArchiveFileName: "ffmpeg-7.1.1-full_build-shared.zip",
                DownloadUrl: WindowsX64DownloadUrl,
                ApproxSizeText: "~68.5 MB",
                ExpectedArchiveSizeBytes: WindowsX64ArchiveSizeBytes,
                ExecutableFileName: "ffmpeg.exe",
                IncludesSharedLibraries: true);
        }

        if (isMacOS)
        {
            return arch == Architecture.Arm64
                ? new FfmpegPlatformPackage(
                    PlatformKey: "osx-arm64",
                    DisplayLabel: "FFmpeg (macOS Apple Silicon)",
                    ArchiveFileName: "ffmpeg-macos-arm64.zip",
                    DownloadUrl: MacOsArm64DownloadUrl,
                    ApproxSizeText: "~27 MB",
                    ExpectedArchiveSizeBytes: null,
                    ExecutableFileName: "ffmpeg",
                    IncludesSharedLibraries: false)
                : new FfmpegPlatformPackage(
                    PlatformKey: "osx-x64",
                    DisplayLabel: "FFmpeg (macOS Intel x64)",
                    ArchiveFileName: "ffmpeg-macos-x64.zip",
                    DownloadUrl: MacOsX64DownloadUrl,
                    ApproxSizeText: "~31 MB",
                    ExpectedArchiveSizeBytes: null,
                    ExecutableFileName: "ffmpeg",
                    IncludesSharedLibraries: false);
        }

        if (isLinux)
        {
            return arch == Architecture.Arm64
                ? new FfmpegPlatformPackage(
                    PlatformKey: "linux-arm64",
                    DisplayLabel: "FFmpeg (Linux ARM64)",
                    ArchiveFileName: "ffmpeg-linux-arm64.zip",
                    DownloadUrl: LinuxArm64DownloadUrl,
                    ApproxSizeText: "~28 MB",
                    ExpectedArchiveSizeBytes: null,
                    ExecutableFileName: "ffmpeg",
                    IncludesSharedLibraries: false)
                : new FfmpegPlatformPackage(
                    PlatformKey: "linux-x64",
                    DisplayLabel: "FFmpeg (Linux x64)",
                    ArchiveFileName: "ffmpeg-linux-x64.zip",
                    DownloadUrl: LinuxX64DownloadUrl,
                    ApproxSizeText: "~32 MB",
                    ExpectedArchiveSizeBytes: null,
                    ExecutableFileName: "ffmpeg",
                    IncludesSharedLibraries: false);
        }

        throw new PlatformNotSupportedException($"暂不支持自动下载当前平台的 FFmpeg（{RuntimeInformation.OSDescription} / {arch}）。");
    }

    public static string GetManagedInstallDirectory(string? baseDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        return Path.Combine(root, "runtimes", "ffmpeg");
    }

    public static FfmpegRuntimeStatus InspectStatus(
        string? configuredExecutablePath = null,
        string? baseDirectory = null,
        bool includeSystemPath = true)
    {
        var root = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        var exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

        var candidates = new List<string?>
        {
            configuredExecutablePath,
            Environment.GetEnvironmentVariable("ASCLIPER_FFMPEG_PATH"),
            Path.Combine(root, "runtimes", "ffmpeg", exeName),
            Path.Combine(root, "runtimes", "tools", exeName),
            Path.Combine(root, exeName)
        };

        string? resolvedExe = null;
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                resolvedExe = Path.GetFullPath(candidate);
                break;
            }
        }

        if (resolvedExe is null && includeSystemPath)
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var probe = Path.Combine(dir, exeName);
                    if (File.Exists(probe))
                    {
                        resolvedExe = Path.GetFullPath(probe);
                        break;
                    }
                }
                catch
                {
                    // 忽略 PATH 中的非法路径片段
                }
            }
        }

        var sharedPattern = OperatingSystem.IsWindows()
            ? "avcodec-*.dll"
            : (OperatingSystem.IsMacOS() ? "libavcodec*.dylib" : "libavcodec.so*");
        var sharedCandidates = new List<string?>();
        if (!string.IsNullOrWhiteSpace(resolvedExe))
            sharedCandidates.Add(Path.GetDirectoryName(resolvedExe));
        sharedCandidates.Add(Path.Combine(root, "runtimes", "ffmpeg"));
        sharedCandidates.Add(Path.Combine(root, "ffmpeg"));
        sharedCandidates.Add(root);

        string? sharedDir = null;
        foreach (var dir in sharedCandidates.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (Directory.Exists(dir) && Directory.EnumerateFiles(dir!, sharedPattern).Any())
                {
                    sharedDir = Path.GetFullPath(dir!);
                    break;
                }
            }
            catch
            {
                // 忽略不可访问目录
            }
        }

        if (resolvedExe is not null)
        {
            var mode = sharedDir is not null ? "CLI + Shared 动态库就绪" : "CLI 就绪";
            return new FfmpegRuntimeStatus(
                IsReady: true,
                HasSharedDlls: sharedDir is not null,
                ExecutablePath: resolvedExe,
                SharedLibraryDirectory: sharedDir,
                Summary: $"{mode} · {resolvedExe}");
        }

        return new FfmpegRuntimeStatus(
            IsReady: false,
            HasSharedDlls: false,
            ExecutablePath: null,
            SharedLibraryDirectory: sharedDir,
            Summary: "未安装 · 音轨分析、试听与导出依赖 FFmpeg，可点击右侧一键下载（支持代理）");
    }

    public static async Task<FfmpegRuntimeStatus> DownloadAndInstallAsync(
        ModelDownloadManager downloader,
        string? targetDirectory = null,
        IProgress<DownloadProgressInfo>? progress = null,
        CancellationToken cancellationToken = default,
        FfmpegPlatformPackage? platformPackage = null)
    {
        ArgumentNullException.ThrowIfNull(downloader);

        var pkg = platformPackage ?? ResolveCurrentPlatformPackage();
        var installDir = string.IsNullOrWhiteSpace(targetDirectory)
            ? GetManagedInstallDirectory()
            : Path.GetFullPath(targetDirectory);
        var stagingRoot = Path.Combine(installDir, ".download");
        Directory.CreateDirectory(stagingRoot);

        var item = new ModelDownloadItem(
            ComponentId: ComponentId,
            RelativePath: pkg.ArchiveFileName,
            Url: pkg.DownloadUrl,
            ExpectedSizeBytes: pkg.ExpectedArchiveSizeBytes);

        var zipPath = Path.Combine(stagingRoot, pkg.ArchiveFileName);
        await downloader.DownloadAssetAsync(item, stagingRoot, progress, maxRetries: 3, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        var zipLen = File.Exists(zipPath) ? new FileInfo(zipPath).Length : 0L;
        progress?.Report(new DownloadProgressInfo(ComponentId, pkg.ArchiveFileName, zipLen, zipLen > 0 ? zipLen : pkg.ExpectedArchiveSizeBytes, "正在解压安装"));

        var extractedCount = ExtractBinariesFromArchive(zipPath, installDir, pkg.ExecutableFileName, cancellationToken);
        if (extractedCount == 0)
        {
            throw new InvalidDataException("下载的 FFmpeg 压缩包中未包含有效可执行文件或动态库。");
        }

        // 安装成功后清理压缩包与空临时目录，节省磁盘空间
        try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
        try { if (Directory.Exists(stagingRoot) && !Directory.EnumerateFileSystemEntries(stagingRoot).Any()) Directory.Delete(stagingRoot); } catch { }

        var installedExe = Path.Combine(installDir, pkg.ExecutableFileName);
        if (!File.Exists(installedExe))
        {
            throw new FileNotFoundException($"解压完成但未找到 {pkg.ExecutableFileName}。", installedExe);
        }

        progress?.Report(new DownloadProgressInfo(ComponentId, pkg.ExecutableFileName, zipLen, zipLen > 0 ? zipLen : pkg.ExpectedArchiveSizeBytes, "FFmpeg 已就绪"));
        return InspectStatus(installedExe, baseDirectory: Path.GetDirectoryName(Path.GetDirectoryName(installDir)), includeSystemPath: false);
    }

    /// <summary>
    /// 从多平台 FFmpeg ZIP 压缩包安全提取可执行文件与共享库（防路径穿越 + 原子替换 + Linux/macOS 自动赋予 0755 权限）。
    /// </summary>
    public static int ExtractBinariesFromArchive(
        string zipPath,
        string destinationDirectory,
        string? primaryExecutableName = null,
        CancellationToken cancellationToken = default)
    {
        var fullDest = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(fullDest);
        var normalizedRoot = fullDest.EndsWith(Path.DirectorySeparatorChar)
            ? fullDest
            : fullDest + Path.DirectorySeparatorChar;

        var extracted = 0;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name))
                continue;

            var normalizedEntry = entry.FullName.Replace('\\', '/');
            var inBinOrRoot = normalizedEntry.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                              || normalizedEntry.StartsWith("bin/", StringComparison.OrdinalIgnoreCase)
                              || !normalizedEntry.Contains('/');
            if (!inBinOrRoot)
                continue;

            var safeFileName = Path.GetFileName(entry.Name);
            if (!IsRecognizedFfmpegBinary(safeFileName, primaryExecutableName))
                continue;

            if (string.IsNullOrWhiteSpace(safeFileName) || safeFileName.Contains("..", StringComparison.Ordinal))
                throw new InvalidDataException($"检测到非法压缩包文件名：{entry.FullName}");

            var targetPath = Path.GetFullPath(Path.Combine(fullDest, safeFileName));
            if (!targetPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"检测到非法 ZIP 越界路径：{entry.FullName}");

            var tmpPath = targetPath + ".tmp";
            try
            {
                entry.ExtractToFile(tmpPath, overwrite: true);
                File.Move(tmpPath, targetPath, overwrite: true);
                EnsureUnixExecutableIfNeeded(targetPath, safeFileName);
                extracted++;
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
        }

        return extracted;
    }

    private static bool IsRecognizedFfmpegBinary(string fileName, string? primaryExecutableName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        if (!string.IsNullOrWhiteSpace(primaryExecutableName)
            && string.Equals(fileName, primaryExecutableName, StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.Equals(fileName, "ffmpeg", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "ffprobe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "ffplay", StringComparison.OrdinalIgnoreCase))
            return true;

        var ext = Path.GetExtension(fileName);
        if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".dylib", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".so", StringComparison.OrdinalIgnoreCase))
            return true;

        // Linux 版本化共享库（如 libavcodec.so.61）
        if (fileName.Contains(".so.", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static void EnsureUnixExecutableIfNeeded(string filePath, string fileName)
    {
        if (OperatingSystem.IsWindows())
            return;

        var isExec = string.Equals(fileName, "ffmpeg", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(fileName, "ffprobe", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(fileName, "ffplay", StringComparison.OrdinalIgnoreCase);
        if (!isExec)
            return;

        try
        {
#pragma warning disable CA1416
            File.SetUnixFileMode(
                filePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
#pragma warning restore CA1416
        }
        catch
        {
            // 非 POSIX 文件系统忽略权限设置异常
        }
    }
}
