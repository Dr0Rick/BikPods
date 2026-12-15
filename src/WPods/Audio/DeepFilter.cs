using System.Runtime.InteropServices;

namespace WPods.Audio;

internal sealed unsafe partial class DeepFilter : IDisposable
{
    public const string ModelFile = "DeepFilterNet3_onnx.tar.gz";

    private const float AttenuationLimitDb = 100f;

    private const long ModelLength = 7983136;

    private void* _state;

    public DeepFilter()
    {
        string path = Path.Combine(AppContext.BaseDirectory, ModelFile);
        using (FileStream model = File.OpenRead(path))
        {
            if (model.Length != ModelLength)
            {
                throw new InvalidDataException($"DeepFilterNet model is {model.Length} bytes, expected {ModelLength}: {path}");
            }
        }
        _state = df_create(path, AttenuationLimitDb);
        if (_state is null)
        {
            throw new InvalidOperationException("DeepFilterNet could not be initialized.");
        }
        nuint hop = df_get_frame_length(_state);
        if (hop != Denoiser.FrameSize)
        {
            Dispose();
            throw new InvalidOperationException($"DeepFilterNet hop size {hop}, expected {Denoiser.FrameSize}.");
        }
    }

    public float Process(float* output, float* input) => df_process_frame(_state, input, output);

    public void SetPostFilterBeta(float beta) => df_set_post_filter_beta(_state, beta);

    public void Dispose()
    {
        df_free(_state);
        _state = null;
    }

    [LibraryImport("deepfilter", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void* df_create(string path, float attenuationLimitDb);

    [LibraryImport("deepfilter")]
    private static partial nuint df_get_frame_length(void* state);

    [LibraryImport("deepfilter")]
    private static partial void df_set_post_filter_beta(void* state, float beta);

    [LibraryImport("deepfilter")]
    private static partial float df_process_frame(void* state, float* input, float* output);

    [LibraryImport("deepfilter")]
    private static partial void df_free(void* state);
}
