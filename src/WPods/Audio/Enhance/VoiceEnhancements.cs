using WPods.Audio.Dsp;

namespace WPods.Audio.Enhance;

internal static class VoiceEnhancements
{
    public static IMicStage CleanEq() => new MicChain(
        new Equalizer(Hp(80f), Peak(275f, 1f, -3f), Peak(3500f, 0.9f, 2.5f)), new Gain(0.5f));

    public static IMicStage AppleInspired() => new MicChain(
        new Equalizer(Hp(90f), Peak(300f, 1f, -2f), Peak(3000f, 0.7f, 2f), HighShelf(10000f, 1.5f)),
        new Leveller(targetDb: -23.6f),
        new DeEsser(thresholdDb: -42f),
        new Compressor(thresholdDb: -28f, 2.5f, 8f, 5f, 150f),
        new Expander(thresholdDb: -48f, 2f, -10f),
        new Gain(3.9f));

    private static Biquad Hp(float hz) => Biquad.HighPass(Level.SampleRate, hz, 0.7071f);

    private static Biquad Peak(float hz, float q, float gainDb) => Biquad.Peaking(Level.SampleRate, hz, q, gainDb);

    private static Biquad HighShelf(float hz, float gainDb) => Biquad.HighShelf(Level.SampleRate, hz, 0.7071f, gainDb);
}
