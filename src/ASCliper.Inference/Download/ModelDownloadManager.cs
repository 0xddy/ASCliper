using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace ASCliper.Inference.Download;

public sealed record ModelDownloadItem(
    string ComponentId,
    string RelativePath,
    string Url,
    long? ExpectedSizeBytes = null,
    string? ExpectedSha256 = null);

public sealed record DownloadProgressInfo(
    string ComponentId,
    string FileName,
    long BytesReceived,
    long? TotalBytes,
    string Status);

public sealed record ProxyTestResult(
    bool Reachable,
    int? StatusCode,
    long LatencyMs,
    string Message);

/// <summary>
/// 纯 C# 原生模型与运行库下载管理器（彻底替代 Python download_support.py / environment.ps1）：
/// 支持 HTTP Range 断点续传、服务器忽略 Range 自动回退、指数退避重试、严格代理隔离、SHA-256 原子校验与防 Zip-Slip 解压。
/// </summary>
public sealed class ModelDownloadManager : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;

    public ModelDownloadManager(bool proxyEnabled = false, string? proxyUrl = null, TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            UseProxy = proxyEnabled
        };

        if (proxyEnabled)
        {
            if (string.IsNullOrWhiteSpace(proxyUrl) || !Uri.TryCreate(proxyUrl, UriKind.Absolute, out var uri))
            {
                handler.Dispose();
                throw new ArgumentException($"无效的代理地址：{proxyUrl}", nameof(proxyUrl));
            }

            handler.Proxy = new WebProxy(uri);
        }

        _httpClient = new HttpClient(handler)
        {
            Timeout = timeout ?? TimeSpan.FromMinutes(30)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("ASCliper/0.1 (.NET 10)");
        _ownsClient = true;
    }

    /// <summary>供单元测试注入自定义 HttpMessageHandler（模拟 Range 续传、断网重试与哈希损坏）。</summary>
    public ModelDownloadManager(HttpMessageHandler customHandler)
    {
        _httpClient = new HttpClient(customHandler) { Timeout = TimeSpan.FromMinutes(5) };
        _ownsClient = true;
    }

    public async Task<ProxyTestResult> TestConnectivityAsync(
        string testUrl = "https://huggingface.co",
        CancellationToken cancellationToken = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, testUrl);
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            sw.Stop();
            var ok = (int)resp.StatusCode < 500;
            return new ProxyTestResult(ok, (int)resp.StatusCode, sw.ElapsedMilliseconds, $"HTTP {(int)resp.StatusCode} ({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ProxyTestResult(false, null, sw.ElapsedMilliseconds, $"连接失败：{ex.Message}");
        }
    }

    public async Task<bool> DownloadAssetAsync(
        ModelDownloadItem item,
        string modelsRootDirectory,
        IProgress<DownloadProgressInfo>? progress = null,
        int maxRetries = 3,
        CancellationToken cancellationToken = default)
    {
        var targetPath = ResolveSafePath(modelsRootDirectory, item.RelativePath);
        var fileName = Path.GetFileName(targetPath);

        // 1. 若已有合法文件直接跳过网络
        if (File.Exists(targetPath) && await IsFileValidAsync(targetPath, item.ExpectedSizeBytes, item.ExpectedSha256, cancellationToken).ConfigureAwait(false))
        {
            var len = new FileInfo(targetPath).Length;
            progress?.Report(new DownloadProgressInfo(item.ComponentId, fileName, len, len, "已就绪（跳过下载）"));
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var partPath = targetPath + ".part";

        Exception? lastException = null;
        for (var attempt = 1; attempt <= Math.Max(1, maxRetries); attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var existingBytes = File.Exists(partPath) ? new FileInfo(partPath).Length : 0L;
                using var req = new HttpRequestMessage(HttpMethod.Get, item.Url);
                if (existingBytes > 0)
                {
                    req.Headers.Range = new RangeHeaderValue(existingBytes, null);
                }

                using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingBytes > 0)
                {
                    // 断点偏移失效，重置 .part 重新下载
                    TryDelete(partPath);
                    existingBytes = 0;
                    continue;
                }

                resp.EnsureSuccessStatusCode();

                var resuming = resp.StatusCode == HttpStatusCode.PartialContent && existingBytes > 0;
                var range = resp.Content.Headers.ContentRange;
                if (resp.StatusCode == HttpStatusCode.PartialContent &&
                    (range?.Unit != "bytes" || range.From != existingBytes || range.To is null || range.Length is null ||
                     (item.ExpectedSizeBytes.HasValue && range.Length != item.ExpectedSizeBytes)))
                {
                    TryDelete(partPath);
                    throw new InvalidDataException($"续传起点与本地文件不符：{fileName}");
                }
                var totalBytes = resp.StatusCode == HttpStatusCode.PartialContent ? range?.Length : resp.Content.Headers.ContentLength;

                var fileMode = resuming ? FileMode.Append : FileMode.Create;
                var received = resuming ? existingBytes : 0L;
                var reportedTotal = totalBytes ?? item.ExpectedSizeBytes;
                long lastProgressTick = 0;

                await using (var remote = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (var local = new FileStream(partPath, fileMode, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await remote.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await local.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        received += read;
                        var now = Environment.TickCount64;
                        if (lastProgressTick == 0
                            || now - lastProgressTick >= 65
                            || (reportedTotal.HasValue && received >= reportedTotal.Value))
                        {
                            lastProgressTick = now;
                            progress?.Report(new DownloadProgressInfo(item.ComponentId, fileName, received, reportedTotal, "下载中"));
                        }
                    }
                }

                // 2. 下载完成后校验大小与 SHA-256，校验失败绝不替换正式文件
                progress?.Report(new DownloadProgressInfo(item.ComponentId, fileName, received, reportedTotal, "校验中"));
                var actualLength = new FileInfo(partPath).Length;
                var written = actualLength - (resuming ? existingBytes : 0);
                if (actualLength < totalBytes || written < resp.Content.Headers.ContentLength)
                    throw new EndOfStreamException($"下载中断，将从 {actualLength} 字节处继续：{fileName}");
                if ((totalBytes.HasValue && actualLength != totalBytes.Value)
                    || (resp.Content.Headers.ContentLength is long responseBytes && written != responseBytes)
                    || !await IsFileValidAsync(partPath, item.ExpectedSizeBytes, item.ExpectedSha256, cancellationToken).ConfigureAwait(false))
                {
                    TryDelete(partPath);
                    throw new InvalidDataException($"文件校验失败（大小或 SHA-256 不匹配）：{fileName}");
                }

                File.Move(partPath, targetPath, overwrite: true);
                var finalLen = new FileInfo(targetPath).Length;
                progress?.Report(new DownloadProgressInfo(item.ComponentId, fileName, finalLen, finalLen, "下载并校验通过"));
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
                if (attempt >= maxRetries) break;
                await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new IOException($"下载失败（{item.RelativePath}）：{lastException?.Message}", lastException);
    }

    /// <summary>
    /// 安全解压 ZIP 压缩包（严格防 Zip-Slip 路径越界）。
    /// </summary>
    public static void ExtractZipSafely(string zipPath, string destinationDirectory)
    {
        var fullDest = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(fullDest);
        var normalizedRoot = fullDest.EndsWith(Path.DirectorySeparatorChar)
            ? fullDest
            : fullDest + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var destPath = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
            if (!destPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"检测到非法 ZIP 越界路径：{entry.FullName}");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destPath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                entry.ExtractToFile(destPath, overwrite: true);
            }
        }
    }

    private static string ResolveSafePath(string rootDir, string relativePath)
    {
        var fullRoot = Path.GetFullPath(rootDir);
        var normalizedRoot = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        var combined = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        if (!combined.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"模型路径越界：{relativePath}");
        return combined;
    }

    public static async Task<bool> IsFileValidAsync(
        string filePath,
        long? expectedSize,
        string? expectedSha256,
        CancellationToken cancellationToken = default)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists || info.Length == 0) return false;
        if (expectedSize.HasValue && info.Length != expectedSize.Value) return false;

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
            var hash = await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
            var actual = Convert.ToHexString(hash);
            if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        if (_ownsClient) _httpClient.Dispose();
    }
}
