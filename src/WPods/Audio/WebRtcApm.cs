using System.Runtime.InteropServices;

namespace WPods.Audio;

internal sealed unsafe partial class WebRtcApm : IMicStage
{
    private void* _state;

    private WebRtcApm(void* state, string what)
    {
        if (state is null)
        {
            throw new InvalidOperationException($"{what} could not be initialized.");
        }
        _state = state;
    }

    public static WebRtcApm NoiseSuppressor() =>
        new(wapm_create(3, 1), "WebRTC audio processing");

    public static WebRtcApm Agc2(float headroomDb, float initialGainDb = 15f) =>
        new(wapm_create_agc2(0, 1, headroomDb, 50f, initialGainDb, 6f, -50f, 0f), "WebRTC AGC2");

    public void Process(Span<float> frame)
    {
        fixed (float* samples = frame)
        {
            _ = wapm_process(_state, samples);
        }
    }

    public void Dispose()
    {
        wapm_destroy(_state);
        _state = null;
    }

    [LibraryImport("webrtc_apm")]
    private static partial void* wapm_create(int noiseLevel, int highPass);

    [LibraryImport("webrtc_apm")]
    private static partial void* wapm_create_agc2(int highPass, int adaptive, float headroomDb, float maxGainDb,
        float initialGainDb, float maxGainChangeDbPerSecond, float maxOutputNoiseLevelDbfs, float fixedGainDb);

    [LibraryImport("webrtc_apm")]
    private static partial int wapm_process(void* state, float* frame);

    [LibraryImport("webrtc_apm")]
    private static partial void wapm_destroy(void* state);
}
