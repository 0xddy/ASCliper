using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ASCliper.App.Services;

internal sealed record ProgramRelease(string Tag, Version Version, long AssetId, long Size, string Sha256);

internal sealed class ReleaseUpdateClient
{
    private const string Api = "https://api.github.com/repos/0xddy/ASCliper/releases";
    private const string AssetName = "ASCliper-full-win-x64-native.zip";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(30) };
    private static string CredentialFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ASCliper", "release-token.dat");

    public static void SaveToken(string token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        Directory.CreateDirectory(Path.GetDirectoryName(CredentialFile)!);
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(token.Trim()), null, DataProtectionScope.CurrentUser);
        var temp = CredentialFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temp, encrypted);
        File.Move(temp, CredentialFile, true);
    }

    public static void ForgetToken() { if (File.Exists(CredentialFile)) File.Delete(CredentialFile); }

    private static string? Token()
    {
        if (OperatingSystem.IsWindows() && File.Exists(CredentialFile))
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(CredentialFile), null, DataProtectionScope.CurrentUser));
        return Environment.GetEnvironmentVariable("ASCLIPER_GITHUB_TOKEN");
    }

    private static async Task<HttpResponseMessage> GetAsync(string url, string accept, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("ASCliper-Updater/1");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        if (Token() is { Length: > 0 } token) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;
        var status = response.StatusCode;
        response.Dispose();
        if (status is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new IOException($"GitHub 返回 {(int)status}，请检查令牌是否有此仓库的 Contents 读取权限。");
        throw new IOException($"GitHub 返回 HTTP {(int)status}。");
    }

    public static Version ParseTag(string tag) =>
        tag.StartsWith("full-", StringComparison.Ordinal) && Version.TryParse(tag[5..], out var v) && v.Build < 0
            ? v : throw new InvalidDataException("无法识别发布版本。");

    public static async Task<ProgramRelease> LatestAsync(CancellationToken ct)
    {
        using var response = await GetAsync(Api + "/latest", "application/vnd.github+json", ct).ConfigureAwait(false);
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

    public static async Task DownloadAsync(ProgramRelease release, string file, IProgress<int> progress, CancellationToken ct)
    {
        using var response = await GetAsync($"{Api}/assets/{release.AssetId}", "application/octet-stream", ct).ConfigureAwait(false);
        using var input = await response.Content.ReadAsStreamAsync(ct);
        using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[131072];
        int last = -1, read;
        long total = 0;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > release.Size) throw new InvalidDataException("下载超过发布包标注的大小。");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            var percent = (int)(100 * total / release.Size);
            if (last != percent) { progress.Report(percent); last = percent; }
        }
        if (total != release.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新包校验失败，请重试。");
    }
}
