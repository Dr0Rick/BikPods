namespace WPods.Core;

internal enum AutoSwitchAction
{
    None,
    /// <summary>The AirPods are elsewhere: connect them.</summary>
    Connect,
    /// <summary>Both devices are connected and the other one plays: take the audio over.</summary>
    TakeOver,
}

/// <summary>
/// <paramref name="Connected"/>: a session with this PC; <paramref name="OtherPlaying"/> and
/// <paramref name="OtherInCall"/>: the other device has the audio, in a call; <paramref name="InEar"/>: at least one bud;
/// <see cref="OtherStopped"/>: the other device has the audio but has been quiet for a while.
/// </summary>
internal readonly record struct AutoSwitchSituation(bool Connected, bool OtherPlaying, bool OtherInCall, bool InEar)
{
    public bool OtherStopped { get; init; }
}

/// <summary>
/// Decides when sound on this PC brings the AirPods here. Only a start counts, after at least <see cref="QuietMs"/> of
/// quiet or <see cref="Arm"/>, so sound that went on while the other device took the AirPods never takes them back.
/// Music and videos count at once; other sound must last <see cref="StartMs"/>, so a notification does nothing.
/// Sound that went on (a game) gets the AirPods back once the other device stopped.
/// </summary>
internal sealed class AutoSwitchPolicy
{
    private const int StartMs = 1500;
    private const int MediaStartMs = 200;
    private const int QuietMs = 2000;
    // Between two take-overs of sound that goes on.
    private const int AgainMs = 5000;
    // Pauses inside music or speech.
    private const int GapMs = 750;
    // About -54 dBFS; the low-latency tone is at -90.
    public const float Threshold = 0.002f;

    private bool _armed;
    private long _quietSince = long.MinValue;
    private long _loudSince = long.MinValue;
    private long _lastLoud = long.MinValue;
    private long _notBefore = long.MinValue;

    /// <summary>Everything here was paused: the next sound is a new start without waiting for quiet.</summary>
    public void Arm()
    {
        _armed = true;
        _loudSince = long.MinValue;
    }

    /// <summary>
    /// One peak reading of the default output, several per second. <paramref name="mediaPlaying"/>: a player with media
    /// controls plays; asked only while it matters.
    /// </summary>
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
