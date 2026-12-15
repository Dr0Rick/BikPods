namespace WPods.Ui;

internal sealed class SlideMotion
{
    public const double InSeconds = 0.75;
    public const double OutSeconds = 0.26;

    private const double Spring = 12.5;

    private double _from = 1;
    private double _start;

    public double Offset { get; private set; } = 1;
    public bool Entering { get; private set; }
    public bool Running { get; private set; }

    public void Start(bool enter, double now)
    {
        _from = Offset;
        _start = now;
        Entering = enter;
        Running = true;
    }

    public void Jump(bool enter)
    {
        Entering = enter;
        Offset = enter ? 0 : 1;
        Running = false;
    }

    public bool Step(double now)
    {
        if (!Running)
        {
            return false;
        }
        double t = Math.Max(0, now - _start);
        if (t >= (Entering ? InSeconds : OutSeconds))
        {
            Jump(Entering);
            return false;
        }
        if (Entering)
        {
            Offset = _from * (1 + Spring * t) * Math.Exp(-Spring * t);
        }
        else
        {
            double u = t / OutSeconds;
            Offset = _from + (1 - _from) * u * u;
        }
        return true;
    }
}
