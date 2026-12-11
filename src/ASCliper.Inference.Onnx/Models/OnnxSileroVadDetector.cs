using System.Diagnostics;
using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Inference.Abstractions;
using ASCliper.Inference.Onnx.Runtime;
using Microsoft.ML.OnnxRuntime;

namespace ASCliper.Inference.Onnx.Models;

/// <summary>
/// 基于 ONNX Runtime 的 Silero VAD (16 kHz / 512 样本步长，单线程零分配高吞吐推理)。
/// </summary>
public sealed class OnnxSileroVadDetector : IVadDetector
{
    private const int SampleRate = 16000;
    private const int WindowSize = 512;
    private const int ContextSize = 64;

    private readonly string _modelPath;
    private InferenceSession? _session;

    private readonly ExecutionBackendPreference _device;

    public OnnxSileroVadDetector(string modelPath, ExecutionBackendPreference device = ExecutionBackendPreference.Cpu)
    {
        _modelPath = modelPath;
        _device = device;
    }

    private InferenceSession EnsureSession()
    {
        if (_session is not null) return _session;
        if (!File.Exists(_modelPath))
            throw new FileNotFoundException($"Silero VAD 模型尚未安装：{_modelPath}", _modelPath);

        // Silero VAD 单步仅 512 样本，单线程顺序执行可避免几十万次跨线程池同步开销（长音频提速 3x~5x）
        using var opts = OnnxRuntimeBootstrapper.CreateSessionOptions(_device, forceCpu: true, intraOpThreads: 1);
        opts.InterOpNumThreads = 1;
        opts.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
        _session = new InferenceSession(_modelPath, opts);
        return _session;
    }

    public Task<IReadOnlyList<TimeInterval>> DetectSpeechAsync(
        ReadOnlyMemory<float> pcm16k,
        VadOptions options,
        CancellationToken cancellationToken) =>
        DetectSpeechAsync(pcm16k, options, progress: null, cancellationToken);

    public Task<IReadOnlyList<TimeInterval>> DetectSpeechAsync(
        ReadOnlyMemory<float> pcm16k,
        VadOptions options,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken cancellationToken)
    {
        var session = EnsureSession();
        var samples = pcm16k.Span;
        var totalChunks = (samples.Length + WindowSize - 1) / WindowSize;
        if (totalChunks == 0)
            return Task.FromResult<IReadOnlyList<TimeInterval>>([]);

        var probs = new List<float>(totalChunks);

        // 预分配并复用输入 OrtValue 与直接 Span 读取，避免长视频 60 万+ 次迭代产生海量托管堆分配
        var chunkBuffer = new float[ContextSize + WindowSize];
        var state = new float[2 * 1 * 128];
        var srBuffer = new long[] { SampleRate };

        using var runOptions = new RunOptions();
        using var inputOrt = OrtValue.CreateTensorValueFromMemory(chunkBuffer, [1L, chunkBuffer.Length]);
        using var stateOrt = OrtValue.CreateTensorValueFromMemory(state, [2L, 1L, 128L]);
        using var srOrt = OrtValue.CreateTensorValueFromMemory(srBuffer, []);

        string[] inputNames = ["input", "state", "sr"];
        OrtValue[] inputValues = [inputOrt, stateOrt, srOrt];

        var sessionOutNames = session.OutputNames;
        var hasStateOutput = sessionOutNames.Count > 1;
        string[] outputNames = hasStateOutput
            ? [sessionOutNames[0], sessionOutNames[1]]
            : [sessionOutNames[0]];

        var sw = Stopwatch.StartNew();
        long lastReportMs = -1000;
        var chunkIdx = 0;

        for (var offset = 0; offset < samples.Length; offset += WindowSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var take = Math.Min(WindowSize, samples.Length - offset);
            if (offset > 0)
                samples.Slice(offset - ContextSize, ContextSize).CopyTo(chunkBuffer);
            samples.Slice(offset, take).CopyTo(chunkBuffer.AsSpan(ContextSize));
            if (take < WindowSize)
            {
                chunkBuffer.AsSpan(ContextSize + take).Clear();
            }

            using var results = session.Run(runOptions, inputNames, inputValues, outputNames);
            probs.Add(results[0].GetTensorDataAsSpan<float>()[0]);

            if (hasStateOutput)
            {
                results[1].GetTensorDataAsSpan<float>().CopyTo(state);
            }

            chunkIdx++;
            if (progress is not null && (chunkIdx == totalChunks || (chunkIdx & 255) == 0))
            {
                var nowMs = sw.ElapsedMilliseconds;
                if (chunkIdx == totalChunks || nowMs - lastReportMs >= 250)
                {
                    lastReportMs = nowMs;
                    progress.Report((chunkIdx, totalChunks));
                }
            }
        }

        var intervals = DecodeSpeechIntervals(probs, samples.Length / (double)SampleRate, options);
        return Task.FromResult<IReadOnlyList<TimeInterval>>(intervals);
    }

    private static List<TimeInterval> DecodeSpeechIntervals(IReadOnlyList<float> probs, double totalDuration, VadOptions opt)
    {
        var frameSec = WindowSize / (double)SampleRate;
        var minSpeechSec = opt.MinSpeechDurationMs / 1000.0;
        var minSilenceSec = opt.MinSilenceDurationMs / 1000.0;
        var padSec = opt.SpeechPadMs / 1000.0;
        var negThreshold = Math.Max(0.01f, opt.Threshold - 0.15f);

        var raw = new List<TimeInterval>();
        var triggered = false;
        var speechStart = 0d;
        double? tempEnd = null;

        for (var i = 0; i < probs.Count; i++)
        {
            var p = probs[i];
            var t = i * frameSec;

            if (p >= opt.Threshold)
            {
                tempEnd = null;
                if (!triggered)
                {
                    triggered = true;
                    speechStart = t;
                }
            }
            else if (triggered && p < negThreshold)
            {
                tempEnd ??= t;
                if (t - tempEnd.Value >= minSilenceSec)
                {
                    if (tempEnd.Value - speechStart >= minSpeechSec)
                    {
                        raw.Add(new TimeInterval(
                            Math.Max(0, speechStart - padSec),
                            Math.Min(totalDuration, tempEnd.Value + padSec)));
                    }

                    triggered = false;
                    tempEnd = null;
                }
            }
        }

        if (triggered && totalDuration - speechStart >= minSpeechSec)
        {
            raw.Add(new TimeInterval(Math.Max(0, speechStart - padSec), totalDuration));
        }

        // 按最大语段时长 (28s) 切分
        var bounded = new List<TimeInterval>();
        foreach (var item in IntervalMath.Merge(raw))
        {
            var cur = item.Start;
            while (cur < item.End)
            {
                var next = Math.Min(item.End, cur + opt.MaxSpeechDurationSeconds);
                bounded.Add(new TimeInterval(cur, next));
                cur = next;
            }
        }

        return bounded;
    }

    public ValueTask DisposeAsync()
    {
        _session?.Dispose();
        _session = null;
        return ValueTask.CompletedTask;
    }
}
