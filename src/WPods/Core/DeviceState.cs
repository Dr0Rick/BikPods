namespace WPods.Core;

[Flags]
public enum DeviceChange
{
    None = 0,
    Connection = 1 << 0,
    Identity = 1 << 1,
    Battery = 1 << 2,
    Ear = 1 << 3,
    ListeningMode = 1 << 4,
    Settings = 1 << 5,
    ConversationLevel = 1 << 6,
    HeartRate = 1 << 7,
    Keys = 1 << 8,
    Capabilities = 1 << 9,
    InitialReport = 1 << 10,
    StemModes = 1 << 11,
}

[Flags]
public enum DeviceCapabilities
{
    None = 0,
    ListeningMode = 1 << 0,
    Adaptive = 1 << 1,
    EarDetection = 1 << 2,
    ConversationAwareness = 1 << 3,
    OneBudAnc = 1 << 4,
    PersonalizedVolume = 1 << 5,
    AllowOff = 1 << 6,
    MicSide = 1 << 7,
    PressSpeed = 1 << 8,
    HoldDuration = 1 << 9,
    ToneVolume = 1 << 10,
    HearingAid = 1 << 11,
    HeartRate = 1 << 12,
    MediaAssist = 1 << 13,
}

public enum SessionStatus
{
    Initializing,
    Ready,
    NoResponse,
}

public enum ListeningMode : byte
{
    Off = 1,
    NoiseCancellation = 2,
    Transparency = 3,
    Adaptive = 4,
}

public enum MicSide : byte
{
    Automatic = 0,
    Right = 1,
    Left = 2,
}

public enum PressSpeed : byte
{
    Default = 0,
    Slower = 1,
    Slowest = 2,
}

public enum HoldDuration : byte
{
    Default = 0,
    Shorter = 1,
    Shortest = 2,
}

[Flags]
public enum StemModes : byte
{
    None = 0,
    Off = 0x01,
    NoiseCancellation = 0x02,
    Transparency = 0x04,
    Adaptive = 0x08,
}

public enum EarStatus : byte
{
    InEar,
    OutOfEar,
    InCase,
    Disconnected,
    Unknown,
}

public enum BatteryStatus : byte
{
    Unknown,
    Charging,
    Discharging,
    Disconnected,
}

public readonly record struct Battery(byte? Percent, BatteryStatus Status);

internal sealed record PodSettings
{
    public static readonly PodSettings None = new();

    public ListeningMode? ListeningMode { get; init; }
    public bool? ConversationAwareness { get; init; }
    public bool? PersonalizedVolume { get; init; }
    public bool? OneBudAnc { get; init; }
    public PressSpeed? PressSpeed { get; init; }
    public HoldDuration? HoldDuration { get; init; }
    public byte? ToneVolume { get; init; }
    public bool? HearingAidEnrolled { get; init; }
    public bool HearingAidEnabled { get; init; }
    public bool? MediaAssistCalls { get; init; }
    public bool? MediaAssistMedia { get; init; }
}

public enum HeartRateStatus
{
    Off,
    Starting,
    Streaming,
    NoReading,
    Failed,
}

public sealed class DeviceState
{
    private const byte NotReported = 0xFF;
    private const int Left = 0;
    private const int Right = 1;
    private const int Case = 2;
    private const int Headphone = 3;

    private readonly byte[] _settings = CreateSettings();
    private readonly Battery[] _batteries = new Battery[4];
    private byte _hearingAidEnabled = NotReported;
    private byte[]? _mediaAssist;
    private DeviceCapabilities _baseline;
    private byte _primaryPod;
    private bool _budRoleSeen;
    private readonly List<(int Id, byte Mode)> _sentModes = [];
    private int _sentModeId;
    private long _sentModesUntil;
    private byte _deviceMode;
    private bool _batteryReported;
    private DeviceState? _previous;

    internal DeviceState(DeviceCapabilities remembered, DeviceCapabilities baseline, PodSettings rememberedSettings)
    {
        Reported = remembered;
        _baseline = baseline;
        Capabilities = remembered | baseline;
        RememberedSettings = rememberedSettings;
    }

    public SessionStatus Status { get; internal set; }

    public DeviceCapabilities Capabilities { get; private set; }

    internal DeviceCapabilities Reported { get; private set; }

    public bool InitialReportDone { get; private set; }

    internal PodSettings RememberedSettings { get; }

    public string? Name { get; internal set; }
    public string? ModelNumber { get; internal set; }
    public string? ModelName { get; internal set; }

    public Battery LeftBattery => _batteries[Left];
    public Battery RightBattery => _batteries[Right];
    public Battery CaseBattery => _batteries[Case];
    public Battery HeadphoneBattery => _batteries[Headphone];

    public EarStatus? PrimaryEar { get; internal set; }
    public EarStatus? SecondaryEar { get; internal set; }

    public EarStatus? LeftEar => _primaryPod switch
    {
        Aap.LeftComponent => PrimaryEar,
        Aap.RightComponent => SecondaryEar,
        _ => null,
    };

    public EarStatus? RightEar => _primaryPod switch
    {
        Aap.LeftComponent => SecondaryEar,
        Aap.RightComponent => PrimaryEar,
        _ => null,
    };

    public ListeningMode? ListeningMode => _settings[Aap.ListeningModeId] is >= 1 and <= 4 and var v ? (ListeningMode)v : null;
    public bool? EarDetection => Flag(Aap.EarDetectionId);
    public bool? ConversationAwareness => Flag(Aap.ConversationAwarenessId);
    public bool? PersonalizedVolume => Flag(Aap.PersonalizedVolumeId);
    public bool? AllowOff => Flag(Aap.AllowOffId);
    public bool? OneBudAnc => Flag(Aap.OneBudAncId);
    public StemModes? StemModes => _settings[Aap.StemModesId] is var v && v != NotReported ? (StemModes)v : null;
    public MicSide? MicSide => _settings[Aap.MicSideId] is <= 2 and var v ? (MicSide)v : null;
    public PressSpeed? PressSpeed => _settings[Aap.PressSpeedId] is <= 2 and var v ? (PressSpeed)v : null;
    public HoldDuration? HoldDuration => _settings[Aap.HoldDurationId] is <= 2 and var v ? (HoldDuration)v : null;
    public byte? ToneVolume => _settings[Aap.ToneVolumeId] is var v && v != NotReported ? Math.Min(v, (byte)100) : null;
    public bool? HearingAidEnrolled => Flag(Aap.HearingAidId);
    public bool HearingAidEnabled => _hearingAidEnabled == 1 && _settings[Aap.HearingAssistId] == 1;
    public bool? MediaAssistCalls => MediaAssistOn(Aap.MediaAssistCallsOffset);
    public bool? MediaAssistMedia => MediaAssistOn(Aap.MediaAssistMediaOffset);

    internal byte HearingAidEnabledByte => _hearingAidEnabled;
    internal bool? HearingAssist => Flag(Aap.HearingAssistId);
    internal byte[]? MediaAssistRecord => _mediaAssist;

    public byte? ConversationLevel { get; internal set; }

    public HeartRateStatus HeartRate { get; internal set; }
    public byte? HeartRateBpm { get; internal set; }
    public byte HeartRateConfidence { get; internal set; }
    public bool HeartRateAvailable { get; internal set; }

    public bool HeartRateSupported => (Capabilities & DeviceCapabilities.HeartRate) != 0;

    internal DeviceChange Observe(DeviceCapabilities capabilities)
    {
        Reported |= capabilities;
        return UpdateCapabilities();
    }

    internal void FinishInitialReport() => InitialReportDone = true;

    internal void CarryOver(DeviceState previous) => _previous = previous;

    internal bool IsCarryOver => _previous is not null;

    internal DeviceState BatterySource => _batteryReported || _previous is null ? this : _previous.BatterySource;

    internal DeviceState EarSource => LeftEar is not null || RightEar is not null || _previous is null ? this : _previous.EarSource;

    internal PodSettings GetPodSettings(PodSettings fallback) => new()
    {
        ListeningMode = ListeningMode ?? fallback.ListeningMode,
        ConversationAwareness = ConversationAwareness ?? fallback.ConversationAwareness,
        PersonalizedVolume = PersonalizedVolume ?? fallback.PersonalizedVolume,
        OneBudAnc = OneBudAnc ?? fallback.OneBudAnc,
        PressSpeed = PressSpeed ?? fallback.PressSpeed,
        HoldDuration = HoldDuration ?? fallback.HoldDuration,
        ToneVolume = ToneVolume ?? fallback.ToneVolume,
        HearingAidEnrolled = HearingAidEnrolled ?? fallback.HearingAidEnrolled,
        HearingAidEnabled = HearingAidEnrolled is null ? fallback.HearingAidEnabled : HearingAidEnabled,
        MediaAssistCalls = MediaAssistCalls ?? fallback.MediaAssistCalls,
        MediaAssistMedia = MediaAssistMedia ?? fallback.MediaAssistMedia,
    };

    internal DeviceChange SetBaseline(DeviceCapabilities baseline)
    {
        _baseline = baseline;
        return UpdateCapabilities();
    }

    internal bool SetSetting(byte id, byte value)
    {
        if (_settings[id] == value)
        {
            return false;
        }
        _settings[id] = value;
        return true;
    }

    internal bool SetHearingAidEnabled(byte value)
    {
        if (_hearingAidEnabled == value)
        {
            return false;
        }
        _hearingAidEnabled = value;
        return true;
    }

    internal bool SetMediaAssist(ReadOnlySpan<byte> record)
    {
        if (_mediaAssist is { } current && record.SequenceEqual(current))
        {
            return false;
        }
        _mediaAssist = record.ToArray();
        return true;
    }

    internal DeviceChange SetPrimaryPod(byte component, bool fromBudRole)
    {
        if (!fromBudRole && _budRoleSeen)
        {
            if (component != _primaryPod)
            {
                Log.Warn("aap", $"0x04 battery order says primary={PodName(component)}, bud role 0x08 says {PodName(_primaryPod)}; keeping the bud role");
            }
            return DeviceChange.None;
        }
        _budRoleSeen |= fromBudRole;
        if (component == _primaryPod)
        {
            return DeviceChange.None;
        }
        EarStatus? left = LeftEar;
        EarStatus? right = RightEar;
        Log.Info("aap", $"primary bud {PodName(_primaryPod)} -> {PodName(component)} (source: {(fromBudRole ? "0x08 bud role" : "first pod in 0x04 battery packet")})");
        _primaryPod = component;
        return left == LeftEar && right == RightEar ? DeviceChange.None : DeviceChange.Ear;
    }

    internal const int ListeningModeQuietMs = 3000;

    internal int PushListeningMode(byte mode)
    {
        int id = ++_sentModeId;
        _sentModes.Add((id, mode));
        _sentModesUntil = Environment.TickCount64 + ListeningModeQuietMs;
        return id;
    }

    internal bool IsNewestListeningMode(int id) => _sentModes.Count > 0 && _sentModes[^1].Id == id;

    internal bool DropListeningMode(int id)
    {
        int index = _sentModes.FindIndex(e => e.Id == id);
        if (index < 0)
        {
            return false;
        }
        _sentModes.RemoveAt(index);
        byte shown = _sentModes.Count > 0 ? _sentModes[^1].Mode : _deviceMode;
        return shown != 0 && SetSetting(Aap.ListeningModeId, shown);
    }

    internal bool ReportListeningMode(byte value)
    {
        _deviceMode = value;
        if (_sentModes.Count > 0)
        {
            int index = _sentModes.FindIndex(e => e.Mode == value);
            if (index >= 0)
            {
                _sentModes.RemoveRange(0, index + 1);
            }
            if (_sentModes.Count > 0)
            {
                _sentModesUntil = Environment.TickCount64 + ListeningModeQuietMs;
                Log.Info("aap", $"listening mode report {value} {(index >= 0 ? "matched" : "not requested")}, {_sentModes.Count} sent modes still waiting");
                return false;
            }
            Log.Info("aap", $"listening mode {value} reported, all sent modes confirmed");
        }
        return SetSetting(Aap.ListeningModeId, value);
    }

    internal (bool Changed, long WaitMs) ExpireListeningModes()
    {
        if (_sentModes.Count == 0)
        {
            return (false, 0);
        }
        long left = _sentModesUntil - Environment.TickCount64;
        if (left > 0)
        {
            return (false, left);
        }
        Log.Info("aap", $"{_sentModes.Count} sent listening modes not reported back, showing the device's {(_deviceMode == 0 ? "nothing" : _deviceMode.ToString())}");
        _sentModes.Clear();
        return (_deviceMode != 0 && SetSetting(Aap.ListeningModeId, _deviceMode), 0);
    }

    internal bool SetBattery(byte component, Battery battery)
    {
        int slot = component switch
        {
            0x01 => Headphone,
            0x02 => Right,
            0x04 => Left,
            0x08 => Case,
            _ => -1,
        };
        if (slot < 0)
        {
            return false;
        }
        bool first = !_batteryReported;
        _batteryReported = true;
        if (_batteries[slot] == battery && !first)
        {
            return false;
        }
        _batteries[slot] = battery;
        return true;
    }

    private DeviceChange UpdateCapabilities()
    {
        DeviceCapabilities capabilities = Reported | _baseline;
        if (Capabilities == capabilities)
        {
            return DeviceChange.None;
        }
        Capabilities = capabilities;
        return DeviceChange.Capabilities;
    }

    private static string PodName(byte component) => component switch
    {
        Aap.LeftComponent => "left",
        Aap.RightComponent => "right",
        Aap.HeadphoneComponent => "headphone",
        _ => "unknown",
    };

    private bool? MediaAssistOn(int offset) =>
        _mediaAssist is { } record ? record[offset] == 1 && _settings[Aap.HearingAssistId] == 1 : null;

    private bool? Flag(byte id) => _settings[id] switch
    {
        NotReported => null,
        1 => true,
        _ => false,
    };

    private static byte[] CreateSettings()
    {
        byte[] settings = new byte[0x40];
        Array.Fill(settings, NotReported);
        return settings;
    }
}
