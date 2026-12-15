using WPods.Audio.Dsp;

namespace WPods.Audio.Onnx;

internal enum HighBand
{
    GainTransfer,

    Pass,
}

internal sealed class BandSplit16k
{
    private const int FrameSize = Denoiser.FrameSize;
    public const int Block = FrameSize / Resampler.Factor;

    private const int RoundTrip = Downsampler48To16.LatencySamples * Resampler.Factor + Upsampler16To48.LatencySamples;
    private const float BandFloor = 1e-10f;

    private readonly HighBand _mode;
    private readonly Downsampler48To16 _down = new();
    private readonly Upsampler16To48 _upEnhanced = new();
    private readonly Upsampler16To48 _upNoisy = new();
    private readonly Biquad _noisyBand = Biquad.HighPass(16000, 4000, 0.707f);
    private readonly Biquad _enhancedBand = Biquad.HighPass(16000, 4000, 0.707f);
    private readonly float[] _inputDelay = new float[RoundTrip + FrameSize];
    private readonly float[] _highDelay;
    private readonly float[] _noisyDelay;
    private readonly float[] _high = new float[FrameSize];
    private readonly float[] _lowUp = new float[FrameSize];
    private readonly float[] _scratch = new float[Block];
    private float _gain = 1f;
    private float _noisyEnergy;

    public BandSplit16k(int modelLatency, HighBand mode)
    {
        _mode = mode;
        _highDelay = new float[Resampler.Factor * modelLatency + FrameSize];
        _noisyDelay = new float[modelLatency + Block];
    }

    public void Split(ReadOnlySpan<float> frame48k, Span<float> low16k)
    {
        _down.Process(frame48k, low16k);
        _upNoisy.Process(low16k, _lowUp);
        Delay(_inputDelay, frame48k, _high);
        for (int i = 0; i < FrameSize; i++)
        {
            _high[i] -= _lowUp[i];
        }
        Delay(_highDelay, _high, _high);
        if (_mode == HighBand.GainTransfer)
        {
            Delay(_noisyDelay, low16k, _scratch);
            _noisyBand.Process(_scratch);
            _noisyEnergy = SumSquares(_scratch);
        }
    }

    public void Merge(ReadOnlySpan<float> enhanced16k, Span<float> frame48k)
    {
        _upEnhanced.Process(enhanced16k, frame48k);
        float target = 1f;
        if (_mode == HighBand.GainTransfer)
        {
            enhanced16k.CopyTo(_scratch);
            _enhancedBand.Process(_scratch);
            float enhanced = SumSquares(_scratch);
            target = MathF.Min(1f, MathF.Sqrt((enhanced + BandFloor) / (_noisyEnergy + BandFloor)));
        }
        float step = (target - _gain) / FrameSize;
        for (int i = 0; i < FrameSize; i++)
        {
            _gain += step;
            frame48k[i] += _gain * _high[i];
        }
        _gain = target;
    }

    private static float SumSquares(ReadOnlySpan<float> x)
    {
        float sum = 0f;
        foreach (float v in x)
        {
            sum += v * v;
        }
        return sum;
    }

    private static void Delay(float[] line, ReadOnlySpan<float> input, Span<float> output)
    {
        int delay = line.Length - input.Length;
        input.CopyTo(line.AsSpan(delay));
        line.AsSpan(0, output.Length).CopyTo(output);
        line.AsSpan(output.Length, delay).CopyTo(line);
    }
}
