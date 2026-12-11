using System.Numerics.Tensors;
using ASCliper.Core.Domain;

namespace ASCliper.Dsp.Audio;

public readonly record struct FrameLevel(float MaxChannelRms, float MaxPeak, bool ExtremeBand = false, StereoEnergy Stereo = default);

public sealed record PauseCheckReport(
    double LimitSeconds,
    double MaxDetectedSeconds,
    bool WithinLimit,
    double MeasurementWindowSeconds,
    IReadOnlyList<TimeInterval> OverLimitSpans);

/// <summary>
/// 多声道流式 20 ms 静音空窗计量器与分析帧电平计算器（对齐 pauses.py QuietMeter）。
/// 逐声道独立计算 RMS 与 Peak，避免双耳反相信号在混音后抵消误判为静音。
/// </summary>
public sealed class MultiChannelQuietMeter
{
    private readonly int _sampleRate;
    private readonly int _windowSamples;
    private readonly double _rmsThresholdLinear;
    private readonly double _peakThresholdLinear;
    private readonly double[] _channelEnergy;

    private double _peak;
    private int _count;
    private long _cursorSamples;
    private long? _quietStartSample;
    private double _longestQuietSeconds;
    private readonly List<TimeInterval> _spans = [];

    public MultiChannelQuietMeter(int sampleRate, int channels, double silenceThresholdDb)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));

        _sampleRate = sampleRate;
        _windowSamples = Math.Max(1, (int)Math.Round(sampleRate * 0.02));
        _rmsThresholdLinear = Math.Pow(10.0, silenceThresholdDb / 20.0);
        _peakThresholdLinear = _rmsThresholdLinear * Math.Pow(10.0, 3.0 / 20.0);
        _channelEnergy = new double[channels];
    }

    /// <summary>
    /// 喂入一块平面多声道浮点 PCM（planar: channels[ch][sample]）。
    /// </summary>
    public void AddPlanarBlock(IReadOnlyList<ReadOnlyMemory<float>> planarChannels)
    {
        if (planarChannels.Count != _channelEnergy.Length)
            throw new ArgumentException("声道数与计量器初始化不一致。", nameof(planarChannels));

        var blockLen = planarChannels[0].Length;
        var pos = 0;

        while (pos < blockLen)
        {
            var take = Math.Min(_windowSamples - _count, blockLen - pos);
            for (var ch = 0; ch < _channelEnergy.Length; ch++)
            {
                var slice = planarChannels[ch].Span.Slice(pos, take);
                _channelEnergy[ch] += TensorPrimitives.SumOfSquares(slice);
                var chPeak = MathF.Abs(TensorPrimitives.MaxMagnitude(slice));
                if (chPeak > _peak) _peak = chPeak;
            }

            _count += take;
            pos += take;
            if (_count == _windowSamples)
            {
                FinishWindow();
            }
        }
    }

    public PauseCheckReport Finish(double maxPauseLimitSeconds)
    {
        if (_count > 0) FinishWindow();
        if (_quietStartSample.HasValue) CloseQuietRun();

        var overLimit = _spans
            .Where(s => s.Duration > maxPauseLimitSeconds + 1e-6)
            .ToList();

        return new PauseCheckReport(
            LimitSeconds: maxPauseLimitSeconds,
            MaxDetectedSeconds: Math.Round(_longestQuietSeconds, 4),
            WithinLimit: _longestQuietSeconds <= maxPauseLimitSeconds + 1e-6,
            MeasurementWindowSeconds: _windowSamples / (double)_sampleRate,
            OverLimitSpans: overLimit);
    }

    private void FinishWindow()
    {
        var maxRms = 0d;
        var denom = Math.Max(_count, 1);
        for (var ch = 0; ch < _channelEnergy.Length; ch++)
        {
            var rms = Math.Sqrt(_channelEnergy[ch] / denom);
            if (rms > maxRms) maxRms = rms;
        }

        var isSilent = maxRms < _rmsThresholdLinear && _peak < _peakThresholdLinear;
        if (isSilent)
        {
            _quietStartSample ??= _cursorSamples;
        }
        else if (_quietStartSample.HasValue)
        {
            CloseQuietRun();
        }

        _cursorSamples += _count;
        _count = 0;
        Array.Clear(_channelEnergy);
        _peak = 0d;
    }

    private void CloseQuietRun()
    {
        var startSec = _quietStartSample!.Value / (double)_sampleRate;
        var endSec = _cursorSamples / (double)_sampleRate;
        var dur = endSec - startSec;
        if (dur > _longestQuietSeconds) _longestQuietSeconds = dur;
        if (dur >= 0.3) _spans.Add(new TimeInterval(startSec, endSec));
        _quietStartSample = null;
    }

    public static FrameLevel MeasureInterleavedFrame(ReadOnlySpan<float> samples, int channels, int bandSampleRate = 0)
    {
        var maxEnergy = 0f;
        var totalEnergy = 0f;
        var peak = 0f;
        var leftEnergy = 0f;
        for (var ch = 0; ch < channels; ch++)
        {
            var energy = 0f;
            for (var i = ch; i < samples.Length; i += channels)
            {
                energy += samples[i] * samples[i];
                peak = MathF.Max(peak, MathF.Abs(samples[i]));
            }
            maxEnergy = MathF.Max(maxEnergy, energy);
            totalEnergy += energy;
            if (ch == 0) leftEnergy = energy;
        }
        var extreme = false;
        if (bandSampleRate > 8000 && totalEnergy > 0 && samples.Length > channels)
        {
            // 一阶自相关是频谱能量加权的 cos(2πf/fs)。按声道错开一个采样点，
            // 不混合左右声道，避免双耳反相抵消。仅用于粗筛偏低/偏高的短段。
            var norm = totalEnergy - .5f * (TensorPrimitives.SumOfSquares(samples[..channels])
                + TensorPrimitives.SumOfSquares(samples[^channels..]));
            var lag = TensorPrimitives.Dot(samples[..^channels], samples[channels..]);
            extreme = norm > 0 && (lag >= norm * Math.Cos(2 * Math.PI * 180 / bandSampleRate)
                || lag <= norm * Math.Cos(2 * Math.PI * 4000 / bandSampleRate));
        }
        var count = samples.Length / channels;
        var stereo = channels == 2 ? new StereoEnergy(leftEnergy / count, (totalEnergy - leftEnergy) / count) : default;
        return new FrameLevel(MathF.Sqrt(maxEnergy / count), peak, extreme, stereo);
    }

    /// <summary>
    /// 计算单声道分析轨的等长帧电平网格，供静音识别与自然低能量切点吸附使用。
    /// </summary>
    public static FrameLevel[] ComputeMonoFrameLevels(ReadOnlySpan<float> pcm16k, int frameSamples = 320)
    {
        var count = pcm16k.Length / frameSamples;
        var levels = new FrameLevel[count];
        for (var i = 0; i < count; i++)
        {
            var slice = pcm16k.Slice(i * frameSamples, frameSamples);
            var rms = MathF.Sqrt(MathF.Max(0f, TensorPrimitives.SumOfSquares(slice) / frameSamples));
            var peak = MathF.Abs(TensorPrimitives.MaxMagnitude(slice));
            levels[i] = new FrameLevel(rms, peak);
        }

        return levels;
    }

    /// <summary>
    /// 从帧电平网格提取连续静音区间（不做形态学闭合，保留短暂有效声音的打断）。
    /// </summary>
    public static List<TimeInterval> DetectQuietIntervals(ReadOnlySpan<FrameLevel> levels, double frameSeconds, double silenceThresholdDb)
    {
        var rmsLimit = MathF.Pow(10f, (float)(silenceThresholdDb / 20.0));
        var peakLimit = rmsLimit * MathF.Pow(10f, 3f / 20f);
        var spans = new List<TimeInterval>();

        var runStart = -1;
        for (var i = 0; i < levels.Length; i++)
        {
            var silent = levels[i].MaxChannelRms < rmsLimit && levels[i].MaxPeak < peakLimit;
            if (silent)
            {
                if (runStart < 0) runStart = i;
            }
            else if (runStart >= 0)
            {
                spans.Add(new TimeInterval(runStart * frameSeconds, i * frameSeconds));
                runStart = -1;
            }
        }

        if (runStart >= 0)
        {
            spans.Add(new TimeInterval(runStart * frameSeconds, levels.Length * frameSeconds));
        }

        return spans;
    }
}
