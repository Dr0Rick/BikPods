namespace WPods.Audio;

internal static class SoftLimiter
{
    private const float Knee = 0.70794578f;
    private const float Headroom = 1f - Knee;
    private const float FullScale = 32767f;

    public static short ToPcm16(float sample)
    {
        float magnitude = MathF.Abs(sample);
        if (magnitude > Knee)
        {
            sample = MathF.CopySign(Knee + Headroom * MathF.Tanh((magnitude - Knee) / Headroom), sample);
        }
        return (short)MathF.Round(sample * FullScale);
    }
}
