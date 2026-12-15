using System.ComponentModel;
using System.Net.Sockets;
using Microsoft.Win32;

namespace WPods.Service;

internal sealed class Engine
{
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan HealthySession = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan VirtualAdapterCheck = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ResumeWatch = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan UnansweredLimit = TimeSpan.FromSeconds(3);
    private const ushort RealtekManufacturer = 0x005D;

    private readonly HciProxy _hci = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly ManualResetEventSlim _retry = new();
    private readonly ManualResetEventSlim _running = new();
    private readonly Lock _lock = new();
    private readonly Lock _bindLock = new();
    private Timer? _unusedTimer;
    private readonly StatusPipeServer _status;
    private readonly MicPipeServer _micPipe;
    private readonly AapPipeServer _aapPipe;
    private readonly AutoResetEvent _micChanged = new(false);
    private UsbIpServer? _server;
    private Thread? _supervisor;
    private Thread? _micThread;
    private ServiceState _state = ServiceState.Starting;
    private string _detail = "";
    private MicDevice? _mic;
    private TcpClient? _micClient;
    private int _micPort;
    private int _busIds;
    private bool _relaunched;
    private bool _suspended;
    private volatile bool _resumeRestart;
    private volatile bool _virtualAdapterFailed;
    private RadioLink? _link;
    private IDisposable? _removedWatch;
    private readonly Queue<DateTime> _adapterResets = new();
    private const int MaxAdapterResets = 3;
    private static readonly TimeSpan AdapterResetWindow = TimeSpan.FromHours(24);
    private (ulong Address, string Name, bool Hd)? _micWanted;

    public Engine()
    {
        _hci.HdVoiceOn = HdVoiceOn;
        _hci.AppleIdentity = AutoSwitchOn;
        _hci.AclChanged += address => ThreadPool.QueueUserWorkItem(_ => OnAclChanged(address));
        _status = new StatusPipeServer(this);
        _micPipe = new MicPipeServer(this);
        _aapPipe = new AapPipeServer(_hci);
        if (Registry.LocalMachine.OpenSubKey(RadioDriver.StateKey) is { } key)
        {
            using (key)
            {
                if (key.GetValue("MicAddress") is long address && key.GetValue("MicName") is string name)
                {
                    _micWanted = ((ulong)address, name, key.GetValue("MicHd") is 1);
                }
            }
        }
    }

    public (ServiceState State, string Detail) State
    {
        get
        {
            lock (_lock)
            {
                return (_state, _detail);
            }
        }
    }

    public bool MicCapturing => Volatile.Read(ref _mic)?.Capturing ?? false;

    public static bool GuardTripped
    {
        get => Registry.LocalMachine.OpenSubKey(RadioDriver.StateKey)?.GetValue("GuardTripped") is int v && v == 1;
        set
        {
            using RegistryKey key = Registry.LocalMachine.CreateSubKey(RadioDriver.StateKey);
            key.SetValue("GuardTripped", value ? 1 : 0, RegistryValueKind.DWord);
        }
    }

    public static bool Uninstalling
    {
        get => Registry.LocalMachine.OpenSubKey(RadioDriver.StateKey)?.GetValue("Uninstalling") is int v && v == 1;
        set
        {
            using RegistryKey key = Registry.LocalMachine.CreateSubKey(RadioDriver.StateKey);
            key.SetValue("Uninstalling", value ? 1 : 0, RegistryValueKind.DWord);
        }
    }

    public static bool WaitsForRestart
    {
        get => Registry.LocalMachine.OpenSubKey(RadioDriver.StateKey)?.GetValue("WaitsForRestart") is int v && v == 1;
        set
        {
            using RegistryKey key = Registry.LocalMachine.CreateSubKey(RadioDriver.StateKey);
            key.SetValue("WaitsForRestart", value ? 1 : 0, RegistryValueKind.DWord);
        }
    }

    public static bool RestoreNative()
    {
        bool restored = RestoreOthers(keep: RadioDriver.StoredInstance);
        if (RadioDriver.StoredInstance is not { } id)
        {
            return restored;
        }
        if (!RadioDriver.IsPresent(id))
        {
            return GiveBackUnplugged(id) && restored;
        }
        if (Uninstalling)
        {
            int forgotten = 0;
            foreach (string other in RadioDriver.OtherInstances(id))
            {
                for (int i = 0; i < 50 && RadioDriver.IsPresent(other); i++)
                {
                    Thread.Sleep(100);
                }
                forgotten += RadioDriver.ForgetHiddenSubtree(other, includeRoot: false, audioOnly: true);
            }
            MicDevice.ForgetAllDevnodes();
            Log.Info("radio", $"forgot {forgotten} hidden audio device nodes of the virtual adapter");
        }
        if (!RadioDriver.IsOnWinUsb(id))
        {
            return restored;
        }
        try
        {
            int carried = RadioDriver.CarryLeDeviceIds();
            if (carried > 0)
            {
                Log.Info("radio", $"stored the Device ID of {carried} LE devices paired on the virtual adapter");
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            Log.Warn("radio", $"Device IDs of LE devices not stored: {e.Message}");
        }
        try
        {
            if (RadioDriver.RestoreNative(id) || Uninstalling)
            {
                RadioDriver.CyclePort(id);
            }
            return restored;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            Log.Error("radio", "restoring the native driver failed", e);
            return false;
        }
    }

    private static bool RestoreOthers(string? keep)
    {
        bool restored = true;
        foreach (string bound in RadioDriver.BoundInstances)
        {
            if (bound.Equals(keep, StringComparison.OrdinalIgnoreCase) || !RadioDriver.BoundToWinUsb(bound))
            {
                continue;
            }
            if (!RadioDriver.IsPresent(bound))
            {
                restored &= GiveBackUnplugged(bound);
                continue;
            }
            try
            {
                if (RadioDriver.RestoreNative(bound))
                {
                    RadioDriver.CyclePort(bound);
                }
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException)
            {
                Log.Error("radio", $"restoring the native driver on {bound} failed", e);
                restored = false;
            }
        }
        return restored;
    }

    private static bool GiveBackUnplugged(string id)
    {
        if (!RadioDriver.BoundToWinUsb(id))
        {
            return true;
        }
        if (!Uninstalling)
        {
            return false;
        }
        if (RadioDriver.MarkForReinstall(id))
        {
            Log.Info("radio", $"{id} is unplugged: Windows installs its native driver again when it is plugged in");
            return true;
        }
        Log.Warn("radio", $"{id} is unplugged and still on WinUSB, and could not be marked for its native driver");
        return false;
    }

    private void RestoreUnused()
    {
        lock (_bindLock)
        {
            if (_stop.IsCancellationRequested)
            {
                return;
            }
            string? keep = GuardTripped || !UsbIpServer.ClientInstalled ? null : RadioDriver.StoredInstance;
            if (keep is not null && !RadioDriver.IsPresent(keep))
            {
                return;
            }
            RestoreOthers(keep);
        }
    }

    public Updater? Updater { get; private set; }

    public static bool KeepAdapterOnStop
    {
        get => Registry.LocalMachine.OpenSubKey(RadioDriver.StateKey)?.GetValue("KeepAdapterOnStop") is int v && v == 1;
        set
        {
            using RegistryKey key = Registry.LocalMachine.CreateSubKey(RadioDriver.StateKey);
            key.SetValue("KeepAdapterOnStop", value ? 1 : 0, RegistryValueKind.DWord);
        }
    }

    public void Start()
    {
        KeepAdapterOnStop = false;
        WaitsForRestart = false;
        WPods.Service.Updater.ProtectDataFolder();
        _ = _status.RunAsync(_stop.Token);
        if (WPods.Service.Updater.InstallStagedAtStart(() =>
        {
            if (!_stop.IsCancellationRequested)
            {
                StartRunning();
            }
        }))
        {
            SetState(ServiceState.Updating, "installing an update");
            return;
        }
        StartRunning();
    }

    private void StartRunning()
    {
        Updater = new Updater(_status.BroadcastUpdate);
        _removedWatch = RadioDriver.WatchRemovedBluetoothDevices(id =>
        {
            int forgotten = RadioDriver.ForgetTwinsOfRemoved(id);
            if (forgotten > 0)
            {
                Log.Info("radio", $"{id} was removed: forgot {forgotten} hidden nodes of the same device");
            }
        });
        _ = _micPipe.RunAsync(_stop.Token);
        _ = _aapPipe.RunAsync(_stop.Token);
        _supervisor = new Thread(Supervise) { IsBackground = true, Name = "supervisor" };
        _supervisor.Start();
        _micThread = new Thread(ServeMic) { IsBackground = true, Name = "mic" };
        _micThread.Start();
        _unusedTimer = new Timer(_ => RestoreUnused(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public void Stop(bool restoreNative)
    {
        _unusedTimer?.Dispose();
        _removedWatch?.Dispose();
        _stop.Cancel();
        DetachMic();
        _micChanged.Set();
        _supervisor?.Join(10000);
        _micThread?.Join(5000);
        _server?.Dispose();
        Updater?.Dispose();
        if (restoreNative)
        {
            RestoreNative();
        }
    }

    public void OnSuspend()
    {
        Log.Info("engine", "going to sleep");
        Volatile.Write(ref _suspended, true);
    }

    public void OnResume()
    {
        if (!Interlocked.Exchange(ref _suspended, false))
        {
            return;
        }
        if (Volatile.Read(ref _link) is not { } watched)
        {
            Log.Info("engine", "resumed from sleep: no session running");
            return;
        }
        if (_hci.Manufacturer == RealtekManufacturer)
        {
            Log.Info("engine", "resumed from sleep: Realtek adapter, plugging the virtual adapter in again");
            _resumeRestart = true;
            watched.Dispose();
            return;
        }
        Log.Info("engine", $"resumed from sleep: watching the adapter for {ResumeWatch.TotalSeconds:F0} s");
        long until = Environment.TickCount64 + (long)ResumeWatch.TotalMilliseconds;
        string? trouble = null;
        void OnTrouble(string reason) => Volatile.Write(ref trouble, reason);
        _hci.ControllerTrouble += OnTrouble;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                while (Environment.TickCount64 < until && !_stop.IsCancellationRequested && Volatile.Read(ref _link) == watched)
                {
                    string? reason = Volatile.Read(ref trouble)
                        ?? (_hci.UnansweredMs > UnansweredLimit.TotalMilliseconds ? $"a command unanswered for {_hci.UnansweredMs} ms" : null);
                    if (reason is not null)
                    {
                        Log.Info("engine", $"after the wake: {reason}: plugging the virtual adapter in again");
                        _resumeRestart = true;
                        watched.Dispose();
                        return;
                    }
                    Thread.Sleep(250);
                }
                Log.Info("engine", Volatile.Read(ref _link) == watched ? "after the wake: the adapter kept its state" : "after the wake: the session ended");
            }
            finally
            {
                _hci.ControllerTrouble -= OnTrouble;
            }
        });
    }

    public void AppStarted()
    {
        if (MicCapturing || _hci.CallAudioActive)
        {
            Log.Info("update", "app started during a recording or call: a downloaded update waits for the next start");
            return;
        }
        Updater?.AppStarted();
    }

    public void Retry()
    {
        Log.Info("engine", "retry requested");
        _retry.Set();
    }

    public void SetMic(ulong address, string name, bool reported, bool hd)
    {
        if (address == 0)
        {
            ClearMic();
            return;
        }
        if (!reported && KnownMicName(address) is { } known)
        {
            name = known;
        }
        bool sameMic;
        lock (_lock)
        {
            if (_micWanted is { } w && w.Address == address && w.Name == name && w.Hd == hd)
            {
                return;
            }
            sameMic = _micWanted is { } old && old.Address == address;
            Log.Info("mic", $"pair {address:X12} \"{name}\"{(reported ? "" : " (Windows name)")}{(hd ? ", HD voice" : "")}");
            _micWanted = (address, name, hd);
            using RegistryKey key = Registry.LocalMachine.CreateSubKey(RadioDriver.StateKey);
            key.SetValue("MicAddress", (long)address, RegistryValueKind.QWord);
            key.SetValue("MicName", name);
            if (hd)
            {
                key.SetValue("MicHd", 1, RegistryValueKind.DWord);
            }
            else
            {
                key.DeleteValue("MicHd", throwOnMissingValue: false);
            }
        }
        if (sameMic && MicCapturing)
        {
            Log.Info("mic", "rename waits until the recording stops");
            return;
        }
        DetachMic();
        _micChanged.Set();
    }

    private const string HdVoiceKey = RadioDriver.StateKey + @"\HdVoice";

    public static bool HdVoiceOn(ulong address)
    {
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(HdVoiceKey);
        return key?.GetValue($"{address:X12}") is 1;
    }

    public static bool AutoSwitchOn => Registry.LocalMachine.OpenSubKey(RadioDriver.StateKey)?.GetValue("AutoSwitch") is 1;

    public Task SimulateTakeOverAsync(TimeSpan hold) => _hci.SimulateTakeOverAsync(hold);

    public void SetAutoSwitch(bool on)
    {
        if (AutoSwitchOn == on)
        {
            return;
        }
        using (RegistryKey key = Registry.LocalMachine.CreateSubKey(RadioDriver.StateKey))
        {
            key.SetValue("AutoSwitch", on ? 1 : 0, RegistryValueKind.DWord);
        }
        _hci.AppleIdentity = on;
        Log.Info("did", $"switching with an iPhone {(on ? "on" : "off")}; used from the AirPods' next connection on");
    }

    public void SetHdVoice(ulong address, bool on)
    {
        if (HdVoiceOn(address) == on)
        {
            return;
        }
        using (RegistryKey key = Registry.LocalMachine.CreateSubKey(HdVoiceKey))
        {
            if (on)
            {
                key.SetValue($"{address:X12}", 1, RegistryValueKind.DWord);
            }
            else
            {
                key.DeleteValue($"{address:X12}", throwOnMissingValue: false);
            }
        }
        Log.Info("hfp", $"{address:X12}: HD voice {(on ? "on" : "off")}");
        _hci.HdVoiceChanged(address);
    }

    private void ClearMic()
    {
        lock (_lock)
        {
            if (_micWanted is null)
            {
                return;
            }
            Log.Info("mic", "no mic for the attached pair");
            _micWanted = null;
            using RegistryKey key = Registry.LocalMachine.CreateSubKey(RadioDriver.StateKey);
            key.DeleteValue("MicAddress", throwOnMissingValue: false);
            key.DeleteValue("MicName", throwOnMissingValue: false);
            key.DeleteValue("MicHd", throwOnMissingValue: false);
        }
        DetachMic();
        _micChanged.Set();
    }

    private static string? KnownMicName(ulong address)
    {
        using RegistryKey? names = Registry.LocalMachine.OpenSubKey(RadioDriver.StateKey + @"\MicNames");
        return names?.GetValue(MicDevice.SerialOf(address)) as string;
    }

    private void OnCapture(MicDevice mic, bool capturing)
    {
        _micPipe.NotifyCapture(capturing);
        bool renamed;
        lock (_lock)
        {
            renamed = !capturing && _micWanted is { } w && (w.Address != mic.Address || w.Name != mic.Name || w.Hd != mic.Hd);
        }
        if (renamed)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                DetachMic();
                _micChanged.Set();
            });
        }
    }

    private void OnAclChanged(ulong address)
    {
        bool detach;
        lock (_lock)
        {
            detach = _micWanted is { } w && w.Address == address && !_hci.AclUp(address);
        }
        if (detach)
        {
            DetachMic();
        }
        _micChanged.Set();
    }

    private void DetachMic()
    {
        TcpClient? client;
        int port;
        lock (_lock)
        {
            client = _micClient;
            port = _micPort;
            _micClient = null;
            _micPort = 0;
        }
        if (port != 0)
        {
            UsbIpServer.Detach(port);
        }
        client?.Dispose();
    }

    public void MicPush(long position, ReadOnlySpan<byte> pcm) => Volatile.Read(ref _mic)?.Push(position, pcm);

    private void SetState(ServiceState state, string detail)
    {
        lock (_lock)
        {
            if (_state == state && _detail == detail)
            {
                return;
            }
            _state = state;
            _detail = detail;
        }
        Log.Info("engine", $"state {state} {detail}");
        if (state == ServiceState.Running)
        {
            _running.Set();
        }
        else
        {
            _running.Reset();
        }
        if (state is not (ServiceState.Starting or ServiceState.Updating) && !_relaunched)
        {
            _relaunched = true;
            ThreadPool.QueueUserWorkItem(_ => WPods.Service.Updater.RelaunchApp());
        }
        _status.Broadcast(state, detail);
    }

    private bool WaitRetry(TimeSpan timeout)
    {
        int signaled = WaitHandle.WaitAny([_retry.WaitHandle, _stop.Token.WaitHandle], timeout);
        _retry.Reset();
        return signaled == 0;
    }

    private void Supervise()
    {
        var failures = new Queue<DateTime>();
        while (!_stop.IsCancellationRequested)
        {
            if (GuardTripped)
            {
                SetState(ServiceState.Native, "");
                if (!WaitRetry(Timeout.InfiniteTimeSpan))
                {
                    continue;
                }
                lock (_bindLock)
                {
                    GuardTripped = false;
                }
                failures.Clear();
            }
            if (!UsbIpServer.ClientInstalled)
            {
                SetState(ServiceState.Unsupported, "usbip-missing");
                RestoreUnused();
                WaitRetry(TimeSpan.FromSeconds(30));
                continue;
            }
            if (RadioDriver.Find(out string reason) is not { } id)
            {
                SetState(ServiceState.Unsupported, reason);
                WaitRetry(TimeSpan.FromSeconds(10));
                continue;
            }
            if (RadioDriver.IsDisabled(id))
            {
                SetState(ServiceState.Starting, "the Bluetooth adapter is disabled in Device Manager");
                WaitRetry(TimeSpan.FromSeconds(10));
                continue;
            }
            SetState(ServiceState.Starting, "");
            DateTime started = DateTime.UtcNow;
            bool failed;
            try
            {
                UsbIpServer.SetShutdownTask(false);
                string ended = RunSession(id);
                Log.Info("engine", $"session ended: {ended}");
                failed = (DateTime.UtcNow - started < HealthySession || _virtualAdapterFailed) && !_resumeRestart;
                _resumeRestart = false;
                _virtualAdapterFailed = false;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Log.Error("engine", "takeover failed", e);
                failed = true;
            }
            if (_stop.IsCancellationRequested)
            {
                break;
            }
            if (failed)
            {
                failures.Enqueue(DateTime.UtcNow);
                while (failures.Count > 0 && DateTime.UtcNow - failures.Peek() > FailureWindow)
                {
                    failures.Dequeue();
                }
                if (failures.Count >= 3)
                {
                    Log.Warn("engine", "3 failed takeovers within 10 minutes: giving the adapter back to Windows");
                    _running.Reset();
                    RestoreNative();
                    GuardTripped = true;
                    continue;
                }
            }
            SetState(ServiceState.Starting, "");
            WaitRetry(TimeSpan.FromSeconds(2));
        }
    }

    private string RunSession(string id)
    {
        lock (_bindLock)
        {
            RadioDriver.StoredInstance = id;
            RadioDriver.RememberBound(id);
        }
        bool replugged = false;
        while (!RadioDriver.IsOnWinUsb(id) || RadioDriver.NeedsRestart(id))
        {
            if (_stop.IsCancellationRequested)
            {
                return "service stopping";
            }
            if (!RadioDriver.BindWinUsb(id) && !RadioDriver.NeedsRestart(id))
            {
                break;
            }
            if (!replugged && !_stop.IsCancellationRequested && RadioDriver.CyclePort(id))
            {
                replugged = true;
                WaitReplugged(id);
                continue;
            }
            SetState(ServiceState.Starting, "waiting for the Bluetooth adapter to be free");
            WaitRetry(TimeSpan.FromSeconds(5));
            if (_stop.IsCancellationRequested)
            {
                return "service stopping";
            }
        }
        int forgotten = RadioDriver.ForgetHiddenSubtree(id, includeRoot: false, audioOnly: true);
        if (forgotten > 0)
        {
            Log.Info("radio", $"forgot {forgotten} hidden audio device nodes of the adapter's native driver");
        }
        WinUsbDevice device = OpenRadioOrReplug(id);
        var gate = new Lock();
        RadioLink? link = null;
        bool removing = false;
        using var released = new ManualResetEventSlim();
        IDisposable watch = RadioDriver.WatchRemoval(device.File, () =>
        {
            Log.Info("radio", "Windows is removing the adapter: letting it go");
            lock (gate)
            {
                removing = true;
                if (link is null)
                {
                    device.Dispose();
                }
                else
                {
                    link.Dispose();
                }
            }
            released.Wait(TimeSpan.FromSeconds(10));
        });
        string bus;
        int port;
        try
        {
            int stale = 0;
            foreach (string other in RadioDriver.OtherInstances(id))
            {
                if (!other.EndsWith(@"\" + device.Serial, StringComparison.OrdinalIgnoreCase))
                {
                    stale += RadioDriver.ForgetHiddenSubtree(other, includeRoot: false, audioOnly: true);
                }
            }
            if (stale > 0)
            {
                Log.Info("radio", $"forgot {stale} hidden audio device nodes of older virtual adapters");
            }
            _server ??= new UsbIpServer();
            bus = NextBusId();
            byte[] info = UsbIp.DeviceInfo(bus, device.DeviceDescriptor, device.ConfigDescriptor, device.Speed);
            TcpClient client;
            (client, port) = _server.AttachAsync(bus, info, _stop.Token).GetAwaiter().GetResult();
            lock (gate)
            {
                if (!removing)
                {
                    link = new RadioLink(client, device, _hci);
                }
            }
            if (link is not { } current)
            {
                client.Dispose();
            }
            else
            {
                Volatile.Write(ref _link, current);
                current.ResetRequested += () =>
                {
                    lock (_adapterResets)
                    {
                        while (_adapterResets.Count > 0 && DateTime.UtcNow - _adapterResets.Peek() > AdapterResetWindow)
                        {
                            _adapterResets.Dequeue();
                        }
                        if (_adapterResets.Count >= MaxAdapterResets)
                        {
                            Log.Warn("radio", $"the driver reset the adapter {MaxAdapterResets} times within 24 h: not resetting the real adapter again");
                            return;
                        }
                        _adapterResets.Enqueue(DateTime.UtcNow);
                    }
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        Thread.Sleep(300);
                        if (!RadioDriver.CyclePort(id))
                        {
                            Log.Warn("radio", "the adapter's USB port could not be reset; plugging the virtual adapter in again");
                            current.Dispose();
                        }
                    });
                };
                using var startCheck = new Timer(_ =>
                {
                    uint problem = RadioDriver.VirtualAdapterProblem(id, device.Serial);
                    if (problem != 0)
                    {
                        Log.Warn("radio", $"Windows could not start the virtual adapter (problem {problem}): ending the session");
                        _virtualAdapterFailed = true;
                        current.Dispose();
                    }
                }, null, VirtualAdapterCheck, VirtualAdapterCheck);
                using (_stop.Token.Register(() =>
                {
                    UsbIpServer.Detach(port);
                    current.Dispose();
                }))
                {
                    SetState(ServiceState.Running, "");
                    current.Run();
                }
            }
        }
        finally
        {
            Volatile.Write(ref _link, null);
            lock (gate)
            {
                link?.Dispose();
                device.Dispose();
            }
            released.Set();
            watch.Dispose();
        }
        _running.Reset();
        DetachMic();
        if (!_stop.IsCancellationRequested)
        {
            if (port != 0)
            {
                UsbIpServer.Detach(port);
            }
            _server.StopReconnect(bus);
        }
        return _stop.IsCancellationRequested ? "service stopping"
            : link is null ? "adapter removed by Windows"
            : link.DeviceLost ? "radio lost" : "USB/IP connection closed";
    }

    private string NextBusId() => $"1-{Interlocked.Increment(ref _busIds)}";

    private WinUsbDevice OpenRadioOrReplug(string id)
    {
        try
        {
            return OpenRadio(id, _stop.Token);
        }
        catch (Win32Exception e) when (!_stop.IsCancellationRequested)
        {
            Log.Warn("radio", $"WinUSB did not open (Win32 error {e.NativeErrorCode}, {RadioDriver.DescribeState(id)}): re-plugging the adapter");
            if (!RadioDriver.CyclePort(id))
            {
                throw;
            }
            for (int i = 0; i < 12 && !_stop.IsCancellationRequested && RadioDriver.IsPresent(id); i++)
            {
                Thread.Sleep(250);
            }
            WaitReplugged(id);
            return OpenRadio(id, _stop.Token);
        }
    }

    private void WaitReplugged(string id)
    {
        for (int i = 0; i < 60 && !_stop.IsCancellationRequested
            && !(RadioDriver.IsPresent(id) && RadioDriver.IsOnWinUsb(id) && !RadioDriver.NeedsRestart(id)); i++)
        {
            Thread.Sleep(250);
        }
    }

    private static WinUsbDevice OpenRadio(string id, CancellationToken stop)
    {
        string path = RadioDriver.DevicePath(id);
        string serial = "WPODS" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id.ToUpperInvariant())), 0, 8);
        for (int i = 0; ; i++)
        {
            try
            {
                return WinUsbDevice.Open(path, RadioDriver.IsFunction(id), serial);
            }
            catch (Win32Exception e) when (i < 30 && !stop.IsCancellationRequested)
            {
                if (i == 0)
                {
                    Log.Info("radio", $"waiting for WinUSB ({e.NativeErrorCode})");
                }
                Thread.Sleep(500);
            }
        }
    }

    private void ServeMic()
    {
        while (!_stop.IsCancellationRequested)
        {
            if (!_running.IsSet)
            {
                WaitHandle.WaitAny([_running.WaitHandle, _stop.Token.WaitHandle]);
                continue;
            }
            (ulong Address, string Name, bool Hd)? wanted;
            lock (_lock)
            {
                wanted = _micWanted;
            }
            if (wanted is not { } w || _server is not { } server || !_hci.AclUp(w.Address))
            {
                WaitHandle.WaitAny([_micChanged, _stop.Token.WaitHandle], 5000);
                continue;
            }
            try
            {
                AttachMic(server, w.Address, w.Name, w.Hd);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Log.Error("mic", "attach failed", e);
            }
            WaitHandle.WaitAny([_micChanged, _stop.Token.WaitHandle], 2000);
        }
    }

    private void AttachMic(UsbIpServer server, ulong address, string name, bool hd)
    {
        var mic = new MicDevice(address, name, hd);
        using (RegistryKey names = Registry.LocalMachine.CreateSubKey(RadioDriver.StateKey + @"\MicNames"))
        {
            if (names.GetValue(mic.Serial) is string old && old != name)
            {
                MicDevice.ForgetDevnodes(mic.Serial);
            }
            names.SetValue(mic.Serial, name);
        }
        string bus = NextBusId();
        byte[] info = UsbIp.DeviceInfo(bus, mic.Device, mic.Config, 2);
        (TcpClient client, int port) = server.AttachAsync(bus, info, _stop.Token).GetAwaiter().GetResult();
        bool current;
        lock (_lock)
        {
            current = _micWanted is { } w && w.Address == address && w.Name == name && w.Hd == hd && _running.IsSet && _hci.AclUp(address);
            if (current)
            {
                _micClient = client;
                _micPort = port;
            }
        }
        if (!current)
        {
            UsbIpServer.Detach(port);
            client.Dispose();
            return;
        }
        mic.CaptureChanged += capturing => OnCapture(mic, capturing);
        Volatile.Write(ref _mic, mic);
        Log.Info("mic", $"attached \"Headset ({mic.Product})\" ({mic.Serial})");
        try
        {
            mic.Serve(client);
        }
        finally
        {
            Volatile.Write(ref _mic, null);
            int stalePort = 0;
            lock (_lock)
            {
                if (_micClient == client)
                {
                    _micClient = null;
                    stalePort = _micPort;
                    _micPort = 0;
                }
            }
            if (stalePort != 0)
            {
                UsbIpServer.Detach(stalePort);
                server.StopReconnect(bus);
            }
        }
    }
}
