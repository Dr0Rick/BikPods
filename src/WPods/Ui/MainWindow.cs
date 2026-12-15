namespace WPods.Ui;

internal sealed class MainWindow : Form
{
    public const int WidthDip = 400;
    public const int MinHeightDip = 480;
    public const int MaxHeightDip = 960;
    private const int ResizeStripDip = 4;

    private bool _dark;
    private bool _destroying;

    public MainWindow(Rectangle bounds, Color background, bool dark, string title, Icon icon, WebPane pane)
    {
        Pane = pane;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = false;
        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        BackColor = background;
        Text = title;
        Icon = icon;
        _dark = dark;
    }

    public WebPane Pane { get; }

    public event Action? CloseRequested;

    public event Action<double>? HeightChanged;

    private float DpiScale => NativeUi.GetDpiForWindow(Handle) / 96f;

    public void SetTheme(Color background, bool dark)
    {
        BackColor = background;
        Pane.SetBackground(background);
        _dark = dark;
        if (IsHandleCreated)
        {
            NativeUi.SetWindowInt(Handle, NativeUi.DwmwaUseImmersiveDarkMode, dark ? 1 : 0);
        }
    }

    public void Destroy()
    {
        _destroying = true;
        Pane.Dispose();
        Dispose();
    }

    public void FitContentHeight(double contentDip) => SetHeightDip(contentDip + 2 * ResizeStripDip);

    public void SetHeightDip(double heightDip)
    {
        if (WindowState != FormWindowState.Normal)
        {
            return;
        }
        Rectangle area = Screen.FromHandle(Handle).WorkingArea;
        double dip = Math.Clamp(heightDip, MinHeightDip, MaxHeightDip);
        int height = Math.Min((int)Math.Ceiling(dip * DpiScale), area.Height);
        int top = Math.Clamp(Top - (height - Height) / 2, area.Top, area.Bottom - height);
        NativeUi.SetBounds(Handle, new Rectangle(Left, top, Width, height));
    }

    public void BeginDrag()
    {
        NativeUi.ReleaseCapture();
        NativeUi.SendMessage(Handle, NativeUi.WmNcLButtonDown, NativeUi.HtCaption, 0);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeUi.SetWindowInt(Handle, NativeUi.DwmwaWindowCornerPreference, NativeUi.DwmwcpRound);
        NativeUi.SetWindowInt(Handle, NativeUi.DwmwaUseImmersiveDarkMode, _dark ? 1 : 0);
        Pane.SetBounds(PaneBounds());
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_destroying && e.CloseReason is not (CloseReason.WindowsShutDown or CloseReason.ApplicationExitCall))
        {
            e.Cancel = true;
            CloseRequested?.Invoke();
        }
        base.OnFormClosing(e);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (IsHandleCreated)
        {
            Pane.SetBounds(PaneBounds());
        }
    }

    protected override void OnMove(EventArgs e)
    {
        base.OnMove(e);
        Pane.NotifyMoved();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        Pane.Focus();
    }

    protected override unsafe void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case NativeUi.WmNcCalcSize when m.WParam != 0:
                m.Result = 0;
                return;
            case NativeUi.WmNcHitTest:
            {
                int y = (short)((long)m.LParam >> 16) - Top;
                int strip = Strip();
                m.Result = y < strip ? NativeUi.HtTop : y >= Height - strip ? NativeUi.HtBottom : NativeUi.HtClient;
                return;
            }
            case NativeUi.WmGetMinMaxInfo:
            {
                float scale = NativeUi.GetDpiForWindow(m.HWnd) / 96f;
                var info = (NativeUi.MinMaxInfo*)m.LParam;
                int width = (int)MathF.Round(WidthDip * scale);
                info->MinTrackSize = new Point(width, (int)MathF.Round(MinHeightDip * scale));
                info->MaxTrackSize = new Point(width, (int)MathF.Round(MaxHeightDip * scale));
                m.Result = 0;
                return;
            }
            case NativeUi.WmDpiChanged:
            {
                var r = *(NativeUi.Rect*)m.LParam;
                NativeUi.SetBounds(Handle, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom));
                m.Result = 0;
                return;
            }
            case NativeUi.WmExitSizeMove:
                base.WndProc(ref m);
                HeightChanged?.Invoke(Height / DpiScale);
                return;
            default:
                base.WndProc(ref m);
                return;
        }
    }

    private int Strip() => (int)MathF.Round(ResizeStripDip * DpiScale);

    private Rectangle PaneBounds()
    {
        int strip = Strip();
        return new Rectangle(0, strip, Width, Math.Max(0, Height - 2 * strip));
    }
}
