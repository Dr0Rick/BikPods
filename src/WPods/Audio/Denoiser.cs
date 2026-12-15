using System.Runtime.InteropServices;

namespace WPods.Audio;

internal sealed unsafe partial class Denoiser : IDisposable
{
    public const int FrameSize = 480;

    private void* _state;

    public Denoiser()
    {
        _state = rnnoise_create(null);
        if (_state is null)
        {
            throw new InvalidOperationException("RNNoise could not be initialized.");
        }
    }

    public float Process(float* output, float* input) => rnnoise_process_frame(_state, output, input);

    public void Dispose()
    {
        rnnoise_destroy(_state);
        _state = null;
    }

    [LibraryImport("rnnoise")]
    private static partial void* rnnoise_create(void* model);

    [LibraryImport("rnnoise")]
    private static partial float rnnoise_process_frame(void* state, float* output, float* input);

    [LibraryImport("rnnoise")]
    private static partial void rnnoise_destroy(void* state);
}
