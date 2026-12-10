using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;

namespace ASCliper.Core.Planning;

/// <summary>
/// 依源时间顺序接收已勾选片段。剔除独立及首尾碎片；两段长动作之间原本连续的
/// 小标签保留原声，不为标签变化新增切口。绝不跨越未勾选的时间空隙。
/// </summary>
public struct ContinuousClipBuilder
{
    private double _sourceEnd;
    private int _trailingShort;
    public TimeInterval Current { get; private set; }
    public int Dropped { get; private set; }

    public TimeInterval Append(TimeInterval next, bool tooShort)
    {
        if (!next.IsValid) return default;
        var completed = default(TimeInterval);
        if (next.Start > _sourceEnd)
        {
            completed = Current;
            Current = default;
            _trailingShort = 0;
        }
        _sourceEnd = Math.Max(_sourceEnd, next.End);
        if (tooShort)
        {
            Dropped++;
            if (Current.IsValid) _trailingShort++;
        }
        else
        {
            Dropped -= _trailingShort;
            _trailingShort = 0;
            Current = Current.IsValid ? new(Current.Start, Math.Max(Current.End, next.End)) : next;
        }
        return completed;
    }
}

/// <summary>只使用源时间轴上的分析帧。无损快切对齐 GOP 后仍可以按实际切口重新计算。</summary>
public sealed class ExportCutPolicy(ClipSettings settings, float[] rms, double frameSeconds, bool[]? extremeBand = null)
{
    public double MinimumSeconds { get; } = settings.BoundaryMode == BoundaryRefinementMode.Exact
        ? 0 : settings.MinExportClipSeconds;
    private readonly double _quiet = Math.Pow(10, settings.SilenceDb / 20);

    public bool ShouldDrop(TimeInterval clip)
    {
        if (MinimumSeconds <= 0) return false;
        if (clip.Duration + 1e-6 < MinimumSeconds) return true;
        if (clip.Duration >= MinimumSeconds * 1.5 || extremeBand is null) return false;

        // 只判断短段。要求绝大多数有声帧落在频带两端，避免因单次敲击而丢掉整段。
        var (start, end) = Frames(clip);
        int audible = 0, extreme = 0;
        for (var i = start; i < end; i++)
        {
            if (rms[i] <= _quiet) continue;
            audible++;
            if (extremeBand[i]) extreme++;
        }
        return audible >= 5 && extreme >= audible * .8;
    }

    // 响度接近时仅消除切点爆音。相差 3–18 dB 时逐渐拉长较响一侧的过渡。
    public (double FadeOut, double FadeIn) Join(TimeInterval left, TimeInterval right, double limit)
    {
        var a = Level(new(Math.Max(left.Start, left.End - .18), left.End));
        var b = Level(new(right.Start, Math.Min(right.End, right.Start + .18)));
        if (a is null || b is null) return (limit, limit);
        var delta = 20 * Math.Log10(Math.Max(b.Value, _quiet) / Math.Max(a.Value, _quiet));
        var brief = Math.Min(.018, limit);
        var gentle = brief + (limit - brief) * Math.Clamp((Math.Abs(delta) - 3) / 15, 0, 1);
        return delta > 0 ? (brief, gentle) : (gentle, brief);
    }

    private double? Level(TimeInterval span)
    {
        var (start, end) = Frames(span);
        if (end <= start) return null;
        double energy = 0;
        for (var i = start; i < end; i++) energy += rms[i] * rms[i];
        return Math.Sqrt(energy / (end - start));
    }

    private (int Start, int End) Frames(TimeInterval span) => (
        Math.Clamp((int)Math.Ceiling(span.Start / frameSeconds - 1e-7), 0, rms.Length),
        Math.Clamp((int)Math.Floor(span.End / frameSeconds + 1e-7), 0, rms.Length));
}
