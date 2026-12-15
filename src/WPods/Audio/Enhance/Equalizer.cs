using WPods.Audio.Dsp;

namespace WPods.Audio.Enhance;

internal sealed class Equalizer(params Biquad[] filters) : IMicStage
{
    public void Process(Span<float> frame)
    {
        foreach (Biquad filter in filters)
        {
            filter.Process(frame);
        }
    }
}
