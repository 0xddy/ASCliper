namespace ASCliper.Core.Domain;

/// <summary>
/// 表示以秒为单位的半开/闭时间区间 [Start, End]。
/// </summary>
public readonly record struct TimeInterval(double Start, double End) : IComparable<TimeInterval>
{
    public double Duration => Math.Max(0d, End - Start);

    public bool IsValid => double.IsFinite(Start) && double.IsFinite(End) && End > Start;

    public int CompareTo(TimeInterval other)
    {
        var cmp = Start.CompareTo(other.Start);
        return cmp != 0 ? cmp : End.CompareTo(other.End);
    }

    public bool Overlaps(TimeInterval other, double tolerance = 0d) =>
        Start <= other.End + tolerance && End >= other.Start - tolerance;
}

/// <summary>
/// 纯托管时间区间集合运算：合并、求补、扣减与交叠长度计算。
/// 对应参考项目中 common.py 与 whispering.py 的核心集合逻辑。
/// </summary>
public static class IntervalMath
{
    public static List<TimeInterval> Merge(IEnumerable<TimeInterval> intervals, double maxGap = 0d)
    {
        var valid = intervals.Where(i => i.IsValid).Order().ToList();
        if (valid.Count == 0)
        {
            return [];
        }

        var merged = new List<TimeInterval>(valid.Count) { valid[0] };
        for (var i = 1; i < valid.Count; i++)
        {
            var current = valid[i];
            var last = merged[^1];
            if (current.Start <= last.End + maxGap)
            {
                merged[^1] = new TimeInterval(last.Start, Math.Max(last.End, current.End));
            }
            else
            {
                merged.Add(current);
            }
        }

        return merged;
    }

    public static List<TimeInterval> Complement(IEnumerable<TimeInterval> blocked, double totalDuration)
    {
        if (!double.IsFinite(totalDuration) || totalDuration <= 0d)
        {
            return [];
        }

        var merged = Merge(blocked);
        var result = new List<TimeInterval>();
        var cursor = 0d;

        foreach (var interval in merged)
        {
            var clampedStart = Math.Clamp(interval.Start, 0d, totalDuration);
            var clampedEnd = Math.Clamp(interval.End, 0d, totalDuration);
            if (clampedStart > cursor)
            {
                result.Add(new TimeInterval(cursor, clampedStart));
            }

            if (clampedEnd > cursor)
            {
                cursor = clampedEnd;
            }
        }

        if (cursor < totalDuration)
        {
            result.Add(new TimeInterval(cursor, totalDuration));
        }

        return result;
    }

    public static List<TimeInterval> Subtract(IEnumerable<TimeInterval> source, IEnumerable<TimeInterval> exclusions)
    {
        var src = Merge(source);
        var cut = Merge(exclusions);
        if (src.Count == 0 || cut.Count == 0)
        {
            return src;
        }

        var result = new List<TimeInterval>();
        var cutIndex = 0;

        foreach (var item in src)
        {
            var cursor = item.Start;
            while (cutIndex < cut.Count && cut[cutIndex].End <= item.Start)
            {
                cutIndex++;
            }

            var j = cutIndex;
            while (j < cut.Count && cut[j].Start < item.End)
            {
                var c = cut[j];
                if (c.Start > cursor)
                {
                    result.Add(new TimeInterval(cursor, Math.Min(c.Start, item.End)));
                }

                cursor = Math.Max(cursor, c.End);
                if (cursor >= item.End)
                {
                    break;
                }

                j++;
            }

            if (cursor < item.End)
            {
                result.Add(new TimeInterval(cursor, item.End));
            }
        }

        return result;
    }

    public static double OverlapDuration(TimeInterval target, IEnumerable<TimeInterval> others)
    {
        if (!target.IsValid)
        {
            return 0d;
        }

        return OverlapWithMerged(target, Merge(others));
    }

    // The end times of sorted, disjoint intervals increase monotonically.
    internal static double OverlapWithMerged(TimeInterval target, IReadOnlyList<TimeInterval> merged)
    {
        var low = 0;
        var high = merged.Count;
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            if (merged[mid].End <= target.Start) low = mid + 1;
            else high = mid;
        }

        var total = 0d;
        for (var i = low; i < merged.Count && merged[i].Start < target.End; i++)
        {
            total += Math.Min(target.End, merged[i].End) - Math.Max(target.Start, merged[i].Start);
        }

        return total;
    }
}
