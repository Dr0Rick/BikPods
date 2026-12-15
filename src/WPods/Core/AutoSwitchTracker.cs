namespace WPods.Core;

internal enum SwitchAction
{
    /// <summary>Tell the newly connected device about this PC.</summary>
    Introduce,
    /// <summary>The other device has the audio: give up the ownership and pause what plays here.</summary>
    LetGo,
    /// <summary>Pause what plays here.</summary>
    Pause,
    /// <summary>Ask the AirPods and the other device (0 = none known) for the audio.</summary>
    TakeOver,
}

internal readonly record struct SwitchStep(SwitchAction Action, ulong Device, string Why);

/// <summary>
/// One session with AirPods that may be shared with another device: follows the AirPods' messages and says what this PC
/// does. No I/O and no clock of its own, so recorded sessions can be replayed. Not thread-safe.
/// </summary>
internal sealed class AutoSwitchTracker(ulong self)
{
    // The AirPods name the joining device just before they drop this PC.
    private const int DroppedForOtherMs = 3000;
    // After sound here took the AirPods, the other device's last messages still arrive: they do not pause the new sound.
    private const int ClaimMs = 2500;
    // Longer than the gap between two songs.
    private const int OtherStoppedMs = 3000;

    private List<ulong> _others = [];
    private AudioSource _source;
    private bool _listed;
    private long _otherQuietAt;
    private long _joinedAt = long.MinValue;
    private long _claimUntil = long.MinValue;

    /// <summary>This PC's sound plays. False once the other device took the audio, even when that is quiet again.</summary>
    public bool Owns { get; private set; } = true;

    public bool OtherPlays => IsOther(_source) && _source.Playing;

    public bool OtherInCall => IsOther(_source) && _source.Call;

    public bool PlaysHere => _source.Playing && _source.Address == self;

    /// <summary>The other device still owns the connection but has been quiet for a while.</summary>
    public bool OtherStopped(long now) => !Owns && !OtherPlays && now - _otherQuietAt >= OtherStoppedMs;

    /// <summary>The device to take the audio from; 0 when none is connected.</summary>
    public ulong Other => IsOther(_source) && _others.Contains(_source.Address) ? _source.Address : _others.FirstOrDefault();

    public List<SwitchStep> OnPacket(long now, ReadOnlySpan<byte> packet)
    {
        var steps = new List<SwitchStep>();
        if (SmartRouting.ConnectedDevices(packet) is { } devices)
        {
            List<ulong> others = [.. devices.Where(d => d != self)];
            foreach (ulong other in others.Except(_others))
            {
                // One already there in the session's first list did not just join.
                if (_listed)
                {
                    _joinedAt = now;
                }
                steps.Add(new SwitchStep(SwitchAction.Introduce, other, "connected to the AirPods too"));
                if (now < _claimUntil)
                {
                    // Sound here just connected the AirPods, and the other device may be playing.
                    steps.Add(new SwitchStep(SwitchAction.TakeOver, other, "sound here connected the AirPods"));
                }
            }
            _others = others;
            _listed = true;
            if (IsOther(_source) && !others.Contains(_source.Address))
            {
                // Gone, maybe without another audio source message.
                _source = default;
            }
            if (others.Count == 0)
            {
                Owns = true;
            }
        }
        else if (SmartRouting.Source(packet) is { } source)
        {
            bool played = OtherPlays;
            bool started = IsOther(source) && source.Playing && !played;
            _source = source;
            if (played && !OtherPlays)
            {
                _otherQuietAt = now;
            }
            if (started && now >= _claimUntil)
            {
                LetGo(steps, source.Address, "the other device plays");
            }
        }
        else if (SmartRouting.OwnershipReport(packet) is { } owns)
        {
            bool lost = Owns && !owns;
            if (owns)
            {
                Owns = true;
            }
            else if (lost && now >= _claimUntil)
            {
                Owns = false;
                steps.Add(new SwitchStep(SwitchAction.Pause, Other, "ownership went to the other device"));
            }
        }
        else if (SmartRouting.IsTakenOver(packet) && now >= _claimUntil)
        {
            LetGo(steps, Other, "the other device takes over");
        }
        return steps;
    }

    /// <summary>Sound here takes the AirPods (or connected them): the next moments belong to this PC.</summary>
    public void Claim(long now) => _claimUntil = now + ClaimMs;

    /// <summary>
    /// Once <see cref="Claim"/> is over: whether the sound here plays (null), the other device kept or took back the
    /// audio (a step), or nothing plays (a step with <see cref="SwitchAction.TakeOver"/>: connect again).
    /// </summary>
    public SwitchStep? AfterClaim(long now)
    {
        if (now < _claimUntil)
        {
            // A newer claim runs and is checked on its own.
            return null;
        }
        _claimUntil = long.MinValue;
        if (OtherPlays)
        {
            Owns = false;
            return new SwitchStep(SwitchAction.LetGo, _source.Address, "the other device plays again");
        }
        return PlaysHere ? null : new SwitchStep(SwitchAction.TakeOver, Other, "the AirPods do not play this PC's sound");
    }

    /// <summary>The session ended; true when the AirPods dropped this PC for a device that had just joined.</summary>
    public bool DroppedForOther(long now) => now >= _claimUntil && _joinedAt != long.MinValue && now - _joinedAt < DroppedForOtherMs;

    private void LetGo(List<SwitchStep> steps, ulong other, string why)
    {
        Owns = false;
        steps.Add(new SwitchStep(SwitchAction.LetGo, other, why));
    }

    private bool IsOther(AudioSource source) => source.Address != 0 && source.Address != self;
}
