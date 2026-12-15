using WPods.Audio.Dsp;

namespace WPods.Audio.Modes;

internal sealed class ResidualFilterStage : IMicStage
{
    private const int FftSize = 960;
    private const int Hop = Denoiser.FrameSize;
    private const float PowerSmoothing = 0.8f;
    private const float NoiseRisePerHop = 1.0116f;
    private const float PowerFloor = 1e-12f;
    private const float SilenceLevel = 1e-6f;
    private const float Oversubtraction = 2f;
    private const float GainSmoothing = 0.7f;
    private static readonly float Floor = MathF.Pow(10f, -20f / 20f);

    private readonly IMicStage? _model;
    private readonly int _modelLatency;
    private readonly Stft _output = new(FftSize, Hop);
    private readonly Stft _reference = new(FftSize, Hop);
    private readonly float[] _delay;
    private readonly float[] _outputSpectrum;
    private readonly float[] _referenceSpectrum;
    private readonly float[] _power;
    private readonly float[] _noise;
    private readonly float[] _gain;
    private bool _started;

    public ResidualFilterStage(IMicStage? model = null, int modelLatencySamples = 0)
    {
        _model = model;
        _modelLatency = modelLatencySamples;
        _delay = new float[_modelLatency + Hop];
        _outputSpectrum = new float[2 * _output.Bins];
        _referenceSpectrum = new float[2 * _output.Bins];
        _power = new float[_output.Bins];
        _noise = new float[_output.Bins];
        _gain = new float[_output.Bins];
        Array.Fill(_gain, 1f);
    }

    public void Process(Span<float> frame)
    {
        ReadOnlySpan<float> reference = frame;
        if (_model is not null)
        {
            Array.Copy(_delay, Hop, _delay, 0, _modelLatency);
            frame.CopyTo(_delay.AsSpan(_modelLatency));
            reference = _delay.AsSpan(0, Hop);
        }
        bool track = false;
        foreach (float x in reference)
        {
            if (MathF.Abs(x) > SilenceLevel)
            {
                track = true;
                break;
            }
        }
        if (_model is null)
        {
            _output.Analyze(frame, _outputSpectrum);
            _outputSpectrum.CopyTo(_referenceSpectrum, 0);
        }
        else
        {
            _reference.Analyze(reference, _referenceSpectrum);
            _model.Process(frame);
            _output.Analyze(frame, _outputSpectrum);
        }
        if (track)
        {
            UpdateGains();
        }
        for (int k = 0; k < _gain.Length; k++)
        {
            _outputSpectrum[2 * k] *= _gain[k];
            _outputSpectrum[2 * k + 1] *= _gain[k];
        }
        _output.Synthesize(_outputSpectrum, frame);
    }

    public void Dispose() => _model?.Dispose();

    private void UpdateGains()
    {
        for (int k = 0; k < _gain.Length; k++)
        {
            float re = _referenceSpectrum[2 * k];
            float im = _referenceSpectrum[2 * k + 1];
            float p = re * re + im * im + PowerFloor;
            float power = _started ? PowerSmoothing * _power[k] + (1f - PowerSmoothing) * p : p;
            _power[k] = power;
            _noise[k] = _started ? MathF.Min(power, _noise[k] * NoiseRisePerHop) : power;
            float gain = MathF.Max(1f - Oversubtraction * _noise[k] / p, Floor);
            _gain[k] = GainSmoothing * _gain[k] + (1f - GainSmoothing) * gain;
        }
        _started = true;
    }
}
