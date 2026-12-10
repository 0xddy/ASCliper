using System.Numerics;
using ASCliper.Dsp.Fft;

namespace ASCliper.Dsp.Analysis;

public readonly record struct SpectralBlock(
    float RmsDbfs,
    float HighBandFractionDb,
    float SpectralCentroidHz);

public sealed record TransitionCandidate(
    double Start,
    double End,
    double HighBandDropDb,
    double CentroidBeforeHz,
    double CentroidInsideHz);

/// <summary>
/// 0.25 秒块频谱质心与高频能量占比分析器（1:1 对齐参考项目 transitions.py）。
/// 仅用于召回相对音色突然变闷并恢复的候选位置，不单独据此删除低频 ASMR。
/// </summary>
public static class SpectralTransitionAnalyzer
{
    public const int SampleRate = 16000;
    public const double StepSeconds = 0.25;
    public const int BlockSamples = 4000; // 16000 * 0.25
    public const int FftSize = 4096;

    private static readonly double[] HanningWindow = BuildHanningWindow(BlockSamples);
    private static readonly double[] Frequencies = BuildRfftFrequencies(FftSize, SampleRate);

    /// <summary>
    /// 并行计算整段 16kHz 音频的 0.25 秒频谱轨迹（低内存、增益无关）。
    /// </summary>
    public static SpectralBlock[] ComputeTrace(ReadOnlyMemory<float> pcm16k)
    {
        var count = pcm16k.Length / BlockSamples;
        if (count == 0) return [];

        var trace = new SpectralBlock[count];
        var numBins = FftSize / 2 + 1;

        var audibleStart = 0;
        var audibleEnd = 0;
        var highStart = 0;
        var highEnd = 0;
        for (var k = 0; k < numBins; k++)
        {
            var f = Frequencies[k];
            if (f >= 80.0 && audibleStart == 0) audibleStart = k;
            if (f <= 7600.0) audibleEnd = k + 1;
            if (f >= 2000.0 && highStart == 0) highStart = k;
            if (f <= 7600.0) highEnd = k + 1;
        }

        Parallel.For(0, count, () => (new double[BlockSamples], new Complex[FftSize]), (blockIdx, _, local) =>
        {
            var (frame, spectrum) = local;
            var src = pcm16k.Span.Slice(blockIdx * BlockSamples, BlockSamples);

            var mean = 0d;
            for (var i = 0; i < BlockSamples; i++)
            {
                var v = (double)src[i];
                frame[i] = v;
                mean += v;
            }

            mean /= BlockSamples;
            var sqSum = 0d;
            for (var i = 0; i < BlockSamples; i++)
            {
                var centered = frame[i] - mean;
                sqSum += centered * centered;
                frame[i] = centered * HanningWindow[i];
            }

            var rms = Math.Sqrt(sqSum / BlockSamples);
            Radix2Fft.RealForwardInPlace(frame, spectrum);

            var totalPower = 0d;
            var weightedFreq = 0d;
            for (var k = audibleStart; k < audibleEnd; k++)
            {
                var p = spectrum[k].Real * spectrum[k].Real + spectrum[k].Imaginary * spectrum[k].Imaginary;
                totalPower += p;
                weightedFreq += p * Frequencies[k];
            }

            var highPower = 0d;
            for (var k = highStart; k < highEnd; k++)
            {
                highPower += spectrum[k].Real * spectrum[k].Real + spectrum[k].Imaginary * spectrum[k].Imaginary;
            }

            var denom = Math.Max(totalPower, 1e-20);
            var centroid = weightedFreq / denom;
            var highFraction = highPower / denom;

            trace[blockIdx] = new SpectralBlock(
                RmsDbfs: (float)(20.0 * Math.Log10(Math.Max(rms, 1e-10))),
                HighBandFractionDb: (float)(10.0 * Math.Log10(Math.Max(highFraction, 1e-10))),
                SpectralCentroidHz: (float)centroid);

            return local;
        }, _ => { });

        return trace;
    }

    /// <summary>
    /// 从频谱轨迹中寻找相对前文突然变闷（高频降 >= 7 dB 且质心 <= 60%）并在 1.25–20 秒内恢复的候选。
    /// </summary>
    public static List<TransitionCandidate> FindCandidates(ReadOnlySpan<SpectralBlock> trace)
    {
        var result = new List<TransitionCandidate>();
        var maxMiddleBlocks = (int)Math.Round(20.0 / StepSeconds);
        var i = 8;

        while (i + 8 < trace.Length)
        {
            var beforeRms = Median(trace.Slice(i - 8, 8), b => b.RmsDbfs);
            var beforeHigh = Median(trace.Slice(i - 8, 8), b => b.HighBandFractionDb);
            var beforeCentroid = Median(trace.Slice(i - 8, 8), b => b.SpectralCentroidHz);

            var onset0 = trace[i];
            var onset1 = trace[i + 1];

            var onsetValid = beforeRms > -60.0
                             && beforeCentroid >= 900.0
                             && onset0.RmsDbfs > -68.0 && onset1.RmsDbfs > -68.0
                             && onset0.HighBandFractionDb <= beforeHigh - 7.0
                             && onset1.HighBandFractionDb <= beforeHigh - 7.0
                             && onset0.SpectralCentroidHz <= beforeCentroid * 0.60
                             && onset1.SpectralCentroidHz <= beforeCentroid * 0.60;

            if (!onsetValid)
            {
                i++;
                continue;
            }

            var limit = Math.Min(trace.Length - 8, i + maxMiddleBlocks + 2);
            var end = i + 2;
            while (end < limit)
            {
                var blockHigh = 0.5 * (trace[end].HighBandFractionDb + trace[end + 1].HighBandFractionDb);
                var blockCentroid = 0.5 * (trace[end].SpectralCentroidHz + trace[end + 1].SpectralCentroidHz);
                if (blockHigh > beforeHigh - 4.0 && blockCentroid > beforeCentroid * 0.72)
                {
                    break;
                }

                end++;
            }

            var spanLen = end - i;
            if (end == limit || spanLen < 5 || spanLen > maxMiddleBlocks)
            {
                i++;
                continue;
            }

            var middle = trace.Slice(i, spanLen);
            var dullCount = 0;
            for (var m = 0; m < middle.Length; m++)
            {
                if (middle[m].HighBandFractionDb <= beforeHigh - 6.0
                    && middle[m].SpectralCentroidHz <= beforeCentroid * 0.65)
                {
                    dullCount++;
                }
            }

            if ((double)dullCount / middle.Length < 0.8)
            {
                i++;
                continue;
            }

            var middleHigh = Median(middle, b => b.HighBandFractionDb);
            var middleCentroid = Median(middle, b => b.SpectralCentroidHz);

            result.Add(new TransitionCandidate(
                Start: i * StepSeconds,
                End: end * StepSeconds,
                HighBandDropDb: beforeHigh - middleHigh,
                CentroidBeforeHz: beforeCentroid,
                CentroidInsideHz: middleCentroid));

            i = end;
        }

        return result;
    }

    private static double Median(ReadOnlySpan<SpectralBlock> slice, Func<SpectralBlock, float> selector)
    {
        var values = new double[slice.Length];
        for (var i = 0; i < slice.Length; i++) values[i] = selector(slice[i]);
        Array.Sort(values);
        var mid = values.Length / 2;
        return values.Length % 2 == 1 ? values[mid] : 0.5 * (values[mid - 1] + values[mid]);
    }

    private static double[] BuildHanningWindow(int size)
    {
        var w = new double[size];
        for (var i = 0; i < size; i++)
        {
            w[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (size - 1));
        }

        return w;
    }

    private static double[] BuildRfftFrequencies(int fftSize, int sampleRate)
    {
        var bins = fftSize / 2 + 1;
        var f = new double[bins];
        var step = (double)sampleRate / fftSize;
        for (var k = 0; k < bins; k++) f[k] = k * step;
        return f;
    }
}
