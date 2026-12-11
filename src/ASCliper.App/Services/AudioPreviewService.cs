using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace ASCliper.App.Services;

public interface IAudioPreviewService : IDisposable
{
    string? ActiveSegmentId { get; }
    bool IsPlaying { get; }
    event Action<string?, bool>? PlaybackStateChanged;

    Task PlaySegmentAsync(
        string inputMediaPath,
        string segmentId,
        double startSeconds,
        double endSeconds,
        string? ffmpegPath = null,
        CancellationToken cancellationToken = default);

    void Stop();
}

/// <summary>
/// 纯 C# 原生分段试听引擎：
/// 通过 FFmpeg 快速定位提取临时 PCM WAV 切片，调用 Windows 原生 winmm MCI 播放（零额外依赖，支持全部音视频容器）。
/// </summary>
public sealed class WindowsSegmentAudioPreviewService : IAudioPreviewService
{
    private const string MciAlias = "ascliper_seg_preview";
    private const double MaxPreviewSeconds = 30.0;

    private readonly Lock _sync = new();
    private readonly Func<string, string, double, double, string, CancellationToken, Task> _extract;
    private readonly Lazy<DedicatedMciThread> _mciThread = new(() => new DedicatedMciThread());
    private static volatile string? _cachedDefaultFfmpegPath;

    public WindowsSegmentAudioPreviewService() : this(ExtractPreviewSliceAsync) { }

    internal WindowsSegmentAudioPreviewService(Func<string, string, double, double, string, CancellationToken, Task> extract) =>
        _extract = extract;

    private CancellationTokenSource? _playCts;
    private string? _currentTempWav;
    private string? _activeSegmentId;
    private bool _isPlaying;

    public string? ActiveSegmentId => _activeSegmentId;
    public bool IsPlaying => _isPlaying;
    public event Action<string?, bool>? PlaybackStateChanged;

    [DllImport("winmm.dll", EntryPoint = "mciSendStringW", CharSet = CharSet.Unicode)]
    private static extern int MciSendString(string command, StringBuilder? returnString, int returnLength, nint callbackHandle);

    public async Task PlaySegmentAsync(
        string inputMediaPath,
        string segmentId,
        double startSeconds,
        double endSeconds,
        string? ffmpegPath = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(inputMediaPath))
            throw new FileNotFoundException("试听失败：源音视频文件不存在。", inputMediaPath);

        var duration = Math.Clamp(endSeconds - startSeconds, 0.2, MaxPreviewSeconds);
        var tempWav = Path.Combine(Path.GetTempPath(), $"ascliper-preview-{Guid.NewGuid():N}.wav");
        CancellationTokenSource owner;
        CancellationToken token;
        lock (_sync)
        {
            var toggleOff = _isPlaying && _activeSegmentId == segmentId;
            StopLocked();
            if (toggleOff) return;
            owner = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            token = owner.Token;
            _playCts = owner;
            _currentTempWav = tempWav;
            _activeSegmentId = segmentId;
        }

        try
        {
            var resolvedFfmpeg = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                if (!File.Exists(inputMediaPath))
                    throw new FileNotFoundException("试听失败：源音视频文件不存在。", inputMediaPath);
                return ResolveFfmpegPath(ffmpegPath);
            }, token).ConfigureAwait(false);

            await _extract(resolvedFfmpeg, inputMediaPath, Math.Max(0, startSeconds), duration, tempWav, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("当前内置分段试听播放器仅支持 Windows 平台。");

            // 所有 winmm MCI 命令在专用后台单线程顺序执行，既不阻塞 UI 又严格满足 MCI 线程亲和性
            var started = await _mciThread.Value.InvokeAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    if (_playCts != owner || token.IsCancellationRequested)
                        return false;
                }

                CloseMciQuietly();
                var openErr = MciSendString($"open \"{tempWav}\" type waveaudio alias {MciAlias}", null, 0, 0);
                if (openErr != 0)
                    throw new InvalidOperationException($"无法打开音频设备进行试听（MCI 错误码 {openErr}）。");

                var playErr = MciSendString($"play {MciAlias}", null, 0, 0);
                if (playErr != 0)
                {
                    CloseMciQuietly();
                    throw new InvalidOperationException($"音频试听启动失败（MCI 错误码 {playErr}）。");
                }

                lock (_sync)
                {
                    if (_playCts != owner || token.IsCancellationRequested)
                    {
                        CloseMciQuietly();
                        return false;
                    }

                    SetPlaybackState(segmentId, true);
                    _ = MonitorAutoStopAsync(owner, duration, token);
                    return true;
                }
            }).ConfigureAwait(false);

            if (!started)
            {
                _mciThread.Value.Post(() => TryDeleteFile(tempWav));
            }
        }
        catch
        {
            lock (_sync)
            {
                if (_playCts == owner) StopLocked();
            }
            // 取消中的提取进程可能尚未释放句柄，交由后台线程延迟清理临时文件
            QueueDeleteFile(tempWav);
            throw;
        }
    }

    public void Stop()
    {
        lock (_sync) StopLocked();
    }

    private void StopLocked()
    {
        var owner = _playCts;
        if (owner is null) return;
        _playCts = null;
        owner.Cancel();
        owner.Dispose();
        var wasPlaying = _isPlaying;
        var wavToDelete = _currentTempWav;
        _currentTempWav = null;
        SetPlaybackState(null, false);

        if (wasPlaying && _mciThread.IsValueCreated)
        {
            _mciThread.Value.Post(() =>
            {
                CloseMciQuietly();
                TryDeleteFile(wavToDelete);
            });
        }
        else if (!string.IsNullOrWhiteSpace(wavToDelete))
        {
            QueueDeleteFile(wavToDelete);
        }
    }

    private void QueueDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (_mciThread.IsValueCreated)
            _mciThread.Value.Post(() => TryDeleteFile(path));
        else
            _ = Task.Run(() => TryDeleteFile(path));
    }

    private async Task MonitorAutoStopAsync(CancellationTokenSource owner, double durationSeconds, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(durationSeconds + 0.35), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        lock (_sync)
        {
            if (_playCts == owner) StopLocked();
        }
    }

    private void SetPlaybackState(string? segmentId, bool playing)
    {
        _activeSegmentId = segmentId;
        _isPlaying = playing;
        PlaybackStateChanged?.Invoke(segmentId, playing);
    }

    private static void CloseMciQuietly()
    {
        try { _ = MciSendString($"stop {MciAlias}", null, 0, 0); } catch { }
        try { _ = MciSendString($"close {MciAlias}", null, 0, 0); } catch { }
    }

    private static async Task ExtractPreviewSliceAsync(
        string ffmpegExe,
        string inputPath,
        double startSeconds,
        double durationSeconds,
        string outputWavPath,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegExe,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-ss");
        var audioStartUs = await ASCliper.Media.FfmpegCliMediaEngine.ReadAudioStartMicrosecondsAsync(ffmpegExe, inputPath, ct);
        psi.ArgumentList.Add((startSeconds + audioStartUs / 1e6).ToString("0.######", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(inputPath);
        psi.ArgumentList.Add("-t");
        psi.ArgumentList.Add(durationSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a:0");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("2");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add("44100");
        psi.ArgumentList.Add("-c:a");
        psi.ArgumentList.Add("pcm_s16le");
        psi.ArgumentList.Add(outputWavPath);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 FFmpeg 提取试听片段。");
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await proc.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }

        var stderr = await stderrTask.ConfigureAwait(false);
        if (proc.ExitCode != 0 || !File.Exists(outputWavPath))
            throw new InvalidOperationException($"提取试听片段失败：{stderr.Trim()}");
    }

    public static void InvalidateCachedFfmpegPath() => _cachedDefaultFfmpegPath = null;

    public static string ResolveFfmpegPath(string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            var cached = _cachedDefaultFfmpegPath;
            if (!string.IsNullOrWhiteSpace(cached) && File.Exists(cached))
                return cached;
        }

        var exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var candidates = new List<string?>
        {
            configuredPath,
            Environment.GetEnvironmentVariable("ASCLIPER_FFMPEG_PATH"),
            Path.Combine(AppContext.BaseDirectory, "runtimes", "ffmpeg", exeName),
            Path.Combine(AppContext.BaseDirectory, "runtimes", "tools", exeName),
            Path.Combine(AppContext.BaseDirectory, exeName)
        };

        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(c))
            {
                var full = Path.GetFullPath(c);
                if (string.IsNullOrWhiteSpace(configuredPath))
                    _cachedDefaultFfmpegPath = full;
                return full;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var probe = Path.Combine(dir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
            if (File.Exists(probe))
            {
                if (string.IsNullOrWhiteSpace(configuredPath))
                    _cachedDefaultFfmpegPath = probe;
                return probe;
            }
        }

        throw new FileNotFoundException("未找到 ffmpeg.exe，无法提取分段试听音频。");
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        Stop();
        if (_mciThread.IsValueCreated)
        {
            _mciThread.Value.Dispose();
        }
    }

    private sealed class DedicatedMciThread : IDisposable
    {
        private readonly BlockingCollection<Action> _queue = new();
        private readonly Thread _thread;
        private volatile bool _disposed;

        public DedicatedMciThread()
        {
            _thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = "ASCliper-MCI"
            };
            _thread.Start();
        }

        public void Post(Action work)
        {
            if (_disposed) return;
            try { _queue.Add(work); } catch (InvalidOperationException) { }
        }

        public Task<T> InvokeAsync<T>(Func<T> work)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_disposed)
            {
                tcs.SetCanceled();
                return tcs.Task;
            }

            try
            {
                _queue.Add(() =>
                {
                    try { tcs.SetResult(work()); }
                    catch (OperationCanceledException oce) { tcs.SetCanceled(oce.CancellationToken); }
                    catch (Exception ex) { tcs.SetException(ex); }
                });
            }
            catch (InvalidOperationException)
            {
                tcs.SetCanceled();
            }

            return tcs.Task;
        }

        private void RunLoop()
        {
            foreach (var action in _queue.GetConsumingEnumerable())
            {
                try { action(); } catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _queue.CompleteAdding();
        }
    }
}

public sealed class NoOpAudioPreviewService : IAudioPreviewService
{
    public string? ActiveSegmentId { get; private set; }
    public bool IsPlaying { get; private set; }
    public event Action<string?, bool>? PlaybackStateChanged;

    public Task PlaySegmentAsync(
        string inputMediaPath,
        string segmentId,
        double startSeconds,
        double endSeconds,
        string? ffmpegPath = null,
        CancellationToken cancellationToken = default)
    {
        if (IsPlaying && ActiveSegmentId == segmentId)
        {
            Stop();
            return Task.CompletedTask;
        }

        ActiveSegmentId = segmentId;
        IsPlaying = true;
        PlaybackStateChanged?.Invoke(segmentId, true);
        return Task.CompletedTask;
    }

    public void Stop()
    {
        ActiveSegmentId = null;
        IsPlaying = false;
        PlaybackStateChanged?.Invoke(null, false);
    }

    public void Dispose() => Stop();
}
