namespace WPods.Core;

internal enum AutoSwitchAction
{
    None,
    Connect,
    TakeOver,
}

internal readonly record struct AutoSwitchSituation(bool Connected, bool OtherPlaying, bool OtherInCall, bool InEar)
{
    public bool OtherStopped { get; init; }
}

internal sealed class AutoSwitchPolicy
{
    private const int StartMs = 1500;
    private const int MediaStartMs = 200;
    private const int QuietMs = 2000;
    private const int AgainMs = 5000;
    private const int GapMs = 750;
    public const float Threshold = 0.002f;

    private bool _armed;
    private long _quietSince = long.MinValue;
    private long _loudSince = long.MinValue;
    private long _lastLoud = long.MinValue;
    private long _notBefore = long.MinValue;

    public void Arm()
    {
        _armed = true;
        _loudSince = long.MinValue;
    }

    public AutoSwitchAction Sample(long now, float peak, Func<bool> mediaPlaying, in AutoSwitchSituation s)
    {
        if (peak < Threshold)
        {
            if (_quietSince == long.MinValue)
            {
                _quietSince = now;
            }
            if (_lastLoud != long.MinValue && now - _lastLoud >= GapMs)
            {
                _loudSince = long.MinValue;
            }
            _armed |= now - _quietSince >= QuietMs;
            return AutoSwitchAction.None;
        }
        _quietSince = long.MinValue;
        _lastLoud = now;
        if (_loudSince == long.MinValue)
        {
            _loudSince = now;
        }
        long loud = now - _loudSince;
        if ((!_armed && !(s.OtherStopped && now >= _notBefore)) || loud < MediaStartMs || (loud < StartMs && !mediaPlaying()))
        {
            return AutoSwitchAction.None;
        }
        _armed = false;
        _notBefore = now + AgainMs;
        if (s.OtherInCall || !s.InEar)
        {
            return AutoSwitchAction.None;
        }
        return s.Connected ? s.OtherPlaying ? AutoSwitchAction.TakeOver : AutoSwitchAction.None : AutoSwitchAction.Connect;
    }
}
