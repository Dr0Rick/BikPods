namespace WPods.Audio.Enhance;

internal sealed class Compressor : IMicStage
{
    private readonly float _thresholdDb;
    private readonly float _slope;
    private readonly float _kneeDb;
    private readonly float _detect = Level.Coefficient(10f);
    private readonly float _attack;
    private readonly float _release;
    private readonly float _kneeStartPower;
    private float _power;
    private float _gainDb;

    public Compressor(float thresholdDb, float ratio, float kneeDb, float attackMs, float releaseMs)
    {
        _thresholdDb = thresholdDb;
        _slope = 1f - 1f / ratio;
        _kneeDb = kneeDb;
        _attack = Level.Coefficient(attackMs);
        _release = Level.Coefficient(releaseMs);
        _kneeStartPower = MathF.Pow(10f, (thresholdDb - kneeDb / 2f) / 10f);
    }

    public void Process(Span<float> frame)
    {
        for (int i = 0; i < frame.Length; i++)
        {
            frame[i] = Process(frame[i]);
        }
    }

    private float Process(float x)
    {
        _power = x * x + _detect * (_power - x * x);
        float targetDb = _power <= _kneeStartPower ? 0f : GainDb(Level.PowerDbPerLog2 * MathF.Log2(_power + 1e-12f));
        float coefficient = targetDb < _gainDb ? _attack : _release;
        _gainDb = targetDb + coefficient * (_gainDb - targetDb);
        float wet = x * float.Exp2(_gainDb * Level.Log2PerDb);
        return x + (wet - x);
    }

    private float GainDb(float levelDb)
    {
        float over = levelDb - _thresholdDb;
        if (2f * over <= -_kneeDb)
        {
            return 0f;
        }
        if (2f * over < _kneeDb)
        {
            float x = over + _kneeDb / 2f;
            return -_slope * x * x / (2f * _kneeDb);
        }
        return -_slope * over;
    }
}
