namespace WPods.Audio.Enhance;

internal sealed unsafe class Leveller : IMicStage
{
    private const int FrameSize = Denoiser.FrameSize;
    private const float RnNoiseScale = 32768f;
    private const float InitialGainDb = 0f;
    private const float MinGainDb = -24f;
    private const float SpeechThreshold = 0.90f;
    private const float NoiseThreshold = 0.20f;
    private const float SpeechAlpha = 0.02f;
    private const float InitialNoiseDb = -60f;
    private const float NoiseRiseDbPerFrame = 5f / 100f;
    private const float NoiseFallAlpha = 0.5f;
    private const float MaxUpDbPerFrame = 6f / 100f;
    private const float MaxDownDbPerFrame = 20f / 100f;

    private readonly Denoiser _vad = new();
    private readonly float _targetDb;
    private readonly float _maxGainDb;
    private readonly float _noiseCeilingDb;
    private float _speechPower;
    private float _noiseDb = InitialNoiseDb;
    private float _gainDb = InitialGainDb;

    public Leveller(float targetDb, float maxGainDb = 18f, float noiseCeilingDb = -50f)
    {
        _targetDb = targetDb;
        _maxGainDb = maxGainDb;
        _noiseCeilingDb = noiseCeilingDb;
        _speechPower = MathF.Pow(10f, (targetDb - InitialGainDb) / 10f);
    }

    public void Process(Span<float> frame)
    {
        float* input = stackalloc float[FrameSize];
        float* unused = stackalloc float[FrameSize];
        float power = 0f;
        for (int i = 0; i < FrameSize; i++)
        {
            float x = frame[i];
            power += x * x;
            input[i] = x * RnNoiseScale;
        }
        power /= FrameSize;
        float voice = _vad.Process(unused, input);
        if (voice >= SpeechThreshold)
        {
            _speechPower += SpeechAlpha * (power - _speechPower);
        }
        else if (voice < NoiseThreshold)
        {
            float frameDb = Level.PowerToDb(power);
            _noiseDb = frameDb < _noiseDb
                ? _noiseDb + NoiseFallAlpha * (frameDb - _noiseDb)
                : MathF.Min(frameDb, _noiseDb + NoiseRiseDbPerFrame);
        }
        float targetGainDb = Math.Clamp(_targetDb - Level.PowerToDb(_speechPower), MinGainDb, _maxGainDb);
        targetGainDb = MathF.Min(targetGainDb, _noiseCeilingDb - _noiseDb);
        float startGain = Level.DbToGain(_gainDb);
        _gainDb += Math.Clamp(targetGainDb - _gainDb, -MaxDownDbPerFrame, MaxUpDbPerFrame);
        float step = (Level.DbToGain(_gainDb) - startGain) / FrameSize;
        for (int i = 0; i < FrameSize; i++)
        {
            frame[i] *= startGain + step * (i + 1);
        }
    }

    public void Dispose() => _vad.Dispose();
}
