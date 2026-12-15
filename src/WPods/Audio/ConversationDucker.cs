using System.Runtime.InteropServices;
using WPods.Core;
using Timer = System.Threading.Timer;

namespace WPods.Audio;

public sealed unsafe partial class ConversationDucker : IDisposable
{
    private const int ClsctxInprocServer = 0x1;
    private const int ClsctxAll = 0x17;
    private const int RenderFlow = 0;
    private const int ConsoleRole = 0;
    private const int NoRequest = 0;
    private const int RestoreRequest = -1;
    private const int QuietRequest = -2;
    private const int LowestLevel = 2;
    private const int LastStepLevel = 7;
    private const int QuietMs = 2000;
    private const float SameVolumeTolerance = 0.005f;

    private static readonly Guid MmDeviceEnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid MmDeviceEnumeratorInterface = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid AudioEndpointVolumeInterface = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private readonly SettingsStore _settings;
    private readonly Lock _lock = new();
    private readonly Timer _quiet;
    private AapSession? _session;
    private int _pending;
    private bool _reapply;
    private volatile bool _capturing;
    private volatile int _percent;
    private void* _enumerator;
    private void* _volume;
    private float _start;
    private int _level;
    private float _set = float.NaN;
    private volatile bool _active;

    public ConversationDucker(ConnectionManager connections, MicPipeline mic)
    {
        _settings = connections.Settings;
        _quiet = new Timer(static s => ((ConversationDucker)s!).OnQuiet(), this, Timeout.Infinite, Timeout.Infinite);
        connections.Attached += OnAttached;
        connections.Detached += OnDetached;
        _settings.HostSettingsChanged += OnHostSettingsChanged;
        mic.CaptureChanged += OnCaptureChanged;
        _capturing = mic.Capturing;
    }

    private static ReadOnlySpan<float> Recovery => [0f, 0f, 0f, 1f / 6, 2f / 6, 3f / 6, 4f / 6, 5f / 6];

    public void Dispose()
    {
        Volatile.Write(ref _pending, RestoreRequest);
        Task.Run(Run).Wait();
        _quiet.Dispose();
    }

    private void OnAttached(AapSession session)
    {
        Volatile.Write(ref _session, session);
        session.Changed += OnChanged;
    }

    private void OnDetached(AapSession session)
    {
        session.Changed -= OnChanged;
        Interlocked.CompareExchange(ref _session, null, session);
        Post(RestoreRequest);
    }

    private void OnChanged(DeviceChange change)
    {
        if (Volatile.Read(ref _session) is not { } session)
        {
            return;
        }
        if ((change & DeviceChange.ConversationLevel) != 0)
        {
            byte? level = session.State.ConversationLevel;
            Log.Info("ducker", $"conversation level {level}");
            Post(level switch
            {
                >= 1 and <= LastStepLevel => level.Value,
                8 or 9 => RestoreRequest,
                _ => NoRequest,
            });
        }
        if ((change & DeviceChange.Settings) != 0 && _active && session.State.ConversationAwareness == false)
        {
            Log.Info("ducker", "conversation awareness turned off");
            Post(RestoreRequest);
        }
    }

    private void OnHostSettingsChanged(ulong address, HostSettings settings)
    {
        if (_active && settings.DuckPercent != _percent && Volatile.Read(ref _session)?.Address == address)
        {
            Log.Info("ducker", $"lower to -> {settings.DuckPercent} %");
            Volatile.Write(ref _reapply, true);
            Queue();
        }
    }

    private void OnCaptureChanged(bool capturing)
    {
        _capturing = capturing;
        Log.Info("ducker", $"mic capture {(capturing ? "started" : "stopped")}");
        if (capturing)
        {
            Post(RestoreRequest);
        }
    }

    private void OnQuiet()
    {
        if (Interlocked.CompareExchange(ref _pending, QuietRequest, NoRequest) == NoRequest)
        {
            Queue();
        }
    }

    private void Post(int request)
    {
        if (request == NoRequest)
        {
            return;
        }
        Volatile.Write(ref _pending, request);
        Queue();
    }

    private void Queue() => ThreadPool.UnsafeQueueUserWorkItem(static d => d.Run(), this, preferLocal: false);

    private void Run()
    {
        lock (_lock)
        {
            int request = Interlocked.Exchange(ref _pending, NoRequest);
            bool reapply = Interlocked.Exchange(ref _reapply, false);
            if (request == RestoreRequest)
            {
                Restore();
            }
            else if (request > NoRequest)
            {
                Apply(request);
            }
            else
            {
                if (request == QuietRequest && _active && _level > LowestLevel)
                {
                    Log.Info("ducker", $"no level for {QuietMs} ms after level {_level}");
                    Restore();
                }
                if (reapply)
                {
                    Reapply();
                }
            }
        }
    }

    private void Restore()
    {
        if (!_active)
        {
            return;
        }
        if (IsStillOurs())
        {
            SetVolume(_start);
            Log.Info("ducker", $"restore to {_start:0.00}");
        }
        else
        {
            Log.Info("ducker", "restore skipped: volume changed by the user while ducked");
        }
        EndEpisode();
    }

    private void Apply(int level)
    {
        if (Volatile.Read(ref _session) is not { } session)
        {
            return;
        }
        if (_capturing)
        {
            Log.Info("ducker", $"level {level} ignored: mic in use");
            Restore();
            return;
        }
        if (!_active)
        {
            if (level > LowestLevel)
            {
                return;
            }
            if (!TryOpenEndpoint())
            {
                Log.Warn("ducker", "duck skipped: default render endpoint not available");
                return;
            }
            if (!TryGetVolume(out float start))
            {
                Log.Warn("ducker", "duck skipped: volume not readable");
                EndEpisode();
                return;
            }
            _start = start;
            _active = true;
            Log.Info("ducker", $"episode start: volume {start:0.00}");
        }
        else if (!IsStillOurs())
        {
            Log.Info("ducker", $"level {level}: volume changed by the user while ducked, kept; episode ended");
            EndEpisode();
            return;
        }
        _level = level;
        _quiet.Change(level > LowestLevel ? QuietMs : Timeout.Infinite, Timeout.Infinite);
        SetLevelVolume(session, $"level {level}");
    }

    private void Reapply()
    {
        if (!_active || Volatile.Read(ref _session) is not { } session)
        {
            return;
        }
        if (!IsStillOurs())
        {
            Log.Info("ducker", "lower to changed: volume changed by the user while ducked, kept; episode ended");
            EndEpisode();
            return;
        }
        SetLevelVolume(session, $"lower to changed, level {_level}");
    }

    private void SetLevelVolume(AapSession session, string reason)
    {
        int percent = _settings.Get(session.Address).DuckPercent;
        float ducked = _start * percent / 100f;
        float volume = ducked + (_start - ducked) * Recovery[_level];
        _percent = percent;
        SetVolume(volume);
        Log.Info("ducker", $"{reason}: lower to {percent} % = {ducked:0.00}, volume {volume:0.00} (start {_start:0.00})");
    }

    private bool IsStillOurs() =>
        !float.IsNaN(_set) && TryGetVolume(out float current) && MathF.Abs(current - _set) <= SameVolumeTolerance;

    private bool TryOpenEndpoint()
    {
        if (_enumerator is null)
        {
            void* enumerator;
            if (CoCreateInstance(MmDeviceEnumeratorClass, null, ClsctxInprocServer, MmDeviceEnumeratorInterface, &enumerator) < 0)
            {
                return false;
            }
            _enumerator = enumerator;
        }
        void* device;
        if (((delegate* unmanaged<void*, int, int, void**, int>)Slot(_enumerator, 4))(_enumerator, RenderFlow, ConsoleRole, &device) < 0)
        {
            return false;
        }
        void* volume;
        Guid iid = AudioEndpointVolumeInterface;
        int hr = ((delegate* unmanaged<void*, Guid*, int, void*, void**, int>)Slot(device, 3))(device, &iid, ClsctxAll, null, &volume);
        Release(device);
        if (hr < 0)
        {
            return false;
        }
        _volume = volume;
        return true;
    }

    private void EndEpisode()
    {
        _quiet.Change(Timeout.Infinite, Timeout.Infinite);
        Release(_volume);
        _volume = null;
        _set = float.NaN;
        _active = false;
    }

    private bool TryGetVolume(out float level)
    {
        float value;
        bool ok = ((delegate* unmanaged<void*, float*, int>)Slot(_volume, 9))(_volume, &value) >= 0;
        level = value;
        return ok;
    }

    private void SetVolume(float level)
    {
        if (((delegate* unmanaged<void*, float, Guid*, int>)Slot(_volume, 7))(_volume, level, null) >= 0)
        {
            _set = level;
        }
    }

    private static void* Slot(void* instance, int slot) => (*(void***)instance)[slot];

    private static void Release(void* instance) => ((delegate* unmanaged<void*, uint>)Slot(instance, 2))(instance);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid classId, void* outer, int context, in Guid interfaceId, void** instance);
}
