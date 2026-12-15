namespace WPods.Audio;

internal interface IMicStage : IDisposable
{
    void Process(Span<float> frame);

    void IDisposable.Dispose()
    {
    }
}
