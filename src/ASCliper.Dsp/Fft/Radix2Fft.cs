using System.Numerics;

namespace ASCliper.Dsp.Fft;

/// <summary>
/// 纯托管 Radix-2 Cooley-Tukey FFT，支持双精度计算以精确对齐 AST / CLAP 特征提取。
/// </summary>
public static class Radix2Fft
{
    public static void ForwardInPlace(Span<Complex> buffer)
    {
        var n = buffer.Length;
        if (n <= 1 || (n & (n - 1)) != 0)
        {
            throw new ArgumentException("FFT 长度必须为大于 1 的 2 的整数次幂。", nameof(buffer));
        }

        // Bit-reversal permutation
        var j = 0;
        for (var i = 1; i < n; i++)
        {
            var bit = n >> 1;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }

            j ^= bit;
            if (i < j)
            {
                (buffer[i], buffer[j]) = (buffer[j], buffer[i]);
            }
        }

        for (var len = 2; len <= n; len <<= 1)
        {
            var half = len >> 1;
            var angle = -2.0 * Math.PI / len;
            var wStep = new Complex(Math.Cos(angle), Math.Sin(angle));

            for (var start = 0; start < n; start += len)
            {
                var w = Complex.One;
                for (var k = 0; k < half; k++)
                {
                    var u = buffer[start + k];
                    var v = buffer[start + k + half] * w;
                    buffer[start + k] = u + v;
                    buffer[start + k + half] = u - v;
                    w *= wStep;
                }
            }
        }
    }

    /// <summary>
    /// 实数序列正向 FFT，返回前 (n / 2 + 1) 个非负频率点（与 numpy.fft.rfft 一致）。
    /// </summary>
    public static void RealForward(ReadOnlySpan<double> input, int fftSize, Span<Complex> output)
    {
        if (output.Length < fftSize / 2 + 1)
        {
            throw new ArgumentException("输出缓冲长度不足 fftSize / 2 + 1。", nameof(output));
        }

        var work = new Complex[fftSize];
        RealForwardInPlace(input, work);
        work.AsSpan(0, fftSize / 2 + 1).CopyTo(output);
    }

    internal static void RealForwardInPlace(ReadOnlySpan<double> input, Span<Complex> work)
    {
        var copyCount = Math.Min(input.Length, work.Length);
        for (var i = 0; i < copyCount; i++)
        {
            work[i] = new Complex(input[i], 0d);
        }

        work[copyCount..].Clear();
        ForwardInPlace(work);
    }
}
