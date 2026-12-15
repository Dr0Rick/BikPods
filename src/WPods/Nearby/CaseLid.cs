namespace WPods.Nearby;

internal sealed class CaseLid
{
    public const int SettleMs = 1500;

    private enum LastWord
    {
        None,
        Shut,
        Opened,
    }

    private LastWord _last;
    private long _lastOpen;
    private bool _budInCase;

    public bool Open { get; private set; }

    public long ClosesAt { get; private set; }

    public bool Report(bool open, bool budInCase, long now)
    {
        _budInCase = budInCase;
        if (!open)
        {
            if (Open)
            {
                ClosesAt = _lastOpen + SettleMs;
                Settle(now);
            }
            else if (budInCase)
            {
                _last = LastWord.Shut;
            }
            return false;
        }
        bool wasOpen = Open;
        Open = true;
        _lastOpen = now;
        ClosesAt = 0;
        bool opened = _last == LastWord.Shut || (_last == LastWord.None && budInCase && !wasOpen);
        if (opened)
        {
            _last = LastWord.Opened;
        }
        return opened;
    }

    public bool Settle(long now)
    {
        if (ClosesAt == 0 || now < ClosesAt)
        {
            return false;
        }
        Open = false;
        ClosesAt = 0;
        if (_budInCase)
        {
            _last = LastWord.Shut;
        }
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
}
