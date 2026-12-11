namespace ASCliper.Core.Domain;

public readonly record struct StereoEnergy(float Left, float Right)
{
    // A balance of +/-0.5 corresponds to a 3:1 energy ratio between channels.
    public const double Dominant = .5;

    public static double? Balance(ReadOnlySpan<StereoEnergy> frames, double quietPower)
    {
        double left = 0, right = 0;
        foreach (var frame in frames)
        {
            if (Math.Max(frame.Left, frame.Right) <= quietPower) continue;
            left += frame.Left;
            right += frame.Right;
        }
        return left + right > 0 ? (right - left) / (left + right) : null;
    }
}
