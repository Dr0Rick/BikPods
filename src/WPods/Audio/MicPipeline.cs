using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using WPods.Core;
using Timer = System.Threading.Timer;

namespace WPods.Audio;

public enum MicStatus
{
    NotActive,
    Starting,
    Live,
    Problem,
    Unsupported,
}

public enum MicSlot
{
    Mode,
    Enhancement,
}

public enum StageLoad
{
    Loading,
    Ready,
    Failed,
}

public sealed class MicPipeline
{
    private const int HeaderLength = 22;
    private const int RecordHeaderLength = 5;
    private const uint AuTicks = 180;
    private const int PcmCapacity = 2048;
    private const int StallAfterMs = 8000;
    private const int RestartEveryMs = 5000;
    private const int MicOnReportMs = 400;
    private const int FirstAudioMs = 1000;
    private const int StartTries = 5;
    private const int NoAudioGiveUpMs = 5000;
    private const int VoiceNoAudioMs = StartTries * FirstAudioMs + NoAudioGiveUpMs;
    private const int HandsFreePollMs = 50;
    private const int MicNameWaitMs = 5000;
    private const int HandsFreeHoldMs = 3000;
    private const int MaxConsecutiveErrors = 8;
    private const int LevelLogIntervalMs = 60_000;
    private const int TimingLogIntervalMs = 1000;
    private const float MakeUpGain = 4f;
    private const int MaxBacklogMs = 200;
    private static readonly long FrameBudgetTicks = Stopwatch.Frequency * Denoiser.FrameSize / 48_000;

    private static readonly byte[] StartMicrophone = [0x04, 0x00, 0x04, 0x00, 0x58, 0x00, 0x00, 0x00, 0x09, 0x00, 0x00, 0x01, 0x82, 0x00, 0x00, 0x00, 0x04, 0x96, 0x00];
    private static readonly byte[] StopMicrophone = [0x04, 0x00, 0x04, 0x00, 0x58, 0x00, 0x00, 0x00, 0x02, 0x00, 0x03, 0x01];
    private static readonly byte[] VoiceOn = [1];
    private static readonly byte[] VoiceOff = [0];

    private readonly ConnectionManager _connections;
    private readonly SettingsStore _settings;
    private readonly VirtualMic _mic;
    private readonly Lock _lock = new();
    private readonly Timer _timer;
    private readonly Timer _handsFreePoll;
    private readonly Timer _micNameFallback;

    private readonly Lock _queueLock = new();
    private readonly Queue<Work> _queue = new();
    private readonly AutoResetEvent _queued = new(false);
    private int _droppedPackets;

    private readonly float[] _pcm = GC.AllocateArray<float>(PcmCapacity, pinned: true);
    private readonly short[] _output = GC.AllocateArray<short>(PcmCapacity, pinned: true);
    private FfmpegDecoder? _decoder;
    private VoiceDecoder? _voice;
    private VoiceEncoder? _downlink;
    private bool _nativeFailed;
    private bool _voiceNativeFailed;
    private int _fill;
    private long _position = -1;
    private uint _nextTimestamp;
    private int _errors;
    private LevelMeter _inputMeter;
    private LevelMeter _outputMeter;
    private long _levelLogTick;
    private long _timingLogTick;
    private long _lastDecoderFlushLog;
    private int _frames;
    private int _lateFrames;
    private long _slowestFrameTicks;

    private readonly StageSlot _model;
    private readonly StageSlot _enhancement;

    private AapSession? _session;
    private string _pairName = "";
    private bool _stereoMic;
    private bool _hdVoice;
    private bool _voiceFailed;
    private bool _startSent;
    private bool _started;
    private bool _startFailed;
    private int _startTries;
    private bool _noAudio;
    private volatile string? _faultCode;
    private long _lastStart;
    private long _lastAudio;
    private volatile bool _capturing;
    private CaptureState _appCapture = CaptureState.Idle;
    private bool _directListener;
    private bool _keepOn;
    private bool _micOn;
    private bool _handsFreeAudio;
    private bool _reportedCallAudio;
    private bool _linkCallAudio;
    private bool _handsFreeMic;
    private TaskCompletionSource? _handsFreeEnded;
    private long _holdUntil;
    private bool _disableHandsFree;
    private volatile bool _flush;
    private MicMode _mode;
    private volatile MicStatus _status;

    public MicPipeline(ConnectionManager connections)
    {
        _connections = connections;
        _settings = connections.Settings;
        _model = new StageSlot("mode model", _lock, (id, load, code) => ReportLocked(MicSlot.Mode, id, load, code));
        _enhancement = new StageSlot("enhancement", _lock, (id, load, code) => ReportLocked(MicSlot.Enhancement, id, load, code));
        _timer = new Timer(static s => ((MicPipeline)s!).OnTimer(), this, Timeout.Infinite, Timeout.Infinite);
        _handsFreePoll = new Timer(static s => ((MicPipeline)s!).OnHandsFreePoll(), this, Timeout.Infinite, Timeout.Infinite);
        _micNameFallback = new Timer(static s => ((MicPipeline)s!).SetMicDevice(allowPairName: true), this, Timeout.Infinite, Timeout.Infinite);
        _mic = new VirtualMic(OnCaptureChanged);
        new Thread(RunMicThread) { IsBackground = true, Name = "mic" }.Start();
        connections.Attached += OnAttached;
        connections.Detached += OnDetached;
        _settings.HostSettingsChanged += OnHostSettingsChanged;
        _settings.MicConfigChanged += OnMicConfigChanged;
        _mic.Open();
    }

    public event Action<MicStatus>? StatusChanged;

    public delegate void PcmHandler(ReadOnlySpan<short> pcm, long position);

    public event Action<bool>? CaptureChanged;

    public event PcmHandler? Written;

    public event Action<ulong, MicSlot, string?, StageLoad, string?>? StageChanged;

    public event Action<ulong>? StageStopped;

    public MicStatus Status => _status;

    public string? FaultCode => _faultCode;

    public bool Capturing => _capturing;

    public bool HandsFreeInUse
    {
        get
        {
            lock (_lock)
            {
                return _handsFreeAudio || _handsFreeMic;
            }
        }
    }

    public Task HandsFreeEndedAsync()
    {
        lock (_lock)
        {
            if (!_handsFreeAudio && !_handsFreeMic)
            {
                return Task.CompletedTask;
            }
            _handsFreeEnded ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _handsFreeEnded.Task;
        }
    }

    public Task StopStreamAsync()
    {
        lock (_lock)
        {
            if (!_startSent || _session is not { } session)
            {
                return Task.CompletedTask;
            }
            return StopLocked(session, "before detach");
        }
    }

    private void OnAttached(AapSession session)
    {
        string pairName = _connections.GetDevices().Find(d => d.Address == session.Address)?.Name ?? "";
        bool stereoMic = Models.HasStereoMic(session.State.ModelNumber);
        bool hasMic;
        lock (_lock)
        {
            _session = session;
            _pairName = pairName;
            _stereoMic = stereoMic;
            _startSent = false;
            _started = false;
            _startFailed = false;
            _noAudio = false;
            _voiceFailed = false;
            _micOn = false;
            ResetHandsFreeLocked();
            HostSettings settings = _settings.Get(session.Address);
            _hdVoice = HdVoiceOn(session, settings);
            hasMic = _stereoMic || _hdVoice;
            _mode = settings.MicMode;
            _disableHandsFree = settings.DisableHandsFree || _hdVoice;
            _keepOn = settings.LowLatencyMic;
            MicConfig config = _settings.Mic;
            Log.Info("mic", $"session {Mac.Format(session.Address)} attached, mode={_mode} (runs {config.EffectiveMode(_mode)}), capturing={_capturing}, keep on={_keepOn}, stereo mic={_stereoMic}, HD voice={_hdVoice}");
            RequestStagesLocked(config);
            UpdateStatusLocked("session attached");
            if (StreamingLocked && !_hdVoice)
            {
                _handsFreePoll.Change(0, Timeout.Infinite);
            }
        }
        session.Changed += OnSessionChanged;
        session.PacketReceived += OnPacket;
        session.CallAudioChanged += OnCallAudioChanged;
        session.VoiceLinkChanged += OnVoiceLink;
        session.VoiceDataReceived += OnVoiceData;
        OnCallAudioChanged(session.CallAudio);
        if (session.State.Name is null && hasMic)
        {
            _micNameFallback.Change(MicNameWaitMs, Timeout.Infinite);
        }
        else
        {
            SetMicDevice(allowPairName: false);
        }
    }

    private void OnDetached(AapSession session)
    {
        session.PacketReceived -= OnPacket;
        session.CallAudioChanged -= OnCallAudioChanged;
        session.VoiceLinkChanged -= OnVoiceLink;
        session.VoiceDataReceived -= OnVoiceData;
        session.Changed -= OnSessionChanged;
        lock (_lock)
        {
            if (_session == session)
            {
                _session = null;
                _keepOn = false;
                ResetHandsFreeLocked();
                UpdateStatusLocked("session detached");
            }
        }
        Log.Info("mic", $"session {Mac.Format(session.Address)} detached");
        using var done = new ManualResetEventSlim();
        Enqueue(new Work(WorkKind.Reset, null, 0, 0, default, done));
        done.Wait();
    }

    private void ResetMicThreadState()
    {
        _decoder?.Dispose();
        _decoder = null;
        _downlink?.Dispose();
        _downlink = null;
        _voice?.Dispose();
        _voice = null;
        _fill = 0;
        _position = -1;
        lock (_lock)
        {
            _nativeFailed = false;
            _voiceNativeFailed = false;
            _model.ResetLocked();
            _enhancement.ResetLocked();
        }
    }

    private void OnSessionChanged(DeviceChange change)
    {
        if ((change & DeviceChange.Identity) != 0)
        {
            lock (_lock)
            {
                if (_session is { } attached
                    && SetSourceLocked(Models.HasStereoMic(attached.State.ModelNumber), HdVoiceOn(attached, _settings.Get(attached.Address)), $"model {attached.State.ModelNumber} reported"))
                {
                    ApplyStreamingLocked("model reported");
                    UpdateStatusLocked("model reported");
                }
            }
            SetMicDevice(allowPairName: false);
        }
        if ((change & DeviceChange.Connection) == 0)
        {
            return;
        }
        lock (_lock)
        {
            if (StreamingLocked && !_startSent && !_handsFreeAudio && _session is { } session && IsReady(session))
            {
                TryStartLocked(session, "session ready");
            }
        }
    }

    private void SetMicDevice(bool allowPairName)
    {
        AapSession? session;
        string pairName;
        bool hasMic;
        bool stereoMic;
        lock (_lock)
        {
            session = _session;
            pairName = _pairName;
            hasMic = _stereoMic || _hdVoice;
            stereoMic = _stereoMic;
        }
        if (session is null)
        {
            return;
        }
        if (!hasMic)
        {
            _micNameFallback.Change(Timeout.Infinite, Timeout.Infinite);
            _mic.ClearDevice();
        }
        else if (session.State.Name is { } name)
        {
            _micNameFallback.Change(Timeout.Infinite, Timeout.Infinite);
            _mic.SetDevice(session.Address, name, reported: true, hdVoice: !stereoMic);
        }
        else if (allowPairName)
        {
            _mic.SetDevice(session.Address, pairName, reported: false, hdVoice: !stereoMic);
        }
    }

    private void OnHostSettingsChanged(ulong address, HostSettings settings)
    {
        bool sourceChanged;
        lock (_lock)
        {
            if (_session is not { } session || session.Address != address)
            {
                return;
            }
            if (_mode != settings.MicMode)
            {
                _mode = settings.MicMode;
                Log.Info("mic", $"mode -> {settings.MicMode}");
                RequestStagesLocked(_settings.Mic);
            }
            bool hdVoice = HdVoiceOn(session, settings);
            sourceChanged = SetSourceLocked(_stereoMic, hdVoice, hdVoice ? "HD voice on" : "HD voice off");
            bool disableHandsFree = settings.DisableHandsFree || hdVoice;
            if (_disableHandsFree && !disableHandsFree)
            {
                HoldLocked("Hands-Free enabled");
            }
            else if (sourceChanged && hdVoice)
            {
                HoldLocked("HD voice on");
            }
            _disableHandsFree = disableHandsFree;
            if (disableHandsFree && _reportedCallAudio)
            {
                _reportedCallAudio = false;
                SetHandsFreeLocked(_linkCallAudio, _handsFreeMic, "Hands-Free disabled");
            }
            if (_keepOn != settings.LowLatencyMic)
            {
                _keepOn = settings.LowLatencyMic;
                ApplyStreamingLocked(_keepOn ? "low mic latency on" : "low mic latency off");
            }
            else if (sourceChanged)
            {
                ApplyStreamingLocked(hdVoice ? "HD voice on" : "HD voice off");
            }
            if (sourceChanged)
            {
                UpdateStatusLocked(hdVoice ? "HD voice on" : "HD voice off");
            }
        }
        if (sourceChanged)
        {
            SetMicDevice(allowPairName: true);
        }
    }

    private static bool HdVoiceOn(AapSession session, HostSettings settings) =>
        settings.HdVoice && ServiceStatus.HdVoiceAllowed(session.State.ModelNumber);

    private bool SetSourceLocked(bool stereoMic, bool hdVoice, string reason)
    {
        if (stereoMic == _stereoMic && hdVoice == _hdVoice)
        {
            return false;
        }
        bool activeChanged = hdVoice != _hdVoice || !hdVoice;
        if (activeChanged && _startSent && _session is { } session)
        {
            _ = StopLocked(session, reason);
        }
        _stereoMic = stereoMic;
        _hdVoice = hdVoice;
        Log.Info("mic", $"stereo mic={stereoMic}, HD voice={hdVoice} ({reason})");
        _flush = true;
        if (hdVoice)
        {
            ResetHandsFreeLocked();
            _handsFreePoll.Change(Timeout.Infinite, Timeout.Infinite);
        }
        return true;
    }

    private void OnMicConfigChanged(MicConfig config)
    {
        lock (_lock)
        {
            if (_session is not null)
            {
                RequestStagesLocked(config);
            }
        }
    }

    public void SetDirectListener(bool on)
    {
        lock (_lock)
        {
            if (_directListener == on)
            {
                return;
            }
            _directListener = on;
            ApplyCaptureLocked(on ? "mixer plays the mic" : "mixer stopped playing the mic");
        }
    }

    private void OnCaptureChanged(CaptureState state)
    {
        lock (_lock)
        {
            _appCapture = state;
            ApplyCaptureLocked($"capture state {state}");
        }
    }

    private void ApplyCaptureLocked(string reason)
    {
        bool capturing = _appCapture == CaptureState.Capturing || _directListener;
        Log.Info("mic", $"{reason}: capturing={capturing}, session={(_session is { } s ? Mac.Format(s.Address) + " " + s.State.Status : "none")}, startSent={_startSent}");
        if (capturing != _capturing)
        {
            _capturing = capturing;
            Native.SetSpeedThrottling(!capturing);
            Native.SetPerformanceCoresOnly(capturing);
            CaptureChanged?.Invoke(capturing);
        }
        else if (capturing)
        {
            return;
        }
        if (!_capturing)
        {
            ApplyStreamingLocked("capture stopped");
            UpdateStatusLocked(reason);
            return;
        }
        _flush = true;
        if (_startSent)
        {
            _startTries = 0;
            _noAudio = false;
            ArmLocked(0);
            UpdateStatusLocked("capture started");
        }
        else
        {
            BeginWaitLocked(Environment.TickCount64, "capture started");
        }
        ApplyStreamingLocked("capture started");
    }

    private bool StreamingLocked => (_stereoMic || _hdVoice) && (_capturing || _keepOn);

    private void ApplyStreamingLocked(string reason)
    {
        if (!StreamingLocked)
        {
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            _handsFreePoll.Change(Timeout.Infinite, Timeout.Infinite);
            _handsFreeMic = false;
            if (!_handsFreeAudio)
            {
                CompleteHandsFreeEndedLocked();
            }
            if (_startSent && _session is { } attached)
            {
                _ = StopLocked(attached, reason);
            }
            return;
        }
        if (_session is not { } session)
        {
            return;
        }
        if (!_hdVoice)
        {
            _handsFreePoll.Change(0, Timeout.Infinite);
        }
        if (!_startSent && !_handsFreeAudio && IsReady(session))
        {
            TryStartLocked(session, reason);
        }
    }

    private void OnTimer()
    {
        lock (_lock)
        {
            if (!StreamingLocked || _handsFreeAudio || _handsFreeMic || _session is not { } session || !IsReady(session))
            {
                return;
            }
            long now = Environment.TickCount64;
            if (!_startSent)
            {
                TryStartLocked(session, "Hands-Free hold ended");
                return;
            }
            if (_hdVoice)
            {
                CheckVoiceLocked(session, now);
                return;
            }
            long lastAudio = Volatile.Read(ref _lastAudio);
            long silent = now - lastAudio;
            long sinceStart = now - _lastStart;
            if (lastAudio > _lastStart)
            {
                if (silent >= StallAfterMs && sinceStart >= RestartEveryMs)
                {
                    _startTries = 0;
                    SendStartLocked(session, now, $"stalled {silent} ms");
                    ArmLocked(FirstAudioMs);
                    return;
                }
                ArmLocked(Math.Max(StallAfterMs - silent, RestartEveryMs - sinceStart));
                return;
            }
            if (_startTries < StartTries)
            {
                long wait = StartWaitMs;
                if (sinceStart >= wait)
                {
                    SendStartLocked(session, now, $"no audio {sinceStart} ms after START{(_micOn ? "" : ", mic not reported on")}");
                    sinceStart = 0;
                }
                ArmLocked(wait - sinceStart);
                return;
            }
            if (sinceStart < NoAudioGiveUpMs)
            {
                ArmLocked(NoAudioGiveUpMs - sinceStart);
                return;
            }
            Log.Warn("mic", $"no audio from the AirPods after {StartTries} STARTs, giving up until audio comes or capture starts again");
            _noAudio = true;
            UpdateStatusLocked("no audio from the AirPods");
        }
    }

    private void CheckVoiceLocked(AapSession session, long now)
    {
        long lastAudio = Volatile.Read(ref _lastAudio);
        long silent = now - lastAudio;
        long sinceStart = now - _lastStart;
        if (lastAudio > _lastStart)
        {
            if (silent >= StallAfterMs && sinceStart >= RestartEveryMs)
            {
                Log.Info("mic", $"voice link stop sent to {Mac.Format(session.Address)} (stalled {silent} ms)");
                _ = WriteStopAsync(session, voice: true);
                SendStartLocked(session, now, $"stalled {silent} ms");
                ArmLocked(VoiceNoAudioMs);
                return;
            }
            ArmLocked(Math.Max(StallAfterMs - silent, RestartEveryMs - sinceStart));
            return;
        }
        if (sinceStart < VoiceNoAudioMs)
        {
            ArmLocked(VoiceNoAudioMs - sinceStart);
            return;
        }
        Log.Warn("mic", $"no HD voice audio {sinceStart} ms after the voice link start, giving up until audio comes or capture starts again");
        _noAudio = true;
        UpdateStatusLocked("no HD voice audio");
    }

    private void OnPacket(ReadOnlySpan<byte> packet)
    {
        if (packet.Length == 13 && packet[0] == 0x04 && packet[2] == 0x04 && packet[4] == 0x0E)
        {
            lock (_lock)
            {
                bool callAudio = (packet[12] & 0x01) != 0 && !_disableHandsFree;
                _micOn = (packet[12] & 0x20) != 0;
                if (_micOn && _startSent && !_started && !_hdVoice)
                {
                    _started = true;
                    UpdateStatusLocked("mic on reported");
                }
                if (callAudio != _reportedCallAudio && _session is not null && !_hdVoice)
                {
                    _reportedCallAudio = callAudio;
                    Log.Info("mic", $"Hands-Free call audio {(callAudio ? "started" : "ended")} (AirPods report)");
                    SetHandsFreeLocked(_reportedCallAudio || _linkCallAudio, _handsFreeMic, "Hands-Free call audio");
                }
            }
            return;
        }
        if (packet.Length < HeaderLength
            || packet[0] != 0x04 || packet[2] != 0x04 || packet[4] != 0x58 || packet[6] != 0x01 || packet[7] != 0x00)
        {
            return;
        }
        if (!_capturing)
        {
            Volatile.Write(ref _lastAudio, Environment.TickCount64);
            return;
        }
        byte[] data = ArrayPool<byte>.Shared.Rent(packet.Length);
        packet.CopyTo(data);
        Enqueue(new Work(WorkKind.StereoMic, data, packet.Length, Environment.TickCount64, default, null));
    }

    private void OnVoiceLink(VoiceLink link)
    {
        lock (_lock)
        {
            if (link.State == VoiceLinkState.Failed && _hdVoice && _startSent && !_voiceFailed)
            {
                Log.Warn("mic", "voice link failed: no codec worked");
                _voiceFailed = true;
                UpdateStatusLocked("voice link failed");
            }
        }
        Enqueue(new Work(WorkKind.VoiceLink, null, 0, Environment.TickCount64, link, null));
    }

    private void OnVoiceData(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }
        byte[] copy = ArrayPool<byte>.Shared.Rent(data.Length);
        data.CopyTo(copy);
        Enqueue(new Work(WorkKind.Voice, copy, data.Length, Environment.TickCount64, default, null));
    }

    private void Enqueue(Work work)
    {
        lock (_queueLock)
        {
            _queue.Enqueue(work);
            while (_queue.Peek() is { Data: { } old } oldest && work.Tick - oldest.Tick > MaxBacklogMs)
            {
                _queue.Dequeue();
                ArrayPool<byte>.Shared.Return(old);
                _droppedPackets++;
            }
        }
        _queued.Set();
    }

    private void RunMicThread()
    {
        Native.MakeAudioThread();
        Native.wpn_fp_set_ftz_daz();
        while (true)
        {
            _queued.WaitOne();
            while (true)
            {
                Work work;
                lock (_queueLock)
                {
                    if (!_queue.TryDequeue(out work))
                    {
                        break;
                    }
                }
                if (work.Done is { } done)
                {
                    ResetMicThreadState();
                    done.Set();
                    continue;
                }
                try
                {
                    switch (work.Kind)
                    {
                        case WorkKind.StereoMic:
                            ProcessPacket(work.Data.AsSpan(0, work.Length), work.Tick);
                            break;
                        case WorkKind.VoiceLink:
                            ApplyVoiceLink(work.Link);
                            break;
                        case WorkKind.Voice:
                            ProcessVoice(work.Data.AsSpan(0, work.Length), work.Tick);
                            break;
                    }
                }
                catch (Exception e)
                {
                    Log.Error("mic", "audio packet failed", e);
                }
                finally
                {
                    if (work.Data is { } data)
                    {
                        ArrayPool<byte>.Shared.Return(data);
                    }
                }
            }
        }
    }

    private void ResetStream()
    {
        _flush = false;
        _fill = 0;
        _errors = 0;
        _inputMeter = default;
        _outputMeter = default;
        _levelLogTick = _timingLogTick = Environment.TickCount64;
    }

    private void ProcessPacket(ReadOnlySpan<byte> packet, long now)
    {
        if (_flush)
        {
            ResetStream();
            _decoder?.Flush();
            _position = -1;
        }
        if (_decoder is null && !TryCreateNative())
        {
            return;
        }
        bool audio = false;
        int offset = HeaderLength;
        while (packet.Length - offset >= RecordHeaderLength)
        {
            int length = packet[offset + 4];
            int start = offset + RecordHeaderLength;
            if (length == 0 || start + length > packet.Length)
            {
                break;
            }
            TrackPosition(BinaryPrimitives.ReadUInt32LittleEndian(packet[offset..]));
            audio |= Decode(packet.Slice(start, length), now);
            offset = start + length;
        }
        if (audio)
        {
            OnDecoded(now, voice: false);
        }
    }

    private void ApplyVoiceLink(VoiceLink link)
    {
        if (link.State == VoiceLinkState.Up && _voice?.Link == link)
        {
            return;
        }
        _downlink?.Dispose();
        _downlink = null;
        _voice?.Dispose();
        _voice = null;
        if (link.State != VoiceLinkState.Up)
        {
            return;
        }
        try
        {
            _voice = VoiceDecoder.Create(link);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            Log.Error("mic", "voice decoder init failed", e);
            lock (_lock)
            {
                _voiceNativeFailed = true;
                UpdateStatusLocked("voice decoder init failed");
            }
            return;
        }
        lock (_lock)
        {
            if (_voiceNativeFailed)
            {
                _voiceNativeFailed = false;
                UpdateStatusLocked("voice decoder created");
            }
        }
        _fill = 0;
        _position = Environment.TickCount64 * (VoiceDecoder.OutputRate / 1000);
        if (_voice?.TakeSilence() is { } silence)
        {
            SendDownlink(silence);
        }
        StartDownlink(link);
    }

    private void StartDownlink(VoiceLink link)
    {
        AapSession? session;
        lock (_lock)
        {
            session = _session;
        }
        if (_voice is null || session is null)
        {
            return;
        }
        try
        {
            _downlink = VoiceEncoder.Start(link, session);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            Log.Error("mic", "voice encoder init failed", e);
        }
    }

    private void ProcessVoice(ReadOnlySpan<byte> data, long now)
    {
        if (_voice is null)
        {
            return;
        }
        if (_flush)
        {
            ResetStream();
        }
        _voice.Push(data);
        bool audio = false;
        int samples;
        while ((samples = _voice.Next(_pcm.AsSpan(_fill))) > 0)
        {
            audio = true;
            _downlink?.AdvanceLink(samples);
            if (!_capturing)
            {
                _position += samples;
                continue;
            }
            foreach (float sample in _pcm.AsSpan(_fill, samples))
            {
                _inputMeter.Add(sample);
            }
            _fill += samples;
            Emit(now);
        }
        if (_voice.TakeSilence() is { } silence)
        {
            SendDownlink(silence);
        }
        if (audio)
        {
            OnDecoded(now, voice: true);
        }
    }

    private void OnDecoded(long now, bool voice)
    {
        if (voice != Volatile.Read(ref _hdVoice))
        {
            return;
        }
        Volatile.Write(ref _lastAudio, now);
        if (_status != MicStatus.Live)
        {
            lock (_lock)
            {
                if (_capturing && _startSent && (!_started || _startFailed || _noAudio || _voiceFailed))
                {
                    if (_noAudio)
                    {
                        ArmLocked(StallAfterMs);
                    }
                    _started = true;
                    _startFailed = false;
                    _noAudio = false;
                    _voiceFailed = false;
                    UpdateStatusLocked("decoded audio");
                }
            }
        }
    }

    private void SendDownlink(byte[] silence)
    {
        AapSession? session;
        lock (_lock)
        {
            session = _session;
        }
        if (session is not null)
        {
            _ = WriteDownlinkAsync(session, silence);
        }
    }

    private static async Task WriteDownlinkAsync(AapSession session, byte[] silence)
    {
        if (!await session.WriteVoiceAsync(ServicePipes.VoiceSilence, silence).ConfigureAwait(false))
        {
            Log.Warn("mic", "downlink silence write failed");
        }
    }

    private void OnCallAudioChanged(bool on)
    {
        lock (_lock)
        {
            if (on == _linkCallAudio || _session is null || _hdVoice)
            {
                return;
            }
            _linkCallAudio = on;
            Log.Info("mic", $"Hands-Free call audio {(on ? "starting" : "ended")} (call audio link)");
            SetHandsFreeLocked(_reportedCallAudio || _linkCallAudio, _handsFreeMic, "Hands-Free call audio link");
        }
    }

    private void OnHandsFreePoll()
    {
        ulong address;
        lock (_lock)
        {
            if (!StreamingLocked || _hdVoice || _session is not { } session)
            {
                return;
            }
            address = session.Address;
        }
        bool inUse = HandsFreeMicInUse(address);
        lock (_lock)
        {
            if (!StreamingLocked || _hdVoice || _session?.Address != address)
            {
                return;
            }
            if (inUse != _handsFreeMic)
            {
                Log.Info("mic", $"Hands-Free mic {(inUse ? "opened" : "closed")} by an app");
                SetHandsFreeLocked(_handsFreeAudio, inUse, "Hands-Free mic");
            }
            _handsFreePoll.Change(HandsFreePollMs, Timeout.Infinite);
        }
    }

    private bool HandsFreeMicInUse(ulong address) =>
        !_settings.Get(address).DisableHandsFree && Native.wpn_bt_handsfree_mic_in_use(address) == 1;

    private void CheckHandsFreeMicLocked(AapSession session)
    {
        _handsFreeMic = HandsFreeMicInUse(session.Address);
        if (_handsFreeMic)
        {
            Log.Info("mic", "Hands-Free mic in use by an app, no START");
            UpdateStatusLocked("Hands-Free mic");
        }
    }

    private void SetHandsFreeLocked(bool audio, bool mic, string reason)
    {
        bool wasInUse = _handsFreeAudio || _handsFreeMic;
        _handsFreeAudio = audio;
        _handsFreeMic = mic;
        bool inUse = audio || mic;
        if (inUse == wasInUse || _session is not { } session)
        {
            return;
        }
        if (inUse)
        {
            HoldLocked(reason);
            UpdateStatusLocked(reason);
            return;
        }
        CompleteHandsFreeEndedLocked();
        if (StreamingLocked && !_startSent && IsReady(session))
        {
            TryStartLocked(session, $"{reason} ended");
        }
    }

    private void HoldLocked(string reason)
    {
        _holdUntil = Environment.TickCount64 + HandsFreeHoldMs;
        Log.Info("mic", $"no START for {HandsFreeHoldMs} ms ({reason})");
        if (_startSent && _session is { } session)
        {
            _ = StopLocked(session, reason);
            if (StreamingLocked && !_handsFreeAudio && !_handsFreeMic)
            {
                TryStartLocked(session, $"{reason}, hold ended");
            }
        }
    }

    private void TryStartLocked(AapSession session, string reason)
    {
        long now = Environment.TickCount64;
        if (now < _holdUntil)
        {
            UpdateStatusLocked(reason);
            ArmLocked(_holdUntil - now);
            return;
        }
        if (!_hdVoice)
        {
            CheckHandsFreeMicLocked(session);
            if (_handsFreeMic)
            {
                return;
            }
        }
        BeginWaitLocked(now, reason);
        SendStartLocked(session, now, reason);
    }

    private void ResetHandsFreeLocked()
    {
        _handsFreeAudio = false;
        _reportedCallAudio = false;
        _linkCallAudio = false;
        _handsFreeMic = false;
        CompleteHandsFreeEndedLocked();
    }

    private void CompleteHandsFreeEndedLocked()
    {
        _handsFreeEnded?.TrySetResult();
        _handsFreeEnded = null;
    }

    private bool TryCreateNative()
    {
        if (_nativeFailed)
        {
            return false;
        }
        try
        {
            _decoder = FfmpegDecoder.StereoMic();
            Log.Info("mic", "decoder created");
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            Log.Error("mic", "decoder init failed", e);
            lock (_lock)
            {
                _nativeFailed = true;
                UpdateStatusLocked("decoder init failed");
            }
            return false;
        }
    }

    private void TrackPosition(uint timestamp)
    {
        if (_position < 0)
        {
            _position = (long)timestamp * 2;
        }
        else
        {
            int lost = unchecked((int)(timestamp - _nextTimestamp));
            if (lost > 0)
            {
                _position += (long)lost * 2;
            }
        }
        _nextTimestamp = timestamp + AuTicks;
    }

    private bool Decode(ReadOnlySpan<byte> au, long now)
    {
        int samples = _decoder!.Decode(au, _pcm.AsSpan(_fill));
        if (samples < 0)
        {
            _nextTimestamp -= AuTicks;
            if (++_errors >= MaxConsecutiveErrors)
            {
                _decoder.Flush();
                _errors = 0;
                if (now - _lastDecoderFlushLog >= 1000)
                {
                    _lastDecoderFlushLog = now;
                    Log.Warn("mic", $"{MaxConsecutiveErrors} AUs rejected in a row, decoder flushed");
                }
            }
            return false;
        }
        _errors = 0;
        if (samples == 0)
        {
            return false;
        }
        foreach (float sample in _pcm.AsSpan(_fill, samples))
        {
            _inputMeter.Add(sample);
        }
        _fill += samples;
        Emit(now);
        return true;
    }

    private void Emit(long now)
    {
        IMicStage? model = _model.TakeSwap();
        IMicStage? enhancement = _enhancement.TakeSwap();
        int ready = 0;
        if (model is null && enhancement is null)
        {
            ready = _fill;
            ApplyGain(_pcm.AsSpan(0, ready));
        }
        else
        {
            for (; _fill - ready >= Denoiser.FrameSize; ready += Denoiser.FrameSize)
            {
                Span<float> frame = _pcm.AsSpan(ready, Denoiser.FrameSize);
                long start = Stopwatch.GetTimestamp();
                model = RunStage(_model, model, frame);
                ApplyGain(frame);
                enhancement = RunStage(_enhancement, enhancement, frame);
                long took = Stopwatch.GetTimestamp() - start;
                _frames++;
                if (took > FrameBudgetTicks)
                {
                    _lateFrames++;
                }
                _slowestFrameTicks = Math.Max(_slowestFrameTicks, took);
            }
            if (ready == 0)
            {
                return;
            }
        }
        for (int i = 0; i < ready; i++)
        {
            short sample = SoftLimiter.ToPcm16(_pcm[i]);
            _output[i] = sample;
            _outputMeter.Add(sample / 32768f);
        }
        _mic.Write(_output.AsSpan(0, ready), _position);
        Written?.Invoke(_output.AsSpan(0, ready), _position);
        _position += ready;
        _fill -= ready;
        _pcm.AsSpan(ready, _fill).CopyTo(_pcm);
        if (now - _levelLogTick >= LevelLogIntervalMs)
        {
            _levelLogTick = now;
            Log.Info("mic", $"level in {_inputMeter.Take()} | out {_outputMeter.Take()} | model {_model.ActiveOption?.Id ?? "none"}, enhancement {_enhancement.ActiveOption?.Id ?? "off"}, gain {MakeUpGain:0.00}");
        }
        if (now - _timingLogTick >= TimingLogIntervalMs)
        {
            _timingLogTick = now;
            LogTiming();
        }
    }

    private void LogTiming()
    {
        int dropped;
        lock (_queueLock)
        {
            dropped = _droppedPackets;
            _droppedPackets = 0;
        }
        if (_lateFrames > 0 || dropped > 0)
        {
            double slowestMs = _slowestFrameTicks * 1000.0 / Stopwatch.Frequency;
            Log.Warn("mic", $"behind real time: {_lateFrames} of {_frames} frames over 10 ms (slowest {slowestMs:0.0} ms), {dropped} packets dropped");
        }
        _frames = 0;
        _lateFrames = 0;
        _slowestFrameTicks = 0;
    }

    private static void ApplyGain(Span<float> samples)
    {
        foreach (ref float sample in samples)
        {
            sample *= MakeUpGain;
        }
    }

    private IMicStage? RunStage(StageSlot slot, IMicStage? stage, Span<float> frame)
    {
        if (stage is null)
        {
            return null;
        }
        try
        {
            stage.Process(frame);
            return stage;
        }
        catch (Exception e)
        {
            string? id = slot.FailActive(e);
            lock (_lock)
            {
                slot.ForgetLocked(id);
                StageStopped?.Invoke(_session?.Address ?? 0);
            }
            return null;
        }
    }

    private void RequestStagesLocked(MicConfig config)
    {
        MicMode mode = config.EffectiveMode(_mode);
        _model.RequestLocked(MicCatalog.FindModel(mode, config.Models[mode]));
        _enhancement.RequestLocked(config.Enhancement is { } id ? MicCatalog.FindEnhancement(id) : null);
    }

    private void ReportLocked(MicSlot slot, string? id, StageLoad load, string? code) => StageChanged?.Invoke(_session?.Address ?? 0, slot, id, load, code);

    private void BeginWaitLocked(long now, string reason)
    {
        _startTries = 0;
        _noAudio = false;
        Volatile.Write(ref _lastAudio, now);
        ArmLocked(StartWaitMs);
        UpdateStatusLocked(reason);
    }

    private void SendStartLocked(AapSession session, long now, string reason)
    {
        Log.Info("mic", $"{(_hdVoice ? "voice link start" : "START")} sent to {Mac.Format(session.Address)} ({reason})");
        _startTries++;
        _startSent = true;
        _lastStart = now;
        _voiceFailed = false;
        _ = SendStartAsync(session, _hdVoice);
    }

    private async Task SendStartAsync(AapSession session, bool voice)
    {
        bool ok = voice
            ? await session.WriteVoiceAsync(ServicePipes.VoiceControl, VoiceOn).ConfigureAwait(false)
            : await session.WriteAsync(StartMicrophone).ConfigureAwait(false);
        if (!ok)
        {
            Log.Warn("mic", "START write failed");
        }
        lock (_lock)
        {
            if (!_startSent || _session != session || (!ok &&(_connections.Session != session || session.Completion.IsCompleted)))
            {
                return;
            }
            _startFailed = !ok;
            UpdateStatusLocked(ok ? "START written" : "START write failed");
        }
    }

    private Task StopLocked(AapSession session, string reason)
    {
        _startSent = false;
        _started = false;
        _startFailed = false;
        _noAudio = false;
        _voiceFailed = false;
        _timer.Change(Timeout.Infinite, Timeout.Infinite);
        Log.Info("mic", $"{(_hdVoice ? "voice link stop" : "STOP")} sent to {Mac.Format(session.Address)} ({reason})");
        return WriteStopAsync(session, _hdVoice);
    }

    private static async Task WriteStopAsync(AapSession session, bool voice)
    {
        bool ok = voice
            ? await session.WriteVoiceAsync(ServicePipes.VoiceControl, VoiceOff).ConfigureAwait(false)
            : await session.WriteAsync(StopMicrophone).ConfigureAwait(false);
        if (!ok)
        {
            Log.Warn("mic", "STOP write failed");
        }
    }

    private void UpdateStatusLocked(string reason)
    {
        if (_session is not null && !_stereoMic && !_hdVoice)
        {
            _faultCode = null;
            SetStatusLocked(MicStatus.Unsupported, reason);
            return;
        }
        if (!_capturing)
        {
            _faultCode = null;
            SetStatusLocked(_appCapture == CaptureState.Unavailable ? MicStatus.Problem : MicStatus.NotActive, reason);
            return;
        }
        bool off = _session is null || _handsFreeAudio || _handsFreeMic;
        string? fault = off ? null : _nativeFailed || (_hdVoice && _voiceNativeFailed) ? "M1" : _startFailed ? "M2" : _hdVoice && (_voiceFailed || _noAudio) ? "M6" : _noAudio ? "M5" : null;
        _faultCode = fault;
        SetStatusLocked(off ? MicStatus.NotActive : fault is not null ? MicStatus.Problem : _started ? MicStatus.Live : MicStatus.Starting, reason);
    }

    private long StartWaitMs => _micOn ? FirstAudioMs : MicOnReportMs;

    private void ArmLocked(long dueMs) => _timer.Change(Math.Max(dueMs, 1), Timeout.Infinite);

    private void SetStatusLocked(MicStatus status, string reason)
    {
        if (_status == status)
        {
            return;
        }
        Log.Info("mic", $"status {_status} -> {status} ({reason})");
        _status = status;
        StatusChanged?.Invoke(status);
    }

    private static bool IsReady(AapSession session) => session.State.Status == SessionStatus.Ready;

    private sealed class StageSlot(string kind, Lock gate, Action<string?, StageLoad, string?> report)
    {
        private string? _requested;
        private string? _published;
        private int _generation;
        private Swap? _pending;
        private IMicStage? _active;

        public MicOption? ActiveOption { get; private set; }

        public void RequestLocked(MicOption? option)
        {
            string? id = option?.Id;
            if (id == _requested)
            {
                return;
            }
            _requested = id;
            int generation = ++_generation;
            if (option?.Create is null)
            {
                DisposeLater(PublishLocked(new Swap(option, null)));
                report(id, StageLoad.Ready, null);
                return;
            }
            Log.Info("mic", $"{kind} {id} loading");
            report(id, StageLoad.Loading, null);
            _ = Task.Run(() => Create(option, generation));
        }

        public void ResetLocked()
        {
            if (_requested != _published)
            {
                Log.Info("mic", $"{kind} {_requested} load dropped (detached)");
                report(_requested, StageLoad.Failed, null);
            }
            _generation++;
            _requested = null;
            _published = null;
            DisposeLater(Interlocked.Exchange(ref _pending, null)?.Stage);
            DisposeLater(_active);
            _active = null;
            ActiveOption = null;
        }

        public IMicStage? TakeSwap()
        {
            if (Volatile.Read(ref _pending) is null || Interlocked.Exchange(ref _pending, null) is not { } swap)
            {
                return _active;
            }
            DisposeLater(_active);
            _active = swap.Stage;
            ActiveOption = swap.Option;
            Log.Info("mic", $"{kind} -> {swap.Option?.Id ?? "off"}");
            return _active;
        }

        public string? FailActive(Exception e)
        {
            string? id = ActiveOption?.Id;
            Log.Error("mic", $"{kind} {id} failed while running, dropped", e);
            DisposeLater(_active);
            _active = null;
            ActiveOption = null;
            return id;
        }

        public void ForgetLocked(string? id)
        {
            if (_requested == id)
            {
                _requested = null;
            }
            if (_published == id)
            {
                _published = null;
            }
        }

        private void Create(MicOption option, int generation)
        {
            IMicStage stage;
            long start = Environment.TickCount64;
            try
            {
                stage = option.Create!();
            }
            catch (Exception e)
            {
                lock (gate)
                {
                    Log.Error("mic", $"{kind} {option.Id} could not be created, keeping {_published ?? "off"}", e);
                    if (generation == _generation)
                    {
                        _requested = _published;
                        bool file = e is IOException or UnauthorizedAccessException or InvalidDataException;
                        report(option.Id, StageLoad.Failed, file ? "M4" : "M0");
                    }
                }
                return;
            }
            Log.Info("mic", $"{kind} {option.Id} created in {Environment.TickCount64 - start} ms");
            IMicStage? unused;
            lock (gate)
            {
                if (generation == _generation)
                {
                    unused = PublishLocked(new Swap(option, stage));
                    report(option.Id, StageLoad.Ready, null);
                }
                else
                {
                    unused = stage;
                }
            }
            unused?.Dispose();
        }

        private IMicStage? PublishLocked(Swap swap)
        {
            _published = swap.Option?.Id;
            return Interlocked.Exchange(ref _pending, swap)?.Stage;
        }

        private static void DisposeLater(IMicStage? stage)
        {
            if (stage is not null)
            {
                _ = Task.Run(stage.Dispose);
            }
        }
    }

    private sealed record Swap(MicOption? Option, IMicStage? Stage);

    private enum WorkKind
    {
        Reset,
        StereoMic,
        VoiceLink,
        Voice,
    }

    private readonly record struct Work(WorkKind Kind, byte[]? Data, int Length, long Tick, VoiceLink Link, ManualResetEventSlim? Done);

    private struct LevelMeter
    {
        private double _sum;
        private float _peak;
        private int _count;

        public void Add(float sample)
        {
            _sum += sample * sample;
            _peak = MathF.Max(_peak, MathF.Abs(sample));
            _count++;
        }

        public string Take()
        {
            string text = _count == 0 ? "no samples" : $"rms {Dbfs(Math.Sqrt(_sum / _count)):0.0} dBFS, peak {Dbfs(_peak):0.0} dBFS";
            this = default;
            return text;
        }

        private static double Dbfs(double value) => 20 * Math.Log10(Math.Max(value, 1e-6));
    }
}
