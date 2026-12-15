using System.ComponentModel;

namespace WPods.Core;

public enum IdleReason
{
    None,
    UserDisconnected,
    AttachGaveUp,
}

public sealed record KnownDevice(
    ulong Address, string Name, string? ModelNumber, bool LinkUp, bool HasKeys, bool Attached, DeviceCapabilities Capabilities,
    IdleReason Idle, StemModes StemModes);

public sealed class ConnectionManager : IAsyncDisposable
{
    private static readonly TimeSpan DisconnectTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8),
    ];
    private static readonly TimeSpan SlowRetryDelay = TimeSpan.FromSeconds(30);
    private const int NoReportSessions = 3;
    private const int HandsFreeSettleMs = 10000;

    private readonly BluetoothLink _link = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<ulong, AttachRetry> _retries = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, byte> _retrying = new();
    private readonly Lock _idleLock = new();
    private readonly Dictionary<ulong, IdleReason> _idle = [];
    private readonly Dictionary<ulong, TaskCompletionSource> _linkDownWaits = [];
    private AapSession? _session;
    private AapSession? _reattaching;
    private long _retrySerial;
    private bool _disposed;

    public ConnectionManager(SettingsStore settings)
    {
        Settings = settings;
    }

    public SettingsStore Settings { get; }

    public AapSession? Session => Volatile.Read(ref _session);

    public AapSession? ShownSession => Session ?? Volatile.Read(ref _reattaching);

    public ulong LastUsed => Settings.LastUsed;

    public event Action<AapSession>? Attached;

    public event Action<AapSession>? Detached;

    public event Action<ulong, bool>? LinkChanged;

    public event Action? DevicesChanged;

    public event Action<ulong, Exception>? HandsFreeFailed;

    public event Action<ulong, bool>? HandsFreeChanging;

    public event Action<ulong, bool>? HdVoiceChanged;

    public void Start()
    {
        Log.Info("conn", $"start, lastUsed={Mac.Format(Settings.LastUsed)}");
        _link.LinkChanged += OnLinkChanged;
        _link.DevicesChanged += OnLinkDevicesChanged;
        _link.Start();
        CheckPairings();
        SeedHostSettings();
        DevicesChanged?.Invoke();
        _ = Task.Run(() => OnLinkAsync(0));
    }

    public List<KnownDevice> GetDevices()
    {
        AapSession? session = ShownSession;
        var list = new List<KnownDevice>();
        foreach (LinkDevice device in _link.Snapshot())
        {
            bool attached = session?.Address == device.Address;
            string? modelNumber = (attached ? session!.State.ModelNumber : null) ?? Settings.GetModel(device.Address)?.Number
                ?? Models.ModelNumberOf(device.ProductId);
            string name = attached ? session!.State.Name ?? device.Name : device.Name;
            DeviceCapabilities capabilities = attached
                ? session!.State.Capabilities
                : Settings.GetCapabilities(device.Address) | (Models.FromModelNumber(modelNumber)?.Capabilities ?? DeviceCapabilities.None);
            list.Add(new KnownDevice(
                device.Address, name, modelNumber, device.Up, Settings.HasKeys(device.Address), attached, capabilities,
                attached ? IdleReason.None : GetIdle(device.Address), Settings.GetStemModes(device.Address)));
        }
        return list;
    }

    public async Task<bool> ConnectAsync(ulong address)
    {
        Log.Info("conn", $"ConnectAsync {Mac.Format(address)}: waiting for gate");
        long waitStart = Environment.TickCount64;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Log.Info("conn", $"ConnectAsync {Mac.Format(address)}: gate after {Environment.TickCount64 - waitStart} ms, session={Describe(_session)}, linkUp={_link.IsUp(address)}");
            if (_disposed)
            {
                return false;
            }
            SetIdle(address, IdleReason.None, "user connect");
            if (_session?.Address == address)
            {
                Log.Info("conn", "ConnectAsync -> true (already attached)");
                return true;
            }
            if (!_link.IsUp(address))
            {
                Log.Info("conn", "ConnectAsync -> false (link not up)");
                return false;
            }
            if (_session is not null)
            {
                await DetachLocked("switch").ConfigureAwait(false);
            }
            bool attached = AttachLocked(address, "user", newSeries: true);
            Log.Info("conn", attached ? "ConnectAsync -> true" : "ConnectAsync -> false (retries continue)");
            return attached;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task FollowDefaultOutputAsync(ulong address)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_disposed)
            {
                await FollowLocked(address, "default output changed").ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DisconnectAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            return await DisconnectCoreAsync(done).ConfigureAwait(false);
        }
        finally
        {
            done.TrySetResult();
        }
    }

    public Task DisconnectFinished(ulong address) =>
        Volatile.Read(ref _pendingDisconnect) is { } p && p.Address == address ? p.Done : Task.CompletedTask;

    private sealed record PendingDisconnect(ulong Address, Task Done);

    private PendingDisconnect? _pendingDisconnect;

    private async Task<bool> DisconnectCoreAsync(TaskCompletionSource done)
    {
        ulong address;
        Task linkDown;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_session is not { } session)
            {
                Log.Info("conn", "DisconnectAsync -> false (no session)");
                return false;
            }
            address = session.Address;
            Log.Info("conn", $"DisconnectAsync {Mac.Format(address)}");
            Volatile.Write(ref _pendingDisconnect, new PendingDisconnect(address, done.Task));
            RemoveRetryLocked(address);
            linkDown = WaitForLinkDown(address);
            SetIdle(address, IdleReason.UserDisconnected, "user disconnect");
            await DetachLocked("user disconnect").ConfigureAwait(false);
            AttachOtherUpLocked(address);
        }
        finally
        {
            _gate.Release();
        }
        bool accepted = false;
        try
        {
            for (int attempt = 1; attempt <= 2 && _link.IsUp(address) && GetIdle(address) == IdleReason.UserDisconnected; attempt++)
            {
                int hr = await Task.Run(() => Native.wpn_bt_disconnect_audio(address)).ConfigureAwait(false);
                Log.Info("conn", $"DisconnectAsync {Mac.Format(address)}: disconnect audio attempt {attempt}/2 hr=0x{hr:X8}");
                if (hr < 0)
                {
                    continue;
                }
                accepted = true;
                try
                {
                    await linkDown.WaitAsync(DisconnectTimeout).ConfigureAwait(false);
                    break;
                }
                catch (TimeoutException)
                {
                    Log.Info("conn", $"DisconnectAsync {Mac.Format(address)}: link still up {DisconnectTimeout.TotalSeconds} s after attempt {attempt}");
                }
            }
        }
        finally
        {
            lock (_idleLock)
            {
                _linkDownWaits.Remove(address);
            }
        }
        bool linkUp = _link.IsUp(address);
        Log.Info("conn", $"DisconnectAsync {Mac.Format(address)}: final link {(linkUp ? "up" : "down")}, accepted by Windows={accepted}, idle={GetIdle(address)}");
        if (accepted || !linkUp)
        {
            return true;
        }
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (GetIdle(address) == IdleReason.UserDisconnected)
            {
                SetIdle(address, IdleReason.None, "disconnect failed");
                if (_session is null && _link.IsUp(address))
                {
                    AttachLocked(address, "disconnect failed", newSeries: true);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
        Log.Warn("conn", $"DisconnectAsync {Mac.Format(address)} -> false (both requests failed)");
        return false;
    }

    public async Task SetHostSettingsAsync(ulong address, HostSettings settings)
    {
        HostSettings previous = Settings.Get(address);
        bool hdVoice = HdVoiceOn(address, settings);
        bool handsFreeOff = settings.DisableHandsFree || hdVoice;
        bool handsFreeChanged = (previous.DisableHandsFree || HdVoiceOn(address, previous)) != handsFreeOff;
        Log.Info("conn", $"host settings {Mac.Format(address)}: disableHandsFree={settings.DisableHandsFree} hdVoice={settings.HdVoice} (runs {hdVoice}) lowLatency={settings.LowLatency} lowLatencyMic={settings.LowLatencyMic} micMode={settings.MicMode} duckPercent={settings.DuckPercent}");
        if (previous.HdVoice != settings.HdVoice)
        {
            HdVoiceChanged?.Invoke(address, hdVoice);
        }
        Settings.Set(address, settings);
        if (handsFreeChanged && Session?.Address == address)
        {
            if (handsFreeOff)
            {
                await ApplyHandsFreeAsync(address, disable: true).ConfigureAwait(false);
            }
            else
            {
                await ApplyHandsFreeAsync(address, disable: false, retries: 3, retryDelayMs: 1000).ConfigureAwait(false);
            }
        }
    }

    public bool HdVoiceOn(ulong address, HostSettings settings) =>
        settings.HdVoice && ServiceStatus.HdVoiceAllowed(Session is { } session && session.Address == address
            ? session.State.ModelNumber
            : Settings.GetModel(address)?.Number);

    public async ValueTask DisposeAsync()
    {
        Log.Info("conn", "dispose");
        _link.Dispose();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            _retries.Clear();
            _retrying.Clear();
            if (_session is not null)
            {
                await DetachLocked("exit").ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void OnLinkDevicesChanged()
    {
        DevicesChanged?.Invoke();
        _ = Task.Run(() =>
        {
            SeedHostSettings();
            if (CheckPairings())
            {
                DevicesChanged?.Invoke();
            }
        });
    }

    private void SeedHostSettings()
    {
        foreach (LinkDevice device in _link.Snapshot())
        {
            SeedHostSettings(device.Address, Settings.GetModel(device.Address)?.Number ?? Models.ModelNumberOf(device.ProductId));
        }
    }

    private void SeedHostSettings(ulong address, string? modelNumber)
    {
        if (Models.HasStereoMic(modelNumber))
        {
            return;
        }
        try
        {
            Settings.SetIfMissing(address, HostSettings.Default with { DisableHandsFree = false, MicMode = MicMode.WideSpectrum });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("conn", $"host settings of {Mac.Format(address)} not saved: {e.Message}");
        }
    }

    private bool CheckPairings()
    {
        bool cleared = false;
        foreach (LinkDevice device in _link.Snapshot())
        {
            cleared |= CheckPairing(device.Address);
        }
        return cleared;
    }

    private bool CheckPairing(ulong address)
    {
        if (Native.GetDeviceInstallDate(address) is not { } date)
        {
            Log.Info("conn", $"pairing date of {Mac.Format(address)}: not readable, unchanged");
            return false;
        }
        try
        {
            return Settings.SetPairingDate(address, date, stored => Native.HasDeviceEntryDated(address, stored));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("conn", $"pairing date not saved: {e.Message}");
            return false;
        }
    }

    private void OnLinkChanged(ulong address, bool up)
    {
        Log.Info("conn", $"link {Mac.Format(address)} {(up ? "up" : "down")}");
        if (!up)
        {
            lock (_idleLock)
            {
                if (_linkDownWaits.Remove(address, out TaskCompletionSource? wait))
                {
                    wait.TrySetResult();
                }
            }
        }
        LinkChanged?.Invoke(address, up);
        DevicesChanged?.Invoke();
        _ = Task.Run(() => OnLinkAsync(address));
    }

    private async Task OnLinkAsync(ulong address)
    {
        long waitStart = Environment.TickCount64;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }
            bool up = address != 0 && _link.IsUp(address);
            Log.Info("conn", $"link decision for {(address == 0 ? "startup" : Mac.Format(address))}: gate after {Environment.TickCount64 - waitStart} ms, linkUp now={(address == 0 ? "n/a" : up.ToString())}, session={Describe(_session)}");
            if (address != 0 && !up)
            {
                RemoveRetryLocked(address);
                SetIdle(address, IdleReason.None, "link down");
                if (_session?.Address == address)
                {
                    await DetachLocked("link down").ConfigureAwait(false);
                }
                AttachOtherUpLocked(address);
                return;
            }
            if (address != 0)
            {
                RemoveRetryLocked(address);
                if (GetIdle(address) == IdleReason.AttachGaveUp)
                {
                    SetIdle(address, IdleReason.None, "link up again");
                }
            }
            if (_session is { } current)
            {
                if (address != 0 && current.Address != address)
                {
                    int output = DefaultOutputWatcher.wpn_audio_is_default_output(address);
                    if (output == 1)
                    {
                        await FollowLocked(address, "link up as the default output").ConfigureAwait(false);
                        return;
                    }
                    Log.Info("follow", $"link up {Mac.Format(address)}: not the default output (result {output}), keeping session={Describe(current)}");
                }
                Log.Info("conn", "link decision: a session is attached, nothing to do");
                return;
            }
            ulong last = Settings.LastUsed;
            if (CanAutoAttach(last) && AttachLocked(last, address == 0 ? "startup last-used" : "link-up last-used", newSeries: false))
            {
                return;
            }
            ulong candidate = address != 0 ? address : _link.FirstUp();
            if (candidate != last && CanAutoAttach(candidate))
            {
                AttachLocked(candidate, address == 0 ? "startup first-up" : "link-up", newSeries: false);
            }
            else
            {
                Log.Info("conn", $"link decision: nothing more to attach (candidate={Mac.Format(candidate)} idle={GetIdle(candidate)}, lastUsed={Mac.Format(last)} idle={GetIdle(last)}, retry pending={_retries.ContainsKey(candidate) || _retries.ContainsKey(last)})");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task FollowLocked(ulong address, string why)
    {
        if (_session?.Address == address)
        {
            Log.Info("follow", $"{Mac.Format(address)} ({why}): already attached");
            return;
        }
        if (!_link.IsUp(address))
        {
            Log.Info("follow", $"{Mac.Format(address)} ({why}): link not up, keeping session={Describe(_session)}");
            return;
        }
        if (GetIdle(address) == IdleReason.UserDisconnected)
        {
            Log.Info("follow", $"{Mac.Format(address)} ({why}): user disconnected, keeping session={Describe(_session)}");
            return;
        }
        Log.Info("follow", $"{Mac.Format(address)} ({why}): switching from session={Describe(_session)}");
        if (_session is not null)
        {
            await DetachLocked("follow default output").ConfigureAwait(false);
        }
        AttachLocked(address, "follow default output", newSeries: true);
    }

    private bool CanAutoAttach(ulong address) => address != 0 && _link.IsUp(address) && GetIdle(address) == IdleReason.None;

    private bool CanRetry(ulong address) => _link.IsUp(address) && GetIdle(address) != IdleReason.UserDisconnected;

    public void OnCaseOpened(ulong address)
    {
        if (GetIdle(address) != IdleReason.None && _link.IsUp(address))
        {
            _ = Task.Run(() => ReleaseOnCaseOpenedAsync(address));
        }
    }

    private async Task ReleaseOnCaseOpenedAsync(ulong address)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || GetIdle(address) == IdleReason.None || !_link.IsUp(address))
            {
                return;
            }
            SetIdle(address, IdleReason.None, "lid opened or bud out of case");
        }
        finally
        {
            _gate.Release();
        }
        await OnLinkAsync(address).ConfigureAwait(false);
    }

    private bool AttachLocked(ulong address, string reason, bool newSeries)
    {
        if (newSeries)
        {
            RemoveRetryLocked(address);
        }
        if (TryAttachLocked(address, reason))
        {
            return true;
        }
        ScheduleRetryLocked(address);
        return false;
    }

    public bool IsRetrying(ulong address) => _retrying.ContainsKey(address);

    private void SetRetryLocked(ulong address, AttachRetry retry)
    {
        _retries[address] = retry;
        _retrying[address] = 0;
    }

    private void RemoveRetryLocked(ulong address)
    {
        _retries.Remove(address);
        _retrying.TryRemove(address, out _);
    }

    private void ScheduleRetryLocked(ulong address)
    {
        if (_disposed || !CanRetry(address))
        {
            RemoveRetryLocked(address);
            Log.Info("conn", $"attach {Mac.Format(address)}: no retry (linkUp={_link.IsUp(address)}, idle={GetIdle(address)})");
            return;
        }
        if (!_retries.TryGetValue(address, out AttachRetry? retry))
        {
            retry = new AttachRetry();
            SetRetryLocked(address, retry);
        }
        TimeSpan delay;
        if (retry.Attempts >= RetryDelays.Length)
        {
            if (GetIdle(address) != IdleReason.AttachGaveUp)
            {
                Log.Warn("conn", $"attach {Mac.Format(address)}: all {RetryDelays.Length} fast retries failed with the link up; retrying every {SlowRetryDelay.TotalSeconds} s");
                SetIdle(address, IdleReason.AttachGaveUp, "retries exhausted");
                AttachOtherUpLocked(address);
            }
            delay = SlowRetryDelay;
        }
        else
        {
            delay = RetryDelays[retry.Attempts++];
        }
        retry.Serial = ++_retrySerial;
        Log.Info("conn", $"attach {Mac.Format(address)}: retry {retry.Attempts}/{RetryDelays.Length} in {delay.TotalMilliseconds} ms");
        _ = RetryAsync(address, retry.Serial, delay);
    }

    private async Task RetryAsync(ulong address, long serial, TimeSpan delay)
    {
        await Task.Delay(delay).ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_retries.TryGetValue(address, out AttachRetry? retry) || retry.Serial != serial)
            {
                Log.Info("conn", $"attach {Mac.Format(address)}: retry superseded");
                return;
            }
            string reason = $"retry {retry.Attempts}/{RetryDelays.Length}";
            if (_session is not null)
            {
                Log.Info("conn", $"attach {Mac.Format(address)}: {reason} skipped, session={Describe(_session)}");
                return;
            }
            if (_disposed || !CanRetry(address))
            {
                Log.Info("conn", $"attach {Mac.Format(address)}: {reason} stopped (linkUp={_link.IsUp(address)}, idle={GetIdle(address)})");
                RemoveRetryLocked(address);
                return;
            }
            if (!TryAttachLocked(address, reason))
            {
                ScheduleRetryLocked(address);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool TryAttachLocked(ulong address, string reason)
    {
        if (_disposed)
        {
            return false;
        }
        if (!_link.IsListed(address))
        {
            Log.Warn("conn", $"attach {Mac.Format(address)} ({reason}): no AAP service device");
            return false;
        }
        if (ServicePipes.OpenAap(address, out int error) is not { } stream)
        {
            Log.Warn("conn", $"attach {Mac.Format(address)} ({reason}): open failed, Win32 error {error}, linkUp={_link.IsUp(address)}");
            if (error == Native.ErrorDeviceNotConnected)
            {
                _link.Recheck(address);
            }
            return false;
        }
        Log.Info("conn", $"attach {Mac.Format(address)} ({reason}): opened");
        CheckPairing(address);
        var session = new AapSession(address, stream, Settings, _link.ProductId(address));
        SeedHostSettings(address, session.State.ModelNumber);
        if (_reattaching is { } previous && previous.Address == address)
        {
            session.CarryOver(previous);
        }
        session.Changed += change =>
        {
            if ((change & DeviceChange.Identity) != 0)
            {
                SaveModel(session);
            }
            if ((change & (DeviceChange.Identity | DeviceChange.Keys | DeviceChange.Capabilities)) != 0)
            {
                DevicesChanged?.Invoke();
            }
        };
        Volatile.Write(ref _session, session);
        try
        {
            Settings.LastUsed = address;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("conn", $"lastUsed not saved: {e.Message}");
        }
        SetIdle(address, IdleReason.None, "attached");
        Attached?.Invoke(session);
        session.Start();
        _ = WatchAsync(session);
        _ = ApplyHandsFreeOnAttachAsync(address);
        DevicesChanged?.Invoke();
        return true;
    }

    private async Task DetachLocked(string reason)
    {
        AapSession session = _session!;
        Log.Info("conn", $"detach {Mac.Format(session.Address)} ({reason}), status={session.State.Status}");
        Volatile.Write(ref _session, null);
        if (session.State.InitialReportDone && _retries.TryGetValue(session.Address, out AttachRetry? retry))
        {
            retry.NoReports = 0;
        }
        await session.DisposeAsync().ConfigureAwait(false);
        Detached?.Invoke(session);
        DevicesChanged?.Invoke();
    }

    private async Task WatchAsync(AapSession session)
    {
        SessionEnd end = await session.Completion.ConfigureAwait(false);
        ulong address = session.Address;
        Log.Info("conn", $"session {Mac.Format(address)} ended: {end}, status={session.State.Status}");
        if (end == SessionEnd.Closed)
        {
            return;
        }
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_session != session)
            {
                Log.Info("conn", "session end: already detached");
                return;
            }
            bool ready = session.State.Status == SessionStatus.Ready;
            bool reattach = end == SessionEnd.NoInitialReport && CanAutoAttach(address);
            if (reattach)
            {
                Volatile.Write(ref _reattaching, session);
            }
            await DetachLocked(end switch
            {
                SessionEnd.LinkLost => "read error 1167",
                SessionEnd.NoInitialReport => "no initial report",
                _ => "read error",
            }).ConfigureAwait(false);
            if (reattach)
            {
                ReattachAfterNoReportLocked(address);
                return;
            }
            if (CanAutoAttach(address))
            {
                Log.Info("conn", $"session end with the link still up (end={end}, wasReady={ready}): retrying attach");
                if (ready)
                {
                    RemoveRetryLocked(address);
                }
                ScheduleRetryLocked(address);
                return;
            }
            Log.Info("conn", $"session end: no retry (linkUp={_link.IsUp(address)}, idle={GetIdle(address)}), trying other pairs");
            AttachOtherUpLocked(address);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ReattachAfterNoReportLocked(ulong address)
    {
        if (!_retries.TryGetValue(address, out AttachRetry? retry))
        {
            retry = new AttachRetry();
            SetRetryLocked(address, retry);
        }
        if (++retry.NoReports >= NoReportSessions)
        {
            Log.Warn("conn", $"attach {Mac.Format(address)}: no initial report in {NoReportSessions} sessions in a row; giving up");
            Volatile.Write(ref _reattaching, null);
            RemoveRetryLocked(address);
            SetIdle(address, IdleReason.AttachGaveUp, "no initial report");
            AttachOtherUpLocked(address);
            return;
        }
        bool attached = AttachLocked(address, $"no initial report, session {retry.NoReports + 1}/{NoReportSessions}", newSeries: false);
        Volatile.Write(ref _reattaching, null);
        if (!attached)
        {
            DevicesChanged?.Invoke();
        }
    }

    private void AttachOtherUpLocked(ulong excluded)
    {
        if (_session is not null || _disposed)
        {
            return;
        }
        ulong last = Settings.LastUsed;
        if (last != excluded && CanAutoAttach(last) && AttachLocked(last, "fallback last-used", newSeries: true))
        {
            return;
        }
        foreach (LinkDevice device in _link.Snapshot())
        {
            if (device.Address != excluded && device.Address != last && CanAutoAttach(device.Address)
                && AttachLocked(device.Address, "fallback", newSeries: true))
            {
                return;
            }
        }
        Log.Info("conn", $"fallback: no other pair to attach (excluded {Mac.Format(excluded)})");
    }

    private void SaveModel(AapSession session)
    {
        if (session.State.ModelNumber is not { } number || session.State.ModelName is not { } name)
        {
            return;
        }
        try
        {
            Settings.SetModel(session.Address, new DeviceModel(number, name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("conn", $"model not saved: {e.Message}");
        }
    }

    private async Task ApplyHandsFreeOnAttachAsync(ulong address)
    {
        bool changing = false;
        AapSession? session = Session;
        HostSettings settings = Settings.Get(address);
        bool hdVoice = HdVoiceOn(address, settings);
        HdVoiceChanged?.Invoke(address, hdVoice);
        bool disable = settings.DisableHandsFree || hdVoice;
        try
        {
            if (disable && await Task.Run(() => HandsFree.IsEnabled(address)).ConfigureAwait(false))
            {
                Log.Info("conn", $"hands-free {Mac.Format(address)}: on in Windows, turned off once its audio is set up");
                do
                {
                    await Task.Delay(HandsFreeSettleMs).ConfigureAwait(false);
                }
                while (Session == session && session?.CallAudio == true);
                settings = Settings.Get(address);
                if (Session != session || !(settings.DisableHandsFree || HdVoiceOn(address, settings)))
                {
                    return;
                }
            }
            await ApplyHandsFreeAsync(address, disable, () =>
            {
                if (!changing)
                {
                    changing = true;
                    HandsFreeChanging?.Invoke(address, true);
                }
            }).ConfigureAwait(false);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            Log.Warn("conn", $"hands-free on attach failed: {e.Message}");
            HandsFreeFailed?.Invoke(address, e);
        }
        finally
        {
            if (changing)
            {
                HandsFreeChanging?.Invoke(address, false);
            }
        }
    }

    private static async Task ApplyHandsFreeAsync(ulong address, bool disable, Action? changing = null, int retries = 1, int retryDelayMs = 750)
    {
        Log.Info("conn", $"hands-free {Mac.Format(address)}: {(disable ? "disable" : "enable")}");
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await Task.Run(() => HandsFree.SetEnabled(address, !disable, changing)).ConfigureAwait(false);
                break;
            }
            catch (Win32Exception e) when (attempt <= retries
                && e.NativeErrorCode is Native.ErrorServiceDoesNotExist or Native.ErrorNotFound or Native.ErrorInvalidParameter)
            {
                Log.Info("conn", $"hands-free: error {e.NativeErrorCode}, retry {attempt}/{retries} in {retryDelayMs} ms");
                await Task.Delay(retryDelayMs).ConfigureAwait(false);
            }
        }
        Log.Info("conn", "hands-free applied");
    }

    private IdleReason GetIdle(ulong address)
    {
        lock (_idleLock)
        {
            return _idle.GetValueOrDefault(address);
        }
    }

    private void SetIdle(ulong address, IdleReason reason, string why)
    {
        IdleReason previous;
        lock (_idleLock)
        {
            previous = _idle.GetValueOrDefault(address);
            if (previous == reason)
            {
                return;
            }
            if (reason == IdleReason.None)
            {
                _idle.Remove(address);
            }
            else
            {
                _idle[address] = reason;
            }
        }
        Log.Info("conn", $"{Mac.Format(address)}: idle {previous} -> {reason} ({why})");
        DevicesChanged?.Invoke();
    }

    private Task WaitForLinkDown(ulong address)
    {
        lock (_idleLock)
        {
            if (!_linkDownWaits.TryGetValue(address, out TaskCompletionSource? wait))
            {
                wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _linkDownWaits[address] = wait;
            }
            return wait.Task;
        }
    }

    private static string Describe(AapSession? session) => session is null ? "none" : Mac.Format(session.Address);

    private sealed class AttachRetry
    {
        public int Attempts { get; set; }
        public int NoReports { get; set; }
        public long Serial { get; set; }
    }
}
