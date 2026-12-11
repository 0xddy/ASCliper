using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ASCliper.Inference.Download;

namespace ASCliper.App.Services;

internal sealed record ProgramRelease(string Tag, Version Version, long AssetId, long Size, string Sha256);

internal sealed class ReleaseUpdateClient
{
    private const string Api = "https://api.github.com/repos/0xddy/ASCliper/releases";
    private const string AssetName = "ASCliper-full-win-x64-native.zip";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(30) };
    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string url, string accept, CancellationToken ct, long offset = 0)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("ASCliper-Updater/1");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);

        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;
        var status = response.StatusCode;
        response.Dispose();
        if (status is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new IOException($"GitHub 暂时无法提供更新（HTTP {(int)status}），请稍后重试。");
        throw new IOException($"GitHub 返回 HTTP {(int)status}。");
    }

    public static Version ParseTag(string tag) =>
        tag.StartsWith("full-", StringComparison.Ordinal) && Version.TryParse(tag[5..], out var v) && v.Build < 0
            ? v : throw new InvalidDataException("无法识别发布版本。");

    public static async Task<ProgramRelease> LatestAsync(CancellationToken ct)
    {
        using var response = await GetAsync(Client, Api + "/latest", "application/vnd.github+json", ct).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = json.RootElement;
        var tag = root.GetProperty("tag_name").GetString()!;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != AssetName) continue;
            var digest = asset.GetProperty("digest").GetString() ?? "";
            var size = asset.GetProperty("size").GetInt64();
            if (!digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 71 ||
                !digest[7..].All(char.IsAsciiHexDigit) || size is <= 0 or >= int.MaxValue)
                throw new InvalidDataException("发布包的大小或 SHA-256 无效。");
            return new(tag, ParseTag(tag), asset.GetProperty("id").GetInt64(), size, digest[7..]);
        }
        throw new InvalidDataException("当前 Release 没有可用于升级的 Windows 程序 ZIP。");
    }

    public static async Task DownloadAsync(ProgramRelease release, string file, IProgress<int> progress, CancellationToken ct, HttpClient? client = null)
    {
        await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await CopyAssetAsync(client ?? Client, release, output, progress, ct).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex) when (attempt < 4 && ex is (IOException or HttpRequestException) && !ct.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt), ct).ConfigureAwait(false);
                }
            }
        }
        if (!await ModelDownloadManager.IsFileValidAsync(file, release.Size, release.Sha256, ct).ConfigureAwait(false))
            throw new InvalidDataException("更新包校验失败，请重试。");
    }

    private static async Task CopyAssetAsync(HttpClient client, ProgramRelease release, Stream output, IProgress<int> progress, CancellationToken ct)
    {
        var offset = output.Position;
        using var response = await GetAsync(client, $"{Api}/assets/{release.AssetId}", "application/octet-stream", ct, offset).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (range?.Unit != "bytes" || range.From != offset || range.Length != release.Size)
                throw new InvalidDataException("服务器返回的续传范围与更新包不符。");
        }
        else if (offset > 0)
        {
            // A server may ignore Range and return the complete ZIP.
            output.SetLength(0);
            output.Position = 0;
        }
        if (response.Content.Headers.ContentLength > release.Size - output.Position)
            throw new InvalidDataException("下载超过发布包标注的大小。");
        using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[131072];
        int last = -1, read;
        while (output.Position < release.Size && (read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (output.Position + read > release.Size) throw new InvalidDataException("下载超过发布包标注的大小。");
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            var percent = (int)(100 * output.Position / release.Size);
            if (last != percent) { progress.Report(percent); last = percent; }
        }
        if (output.Position < release.Size) throw new EndOfStreamException("更新包下载中断。");
    }
}
