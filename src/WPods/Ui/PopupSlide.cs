using System.Diagnostics;

namespace WPods.Ui;

internal sealed class PopupSlide(PopupWindow window)
{
    private readonly SlideMotion _motion = new();
    private Rectangle _place;
    private int _way;
    private Action? _gone;
    private bool _ticking;

    public bool Leaving => _motion.Running && !_motion.Entering;

    public void Place(Rectangle place)
    {
        _place = place;
        Rectangle screen = Screen.PrimaryScreen?.Bounds ?? place;
        _way = screen.Bottom - place.Top;
        Move(resize: true);
    }

    public void Show()
    {
        _gone = null;
        bool moves = Moves();
        if (moves)
        {
            _motion.Start(enter: true, Now());
        }
        else
        {
            _motion.Jump(enter: true);
        }
        Move(resize: true);
        NativeUi.PlaceBehindTaskbar(window.Handle);
        window.Show();
        if (moves)
        {
            NativeUi.PlaceBehindTaskbar(window.Handle);
            Run();
        }
        else
        {
            Arrived();
        }
    }

    public void Hide(Action gone, bool animate = true)
    {
        _gone = gone;
        if (animate && Moves())
        {
            _motion.Start(enter: false, Now());
            NativeUi.PlaceBehindTaskbar(window.Handle);
            Run();
            return;
        }
        _motion.Jump(enter: false);
        Arrived();
    }

    private static double Now() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private bool Moves()
    {
        if (!NativeUi.AnimationsEnabled() || Screen.PrimaryScreen is not { } primary)
        {
            return false;
        }
        var below = new Rectangle(_place.X, primary.Bounds.Bottom, _place.Width, Math.Max(1, _place.Height));
        foreach (Screen screen in Screen.AllScreens)
        {
            if (!screen.Primary && screen.Bounds.IntersectsWith(below))
            {
                return false;
            }
        }
        return true;
    }

    private void Move(bool resize = false)
    {
        double offset = _motion.Running || _motion.Entering ? _motion.Offset : 0;
        Rectangle at = _place with { Y = _place.Y + (int)Math.Round(_way * offset) };
        if (resize)
        {
            NativeUi.SetBounds(window.Handle, at);
        }
        else
        {
            NativeUi.MoveTo(window.Handle, at.Location);
        }
    }

    private void Arrived()
    {
        window.SetMoving(false);
        if (_motion.Entering)
        {
            NativeUi.PlaceOnTop(window.Handle);
            window.Pane.NotifyMoved();
            return;
        }
        Action? gone = _gone;
        _gone = null;
        gone?.Invoke();
    }

    private void Run()
    {
        window.SetMoving(true);
        if (_ticking)
        {
            return;
        }
        _ticking = true;
        Wait();
    }

    private void Wait() => ThreadPool.QueueUserWorkItem(static slide => slide.Refresh(), this, preferLocal: false);

    private void Refresh()
    {
        NativeUi.WaitForRefresh();
        try
        {
            window.BeginInvoke(Tick);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void Tick()
    {
        if (window.IsDisposed)
        {
            return;
        }
        bool more = _motion.Step(Now());
        if (more)
        {
            Move();
            Wait();
            return;
        }
        _ticking = false;
        if (_motion.Entering)
        {
            Move();
        }
        Arrived();
    }
}
