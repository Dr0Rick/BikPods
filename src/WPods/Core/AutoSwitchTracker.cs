namespace WPods.Core;

internal enum SwitchAction
{
    Introduce,
    LetGo,
    Pause,
    TakeOver,
}

internal readonly record struct SwitchStep(SwitchAction Action, ulong Device, string Why);

internal sealed class AutoSwitchTracker(ulong self)
{
    private const int DroppedForOtherMs = 3000;
    private const int ClaimMs = 2500;
    private const int OtherStoppedMs = 3000;

    private List<ulong> _others = [];
    private AudioSource _source;
    private bool _listed;
    private long _otherQuietAt;
    private long _joinedAt = long.MinValue;
    private long _claimUntil = long.MinValue;

    public bool Owns { get; private set; } = true;

    public bool OtherPlays => IsOther(_source) && _source.Playing;

    public bool OtherInCall => IsOther(_source) && _source.Call;

    public bool PlaysHere => _source.Playing && _source.Address == self;

    public bool OtherStopped(long now) => !Owns && !OtherPlays && now - _otherQuietAt >= OtherStoppedMs;

    public ulong Other => IsOther(_source) && _others.Contains(_source.Address) ? _source.Address : _others.FirstOrDefault();

    public List<SwitchStep> OnPacket(long now, ReadOnlySpan<byte> packet)
    {
        var steps = new List<SwitchStep>();
        if (SmartRouting.ConnectedDevices(packet) is { } devices)
        {
            List<ulong> others = [.. devices.Where(d => d != self)];
            foreach (ulong other in others.Except(_others))
            {
                if (_listed)
                {
                    _joinedAt = now;
                }
                steps.Add(new SwitchStep(SwitchAction.Introduce, other, "connected to the AirPods too"));
                if (now < _claimUntil)
                {
                    steps.Add(new SwitchStep(SwitchAction.TakeOver, other, "sound here connected the AirPods"));
                }
            }
            _others = others;
            _listed = true;
            if (IsOther(_source) && !others.Contains(_source.Address))
            {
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

    public void Claim(long now) => _claimUntil = now + ClaimMs;

    public SwitchStep? AfterClaim(long now)
    {
        if (now < _claimUntil)
        {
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

    public bool DroppedForOther(long now) => now >= _claimUntil && _joinedAt != long.MinValue && now - _joinedAt < DroppedForOtherMs;

    private void LetGo(List<SwitchStep> steps, ulong other, string why)
    {
        Owns = false;
        steps.Add(new SwitchStep(SwitchAction.LetGo, other, why));
    }

    private bool IsOther(AudioSource source) => source.Address != 0 && source.Address != self;
}
