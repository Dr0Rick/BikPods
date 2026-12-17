namespace WPods.Nearby;

internal sealed class CaseLid
{
    public const int SettleMs = 1000;

    private const byte BothInCase = 0x04;
    private const byte SenderInCase = 0x40;
    private const byte LidClosed = 0x08;

    private enum LastWord
    {
        None,
        Shut,
        Opened,
    }

    private LastWord _last;
    private long _lastOpen;
    private bool _bothIn;

    public bool Open { get; private set; }

    public long ClosesAt { get; private set; }

    public bool Report(byte status, byte lid, long now)
    {
        bool bothIn = (status & BothInCase) != 0;
        if (!bothIn && (status & SenderInCase) == 0)
        {
            return _last == LastWord.Shut && _bothIn && Opened(now);
        }
        _bothIn = bothIn;
        if ((lid & LidClosed) == 0)
        {
            return Opened(now);
        }
        if (Open)
        {
            ClosesAt = _lastOpen + SettleMs;
            Settle(now);
        }
        else
        {
            _last = LastWord.Shut;
        }
        return false;
    }

    public bool Settle(long now)
    {
        if (ClosesAt == 0 || now < ClosesAt)
        {
            return false;
        }
        Open = false;
        ClosesAt = 0;
        _last = LastWord.Shut;
        return true;
    }

    public void Gone()
    {
        Open = false;
        ClosesAt = 0;
        if (_last == LastWord.Opened)
        {
            _last = LastWord.None;
        }
    }

    public void LinkUp()
    {
        if (_last == LastWord.Shut)
        {
            _last = LastWord.None;
        }
    }

    private bool Opened(long now)
    {
        bool news = _last != LastWord.Opened;
        Open = true;
        ClosesAt = 0;
        _lastOpen = now;
        _last = LastWord.Opened;
        return news;
    }
}
