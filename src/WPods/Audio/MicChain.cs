namespace WPods.Audio;

internal sealed class MicChain(params IMicStage[] stages) : IMicStage
{
    public void Process(Span<float> frame)
    {
        foreach (IMicStage stage in stages)
        {
            stage.Process(frame);
        }
    }

    public void Dispose()
    {
        foreach (IMicStage stage in stages)
        {
            stage.Dispose();
        }
    }
}
