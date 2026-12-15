namespace WPods.Audio.Modes;

internal sealed unsafe class DfnStage : IMicStage
{
    public const int StandardLatencySamples = 1440;

    private readonly DeepFilter _deepFilter;

    public DfnStage(float postFilterBeta = 0f)
    {
        _deepFilter = new DeepFilter();
        try
        {
            if (postFilterBeta > 0f)
            {
                _deepFilter.SetPostFilterBeta(postFilterBeta);
            }
        }
        catch
        {
            _deepFilter.Dispose();
            throw;
        }
    }

    public void Process(Span<float> frame)
    {
        float* output = stackalloc float[Denoiser.FrameSize];
        fixed (float* input = frame)
        {
            _ = _deepFilter.Process(output, input);
        }
        new ReadOnlySpan<float>(output, Denoiser.FrameSize).CopyTo(frame);
    }

    public void Dispose() => _deepFilter.Dispose();
}
