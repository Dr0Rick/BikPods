namespace WPods.Audio.Enhance;

internal static class Level
{
    public const float SampleRate = 48000f;

    public const float PowerDbPerLog2 = 3.01029996f;
    public const float Log2PerDb = 0.166096404f;

    public static float DbToGain(float db) => MathF.Pow(10f, db / 20f);

    public static float PowerToDb(float power) => 10f * MathF.Log10(power + 1e-12f);

    public static float Coefficient(float ms) => MathF.Exp(-1f / (ms * 0.001f * SampleRate));
}
