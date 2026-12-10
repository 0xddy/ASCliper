using System.Numerics.Tensors;

namespace ASCliper.Dsp.Audio;

public readonly record struct FadeRamp(long StartSample, long EndSample, bool FadeIn);

/// <summary>
/// 硬件 SIMD (TensorPrimitives) 加速的多声道电平度量与采样级淡入淡出包络处理。
/// </summary>
public static class AudioEnvelopeAndMetrics
{
    public const double MinFloorDbfs = -120.0;

    /// <summary>
    /// 计算单声道 PCM 块的 RMS 与 Peak（dBFS）。
    /// 多声道静音检测应逐声道取最大值，避免双耳反相混合抵消。
    /// </summary>
    public static (double RmsDbfs, double PeakDbfs) MeasureChannelLevels(ReadOnlySpan<float> channelSamples)
    {
        if (channelSamples.IsEmpty)
        {
            return (MinFloorDbfs, MinFloorDbfs);
        }

        var sumSq = TensorPrimitives.SumOfSquares(channelSamples);
        var rms = Math.Sqrt(Math.Max(0.0, sumSq / channelSamples.Length));
        var peak = MathF.Abs(TensorPrimitives.MaxMagnitude(channelSamples));

        return (LinearToDbfs(rms), LinearToDbfs(peak));
    }

    public static double LinearToDbfs(double amplitude) =>
        amplitude <= 1e-6 ? MinFloorDbfs : Math.Max(MinFloorDbfs, 20.0 * Math.Log10(amplitude));

    /// <summary>
    /// 生成首尾淡化采样斜坡（每侧最多占首/尾片段时长的 1/4）。
    /// </summary>
    public static List<FadeRamp> BuildEdgeRamps(
        IReadOnlyList<(double OutputStart, double OutputEnd)> segments,
        int sampleRate,
        double requestedEdgeSeconds,
        double totalDurationSeconds)
    {
        if (segments.Count == 0 || requestedEdgeSeconds <= 0)
        {
            return [];
        }

        var totalSamples = (long)Math.Round(totalDurationSeconds * sampleRate);
        var first = segments[0];
        var last = segments[^1];

        var inLen = Math.Max(1L, (long)Math.Round(Math.Min(requestedEdgeSeconds, (first.OutputEnd - first.OutputStart) / 4.0) * sampleRate));
        var outLen = Math.Max(1L, (long)Math.Round(Math.Min(requestedEdgeSeconds, (last.OutputEnd - last.OutputStart) / 4.0) * sampleRate));

        return
        [
            new FadeRamp(0, Math.Min(totalSamples, inLen), FadeIn: true),
            new FadeRamp(Math.Max(0, totalSamples - outLen), totalSamples, FadeIn: false)
        ];
    }

    /// <summary>
    /// 对采样块施加线性增益包络（首尾 0 点精确归零，与 audio_fades.py 一致）。
    /// </summary>
    public static void ApplyRampsInPlace(Span<float> channelBlock, long blockStartSample, IReadOnlyList<FadeRamp> ramps)
    {
        var blockEnd = blockStartSample + channelBlock.Length;
        foreach (var ramp in ramps)
        {
            if (ramp.EndSample <= blockStartSample || ramp.StartSample >= blockEnd)
            {
                continue;
            }

            var lo = Math.Max(blockStartSample, ramp.StartSample);
            var hi = Math.Min(blockEnd, ramp.EndSample);
            var spanLen = Math.Max(1L, ramp.EndSample - ramp.StartSample - 1L);

            for (var s = lo; s < hi; s++)
            {
                var progress = (double)(s - ramp.StartSample) / spanLen;
                var gain = (float)(ramp.FadeIn ? progress : 1.0 - progress);
                channelBlock[(int)(s - blockStartSample)] *= Math.Clamp(gain, 0f, 1f);
            }
        }
    }
}
