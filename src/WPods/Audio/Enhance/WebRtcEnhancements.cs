namespace WPods.Audio.Enhance;

internal static class WebRtcEnhancements
{
    public static IMicStage Agc2CleanEq() => new MicChain(
        VoiceEnhancements.CleanEq(), WebRtcApm.Agc2(headroomDb: 8f, initialGainDb: 0f));

    public static IMicStage Agc2FullCleanEq() => new MicChain(
        new Gain(-12.04f), VoiceEnhancements.CleanEq(), WebRtcApm.Agc2(headroomDb: 6.8f));
}
