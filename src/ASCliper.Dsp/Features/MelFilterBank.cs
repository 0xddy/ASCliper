namespace ASCliper.Dsp.Features;

internal static class MelFilterBank
{
    // Each triangular filter has a single contiguous band of nonzero weights.
    internal static (int Start, int End)[] FindActiveBins(double[,] weights)
    {
        var bands = new (int, int)[weights.GetLength(0)];
        for (var band = 0; band < bands.Length; band++)
        {
            var start = 0;
            var end = weights.GetLength(1);
            while (start < end && weights[band, start] == 0) start++;
            while (end > start && weights[band, end - 1] == 0) end--;
            bands[band] = (start, end);
        }
        return bands;
    }
}
