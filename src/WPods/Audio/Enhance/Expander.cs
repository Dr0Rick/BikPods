namespace WPods.Audio.Enhance;

internal sealed class Expander : IMicStage
{
    private readonly float _thresholdDb;
    private readonly float _ratioMinusOne;
    private readonly float _floorDb;
    private readonly int _holdSamples;
    private readonly float _releaseDbPerSample;
    private readonly float _detect = Level.Coefficient(10f);
    private float _power;
    private float _envelopeDb = -120f;
    private float _envelopePower;
    private int _hold;

    public Expander(float thresholdDb, float ratio = 2f, float floorDb = -15f, float holdMs = 100f, float releaseDbPerSecond = 100f)
    {
        _thresholdDb = thresholdDb;
        _ratioMinusOne = ratio - 1f;
        _floorDb = floorDb;
        _holdSamples = (int)(holdMs * Level.SampleRate / 1000f);
        _releaseDbPerSample = releaseDbPerSecond / Level.SampleRate;
    }

    public void Process(Span<float> frame)
    {
        for (int i = 0; i < frame.Length; i++)
        {
            float x = frame[i];
            _power = x * x + _detect * (_power - x * x);
            float power = _power + 1e-12f;
            if (_hold > 0 && power < _envelopePower)
            {
                _hold--;
            }
            else
            {
                float levelDb = Level.PowerDbPerLog2 * MathF.Log2(power);
                if (levelDb >= _envelopeDb)
                {
                    _envelopeDb = levelDb;
                    _envelopePower = power;
                    _hold = _holdSamples;
                }
                else
                {
                    _envelopeDb = MathF.Max(levelDb, _envelopeDb - _releaseDbPerSample);
                }
            }
            float underDb = _envelopeDb - _thresholdDb;
            if (underDb < 0f)
            {
                frame[i] = x * float.Exp2(MathF.Max(underDb * _ratioMinusOne, _floorDb) * Level.Log2PerDb);
            }
        }
    }
}
