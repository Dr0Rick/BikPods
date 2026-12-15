using WPods.Audio;
using WPods.Core;

namespace WPods.Ui;

/// <summary>
/// Switching between this PC and an iPhone (experimental): sound starting here brings the AirPods here, and this PC
/// lets go as soon as the AirPods report that the other device plays. The service makes both connections possible
/// (its DeviceIdentity); <see cref="AutoSwitchPolicy"/> decides when sound here counts.
/// </summary>
internal sealed partial class TrayApp
{
    private const int MeterMs = 100;
    // Sound heard this recently still goes on: one reading alone may fall into a gap.
    private const int StillLoudMs = 500;
    // When the take-over is checked: after the tracker's claim.
    private const int TakeOverCheckMs = 2600;

    private readonly AutoSwitchPolicy _switchPolicy = new();
    private readonly Lock _switchLock = new();
    private System.Threading.Timer? _meterTimer;
    private int _metering;
    private int _pausing;
    private bool _armPolicy;
    private long _loudAt;
    // Under _switchLock.
    private AapSession? _switchSession;
    private AutoSwitchTracker? _tracker;
    private ulong _selfAddress;
    // Sound here is connecting the AirPods: the session that follows starts claimed.
    private bool _claimNext;
    // The user pressed Disconnect: sound here does not bring the AirPods back until they were connected again.
    private bool _releasedByUser;

    private void StartAutoSwitch()
    {
        _connections.Attached += OnSwitchAttached;
        _connections.Detached += OnSwitchDetached;
        _meterTimer = new System.Threading.Timer(static s => ((TrayApp)s!).OnMeter(), this, Timeout.Infinite, Timeout.Infinite);
        ApplyAutoSwitch();
    }

    private void SetAutoSwitch(bool on)
    {
        SavePrefs(_prefs with { AutoSwitch = on });
        ApplyAutoSwitch();
        // The AirPods ask who this PC is only when they connect. Not during a call or recording: used from the next connection then.
        if (_connections.Session is { } session && !_mic.Capturing)
        {
            Log.Info("switch", $"reconnecting {Mac.Format(session.Address)} to apply the change");
            Disconnect(session.Address, reconnect: true);
        }
    }

    private void ApplyAutoSwitch()
    {
        bool on = _prefs.AutoSwitch;
        Log.Info("switch", on ? "on" : "off");
        _service.SetAutoSwitch(on);
        _meterTimer!.Change(on ? MeterMs : Timeout.Infinite, on ? MeterMs : Timeout.Infinite);
    }

    private void OnSwitchAttached(AapSession session)
    {
        ulong self = _prefs.AutoSwitch ? Native.GetRadioAddress() : 0;
        lock (_switchLock)
        {
            _switchSession = session;
            _selfAddress = self;
            // Without this PC's address the other device cannot be told from it.
            _tracker = self == 0 ? null : new AutoSwitchTracker(self);
            if (_claimNext)
            {
                _tracker?.Claim(Environment.TickCount64);
            }
            _releasedByUser = false;
        }
        if (_prefs.AutoSwitch)
        {
            Log.Info("switch", $"attached, this PC is {Mac.Format(self)}");
        }
        session.PacketReceived += OnSwitchPacket;
    }

    private void OnSwitchDetached(AapSession session)
    {
        session.PacketReceived -= OnSwitchPacket;
        bool taken;
        lock (_switchLock)
        {
            if (_switchSession != session)
            {
                return;
            }
            taken = _tracker?.DroppedForOther(Environment.TickCount64) == true;
            _switchSession = null;
            _tracker = null;
        }
        if (taken && _prefs.AutoSwitch)
        {
            PauseHere("the AirPods dropped this PC for another device");
        }
    }

    // Read loop of the session: only follows the messages and queues what to do.
    private void OnSwitchPacket(ReadOnlySpan<byte> packet)
    {
        if (!_prefs.AutoSwitch)
        {
            return;
        }
        List<SwitchStep> steps;
        AapSession? session;
        lock (_switchLock)
        {
            if (_tracker is not { } tracker)
            {
                return;
            }
            session = _switchSession;
            steps = tracker.OnPacket(Environment.TickCount64, packet);
        }
        if (SmartRouting.Source(packet) is { } source)
        {
            Log.Info("switch", $"audio source {Mac.Format(source.Address)}, bits 0x{source.Bits:X2}");
        }
        else if (SmartRouting.OwnershipReport(packet) is { } owns)
        {
            Log.Info("switch", $"ownership: {(owns ? "this PC" : "the other device")}");
        }
        foreach (SwitchStep step in steps)
        {
            Run(session, step);
        }
    }

    private void Run(AapSession? session, SwitchStep step)
    {
        Log.Info("switch", $"{step.Action}: {step.Why} ({Mac.Format(step.Device)})");
        switch (step.Action)
        {
            case SwitchAction.Introduce:
                Send(session, SmartRouting.MediaInfo(_selfAddress, step.Device, playing: false), SmartRouting.Introduce(_selfAddress, step.Device));
                break;
            case SwitchAction.LetGo:
                Send(session, SmartRouting.Ownership(false));
                PauseHere(step.Why);
                break;
            case SwitchAction.Pause:
                PauseHere(step.Why);
                break;
            case SwitchAction.TakeOver:
                SendTakeOver(session, step.Device);
                break;
        }
    }

    // Several reasons can come together (audio source, take-over message, ownership): one run covers them.
    private void PauseHere(string why)
    {
        if (Interlocked.Exchange(ref _pausing, 1) != 0)
        {
            return;
        }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                long lastSound = Environment.TickCount64 - Volatile.Read(ref _loudAt);
                bool playing = EarPause.MediaPlaying();
                int paused = EarPause.PauseForOtherDevice(PlaysHere);
                // Sound that goes on now comes from something without media controls (a game, for example): it must not
                // count as a new start, or it would take the AirPods straight back.
                bool still = !PlaysHere() && Environment.TickCount64 - Volatile.Read(ref _loudAt) < StillLoudMs;
                if (!still && !EarPause.MediaPlaying())
                {
                    Volatile.Write(ref _armPolicy, true);
                }
                Log.Info("switch", $"{why}: paused {paused} session(s) here (a player was playing: {playing}, last sound {lastSound} ms before){(still ? "; something without media controls still plays" : "")}");
            }
            catch (Exception e)
            {
                // On a pool thread an exception would end the app.
                Log.Error("switch", "pausing failed", e);
            }
            finally
            {
                Volatile.Write(ref _pausing, 0);
            }
        });
    }

    // The AirPods came back to this PC.
    private bool PlaysHere()
    {
        lock (_switchLock)
        {
            return _tracker?.PlaysHere == true;
        }
    }

    private static void Send(AapSession? session, params byte[][] packets)
    {
        if (session is null)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            foreach (byte[] packet in packets)
            {
                if (!await session.WriteAsync(packet).ConfigureAwait(false))
                {
                    return;
                }
            }
        });
    }

    // Thread pool, one at a time.
    private void OnMeter()
    {
        if (Interlocked.Exchange(ref _metering, 1) != 0)
        {
            return;
        }
        try
        {
            float peak = OutputMeter.Peak();
            if (peak >= AutoSwitchPolicy.Threshold)
            {
                Volatile.Write(ref _loudAt, Environment.TickCount64);
            }
            AutoSwitchSituation situation = Situation(out ulong pair, out bool released);
            if (Interlocked.Exchange(ref _armPolicy, false))
            {
                _switchPolicy.Arm();
            }
            switch (_switchPolicy.Sample(Environment.TickCount64, peak, EarPause.MediaPlaying, situation))
            {
                case AutoSwitchAction.Connect when pair != 0 && !released:
                    _ui.Post(_ => ConnectForSound(pair), null);
                    break;
                case AutoSwitchAction.TakeOver:
                    TakeOver();
                    break;
            }
        }
        catch (Exception e)
        {
            // On the timer's thread an exception would end the app.
            Log.Error("switch", "reading the sound level failed", e);
        }
        finally
        {
            Volatile.Write(ref _metering, 0);
        }
    }

    private AutoSwitchSituation Situation(out ulong pair, out bool released)
    {
        pair = _settings.LastUsed;
        lock (_switchLock)
        {
            released = _releasedByUser;
            if (_switchSession is { } session)
            {
                bool inEar = session.State.PrimaryEar == EarStatus.InEar || session.State.SecondaryEar == EarStatus.InEar;
                return _tracker is { } tracker
                    ? new AutoSwitchSituation(Connected: true, !tracker.Owns || tracker.OtherPlays, tracker.OtherInCall, inEar)
                    {
                        OtherStopped = tracker.OtherStopped(Environment.TickCount64),
                    }
                    : new AutoSwitchSituation(Connected: true, OtherPlaying: false, OtherInCall: false, inEar);
            }
        }
        (bool ear, bool call) = _nearby.Elsewhere(pair);
        return new AutoSwitchSituation(Connected: false, OtherPlaying: false, call, ear);
    }

    private async void ConnectForSound(ulong address)
    {
        if (_exiting || _connections.Session is not null || _connecting.Contains(address))
        {
            return;
        }
        Log.Info("switch", $"sound here: connecting {Mac.Format(address)}");
        lock (_switchLock)
        {
            _claimNext = true;
        }
        string? failure;
        try
        {
            failure = await ConnectCoreAsync(address);
        }
        finally
        {
            lock (_switchLock)
            {
                _claimNext = false;
            }
        }
        Log.Info("switch", $"sound here: {failure ?? "connected"}");
        if (failure is null && _connections.Session is { } session)
        {
            _ = CheckTakeOverAsync(session, reconnect: false);
        }
    }

    private void TakeOver()
    {
        AapSession? session;
        ulong other;
        lock (_switchLock)
        {
            if (_switchSession is null || _tracker is not { } tracker)
            {
                return;
            }
            session = _switchSession;
            other = tracker.Other;
            tracker.Claim(Environment.TickCount64);
        }
        Log.Info("switch", $"sound here: taking the audio over from {(other == 0 ? "nobody" : Mac.Format(other))}");
        SendTakeOver(session, other);
        _ = CheckTakeOverAsync(session, reconnect: true);
    }

    private void SendTakeOver(AapSession? session, ulong other)
    {
        if (other == 0)
        {
            Send(session, SmartRouting.Ownership(true));
            return;
        }
        Send(session, SmartRouting.Ownership(true), SmartRouting.MediaInfo(_selfAddress, other, playing: true), SmartRouting.ShowBanner(other),
            SmartRouting.TakeOver(other));
    }

    private async Task CheckTakeOverAsync(AapSession session, bool reconnect)
    {
        await Task.Delay(TakeOverCheckMs).ConfigureAwait(false);
        SwitchStep? step;
        lock (_switchLock)
        {
            if (_switchSession != session || _tracker is not { } tracker)
            {
                return;
            }
            step = tracker.AfterClaim(Environment.TickCount64);
        }
        switch (step)
        {
            case null:
                Log.Info("switch", "this PC plays in the AirPods now");
                break;
            case { Action: SwitchAction.LetGo } back:
                Run(session, back);
                break;
            // Not when nothing can be heard any more, or when a new connection would cut a recording.
            case { } silent when reconnect && Environment.TickCount64 - Volatile.Read(ref _loudAt) <= 1000 && !_mic.Capturing:
                Log.Warn("switch", $"{silent.Why}: connecting again");
                _ui.Post(_ => Disconnect(session.Address, reconnect: true), null);
                break;
        }
    }
}
