using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using WPods.Audio;

namespace WPods.Core;

public enum MicMode
{
    Standard,
    VoiceIsolation,
    WideSpectrum,
}

public sealed record HostSettings
{
    public static readonly HostSettings Default = new();

    public bool DisableHandsFree { get; init; } = true;
    public bool LowLatency { get; init; }
    public bool LowLatencyMic { get; init; }
    [JsonConverter(typeof(MicModeJsonConverter))]
    public MicMode MicMode { get; init; }
    public int DuckPercent { get; init; } = DefaultDuckPercent;
    public bool HdVoice { get; init; }

    internal const int DefaultDuckPercent = 40;
    internal const int MinDuckPercent = 10;
    internal const int MaxDuckPercent = 90;
}

public sealed record UiPrefs
{
    public static readonly UiPrefs Default = new();

    public string Theme { get; init; } = "auto";
    public bool UseAccent { get; init; }
    public bool? ShowCasePopup { get; init; }
    public string Language { get; init; } = "system";
    public double WindowHeight { get; init; } = 640;
    public bool FirstRunDone { get; init; }
    public bool AutoSwitch { get; init; }
    public string? DismissedUpdate { get; init; }
    public bool MixerHideDisconnected { get; init; }
    public bool MixerHideDisabled { get; init; }
}

public sealed record MixerConfig(IReadOnlySet<string> Sources, IReadOnlyDictionary<string, int> Volumes)
{
    public const int DefaultVolume = 100;

    public static readonly MixerConfig Default = new(new HashSet<string>(), new Dictionary<string, int>());

    public bool Enabled { get; init; } = true;

    public int Volume(string id) => Volumes.GetValueOrDefault(id, DefaultVolume);
}

public readonly record struct Shortcut(int Vk, int Mods);

public sealed record HotkeyConfig(IReadOnlyDictionary<string, Shortcut>? Bindings, bool Sounds)
{
    public static readonly HotkeyConfig Default = new(null, true);
}

public sealed record MicConfig(IReadOnlySet<MicMode> Modes, IReadOnlyDictionary<MicMode, string> Models, string? Enhancement)
{
    public static readonly MicMode[] AllModes = Enum.GetValues<MicMode>();

    public static readonly MicConfig Default = new(new HashSet<MicMode>(AllModes), AllModes.ToDictionary(m => m, MicCatalog.DefaultModel), null);

    public MicMode EffectiveMode(MicMode saved)
    {
        MicMode mode = saved;
        for (int i = 0; i < AllModes.Length; i++)
        {
            if (Modes.Contains(mode))
            {
                return mode;
            }
            mode = mode switch
            {
                MicMode.VoiceIsolation => MicMode.Standard,
                MicMode.Standard => MicMode.WideSpectrum,
                _ => MicMode.VoiceIsolation,
            };
        }
        return saved;
    }

    public static bool TryParseModes(IReadOnlyList<string>? names, out HashSet<MicMode> modes)
    {
        modes = [];
        if (names is null || names.Count == 0)
        {
            return false;
        }
        foreach (string name in names)
        {
            if (!TryParseMode(name, out MicMode mode))
            {
                return false;
            }
            modes.Add(mode);
        }
        return true;
    }

    internal static bool TryParseMode(string? name, out MicMode mode) =>
        Enum.TryParse(name, ignoreCase: true, out mode) && Enum.IsDefined(mode) && !char.IsAsciiDigit(name[0]);
}

public sealed record DeviceModel(string Number, string Name);

public sealed class SettingsStore
{
    internal const StemModes DefaultStemModes = StemModes.NoiseCancellation | StemModes.Transparency;

    private const int KeyRecordSize = 8 + 16 + 16;

    private readonly Lock _lock = new();
    private readonly string _directory;
    private readonly string _settingsPath;
    private readonly string _keysPath;
    private readonly Dictionary<ulong, HostSettings> _devices = [];
    private readonly Dictionary<ulong, ProximityKeys> _keys = [];
    private readonly Dictionary<ulong, DeviceModel> _models = [];
    private readonly Dictionary<ulong, DeviceCapabilities> _capabilities = [];
    private readonly Dictionary<ulong, StemModes> _stemModes = [];
    private readonly Dictionary<ulong, bool> _earDetection = [];
    private readonly Dictionary<ulong, bool> _allowOff = [];
    private readonly Dictionary<ulong, MicSide> _micSide = [];
    private readonly Dictionary<ulong, PodSettings> _podSettings = [];
    private readonly Dictionary<ulong, DateTime> _pairingDates = [];
    private ulong _lastUsed;
    private UiPrefs _ui = UiPrefs.Default;
    private MicConfig _mic = MicConfig.Default;
    private MixerConfig _mixer = MixerConfig.Default;
    private HotkeyConfig _hotkeys = HotkeyConfig.Default;

    public SettingsStore()
        : this(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Brand.Name),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wpods", "device_settings.jsonl"))
    {
    }

    internal SettingsStore(string directory, string legacyFile)
    {
        _directory = directory;
        _settingsPath = Path.Combine(directory, "settings.json");
        _keysPath = Path.Combine(directory, "keys.bin");
        if (File.Exists(_settingsPath))
        {
            LoadSettings();
        }
        else if (File.Exists(legacyFile))
        {
            Migrate(legacyFile);
            SaveSettings();
        }
        if (File.Exists(_keysPath))
        {
            LoadKeys();
        }
        Log.Info("settings", $"loaded: lastUsed={(_lastUsed == 0 ? "none" : Mac.Format(_lastUsed))} devices={_devices.Count} models={_models.Count} capabilities={_capabilities.Count} keys={_keys.Count} language={_ui.Language} theme={_ui.Theme}");
    }

    public event Action<ulong, HostSettings>? HostSettingsChanged;

    public event Action<MicConfig>? MicConfigChanged;

    public bool LoadFailed { get; private set; }

    public ulong LastUsed
    {
        get
        {
            lock (_lock)
            {
                return _lastUsed;
            }
        }
        internal set
        {
            lock (_lock)
            {
                if (_lastUsed == value)
                {
                    return;
                }
                _lastUsed = value;
                SaveSettings();
                Log.Info("settings", $"lastUsed = {Mac.Format(value)}");
            }
        }
    }

    public UiPrefs Ui
    {
        get
        {
            lock (_lock)
            {
                return _ui;
            }
        }
    }

    public void SetUi(UiPrefs prefs)
    {
        lock (_lock)
        {
            if (_ui == prefs)
            {
                return;
            }
            _ui = prefs;
            SaveSettings();
        }
    }

    public MicConfig Mic
    {
        get
        {
            lock (_lock)
            {
                return _mic;
            }
        }
    }

    public void SetMic(MicConfig config)
    {
        try
        {
            lock (_lock)
            {
                _mic = config;
                SaveSettings();
            }
        }
        finally
        {
            MicConfigChanged?.Invoke(config);
        }
    }

    public MixerConfig Mixer
    {
        get
        {
            lock (_lock)
            {
                return _mixer;
            }
        }
    }

    public void SetMixer(MixerConfig config)
    {
        lock (_lock)
        {
            _mixer = config;
            SaveSettings();
        }
    }

    public HotkeyConfig Hotkeys
    {
        get
        {
            lock (_lock)
            {
                return _hotkeys;
            }
        }
    }

    public void SetHotkeys(HotkeyConfig config)
    {
        lock (_lock)
        {
            _hotkeys = config;
            SaveSettings();
        }
    }

    public HostSettings Get(ulong address) => Read(_devices, address, HostSettings.Default);

    public DeviceModel? GetModel(ulong address)
    {
        lock (_lock)
        {
            return _models.GetValueOrDefault(address);
        }
    }

    internal StemModes GetStemModes(ulong address) => Read(_stemModes, address, DefaultStemModes);

    internal bool GetEarDetection(ulong address) => Read(_earDetection, address, true);

    internal bool GetAllowOff(ulong address) => Read(_allowOff, address, false);

    internal MicSide GetMicSide(ulong address) => Read(_micSide, address, MicSide.Automatic);

    internal DeviceCapabilities GetCapabilities(ulong address) => Read(_capabilities, address, DeviceCapabilities.None);

    internal PodSettings GetPodSettings(ulong address) => Read(_podSettings, address, PodSettings.None);

    public bool HasKeys(ulong address)
    {
        lock (_lock)
        {
            return _keys.ContainsKey(address);
        }
    }

    public ProximityKeys? GetKeys(ulong address)
    {
        lock (_lock)
        {
            return _keys.GetValueOrDefault(address);
        }
    }

    internal void Set(ulong address, HostSettings settings)
    {
        bool changed = false;
        try
        {
            lock (_lock)
            {
                if (_devices.TryGetValue(address, out HostSettings? current) && current == settings)
                {
                    return;
                }
                _devices[address] = settings;
                changed = true;
                SaveSettings();
            }
        }
        finally
        {
            if (changed)
            {
                HostSettingsChanged?.Invoke(address, settings);
            }
        }
    }

    internal void SetIfMissing(ulong address, HostSettings settings)
    {
        bool added = false;
        try
        {
            lock (_lock)
            {
                added = _devices.TryAdd(address, settings);
                if (added)
                {
                    SaveSettings();
                }
            }
        }
        finally
        {
            if (added)
            {
                HostSettingsChanged?.Invoke(address, settings);
            }
        }
    }

    internal void SetModel(ulong address, DeviceModel model) => Store(_models, address, model);

    internal void SetCapabilities(ulong address, DeviceCapabilities capabilities) => Store(_capabilities, address, capabilities);

    internal bool SetPairingDate(ulong address, DateTime date, Func<DateTime, bool> entryExists)
    {
        lock (_lock)
        {
            bool known = _pairingDates.TryGetValue(address, out DateTime stored);
            if (known && stored == date)
            {
                return false;
            }
            bool repaired = known && !entryExists(stored);
            _pairingDates[address] = date;
            if (repaired)
            {
                _capabilities.Remove(address);
                _podSettings.Remove(address);
            }
            SaveSettings();
            Log.Info("settings", repaired
                ? $"{Mac.Format(address)}: paired again (Windows entry {stored:o} -> {date:o}); remembered capabilities and pod settings cleared"
                : known ? $"{Mac.Format(address)}: entry on another radio, pairing date {stored:o} -> {date:o}"
                : $"{Mac.Format(address)}: pairing date {date:o} stored");
            return repaired;
        }
    }

    internal void SetPodSettings(ulong address, PodSettings settings) => Store(_podSettings, address, settings);

    internal void SetStemModes(ulong address, StemModes modes) => Store(_stemModes, address, modes);

    internal void SetEarDetection(ulong address, bool on)
    {
        if (Store(_earDetection, address, on))
        {
            Log.Info("settings", $"{Mac.Format(address)}: earDetection = {on}");
        }
    }

    internal void SetAllowOff(ulong address, bool on)
    {
        if (Store(_allowOff, address, on))
        {
            Log.Info("settings", $"{Mac.Format(address)}: allowOff = {on}");
        }
    }

    internal void SetMicSide(ulong address, MicSide side)
    {
        if (Store(_micSide, address, side))
        {
            Log.Info("settings", $"{Mac.Format(address)}: micSide = {side}");
        }
    }

    internal bool SetKeys(ulong address, ProximityKeys keys)
    {
        lock (_lock)
        {
            if (_keys.TryGetValue(address, out ProximityKeys? current)
                && current.Irk.AsSpan().SequenceEqual(keys.Irk)
                && current.EncKey.AsSpan().SequenceEqual(keys.EncKey))
            {
                return false;
            }
            _keys[address] = keys;
            SaveKeys();
            Log.Info("settings", $"proximity keys stored for {Mac.Format(address)}");
            return true;
        }
    }

    private bool Store<T>(Dictionary<ulong, T> map, ulong address, T value)
    {
        lock (_lock)
        {
            if (map.TryGetValue(address, out T? current) && EqualityComparer<T>.Default.Equals(current, value))
            {
                return false;
            }
            map[address] = value;
            SaveSettings();
            return true;
        }
    }

    private T Read<T>(Dictionary<ulong, T> map, ulong address, T fallback)
    {
        lock (_lock)
        {
            return map.GetValueOrDefault(address, fallback);
        }
    }

    private void LoadSettings()
    {
        try
        {
            using FileStream stream = File.OpenRead(_settingsPath);
            SettingsFile? file = JsonSerializer.Deserialize(stream, SettingsJson.Default.SettingsFile);
            if (file is null)
            {
                Log.Error("settings", "settings.json is null, using defaults");
                LoadFailed = true;
                return;
            }
            UiPrefs ui = file.Ui ?? UiPrefs.Default;
            _ui = ui with { Theme = ui.Theme ?? UiPrefs.Default.Theme, Language = ui.Language ?? UiPrefs.Default.Language };
            _mic = file.Mic is { } mic ? LoadMic(mic) : MicConfig.Default;
            _mixer = file.Mixer is { } mixer ? LoadMixer(mixer) : MixerConfig.Default;
            _hotkeys = file.Hotkeys is { } hotkeys ? LoadHotkeys(hotkeys) : HotkeyConfig.Default;
            if (file.LastUsed is { } last && Mac.TryParse(last, out ulong lastUsed))
            {
                _lastUsed = lastUsed;
            }
            foreach ((string mac, HostSettings? settings) in file.Devices ?? [])
            {
                if (settings is not null && Mac.TryParse(mac, out ulong address))
                {
                    _devices[address] = Normalize(address, settings);
                }
            }
            foreach ((string mac, DeviceModel? model) in file.Models ?? [])
            {
                if (model is { Number: not null, Name: not null } && Mac.TryParse(mac, out ulong address))
                {
                    _models[address] = model;
                }
            }
            LoadMap(file.Capabilities, _capabilities);
            foreach ((string mac, StemModes modes) in file.StemModes ?? [])
            {
                if (!Mac.TryParse(mac, out ulong address))
                {
                    continue;
                }
                if (Aap.IsValidStemModes(modes))
                {
                    _stemModes[address] = modes;
                }
                else
                {
                    Log.Warn("settings", $"{mac}: stemModes {modes} invalid (needs 2+ of Off, NC, Transparency, Adaptive), using the default");
                }
            }
            LoadMap(file.EarDetection, _earDetection);
            LoadMap(file.AllowOff, _allowOff);
            foreach ((string mac, MicSide side) in file.MicSide ?? [])
            {
                if (!Mac.TryParse(mac, out ulong address))
                {
                    continue;
                }
                if (Enum.IsDefined(side))
                {
                    _micSide[address] = side;
                }
                else
                {
                    Log.Warn("settings", $"{mac}: micSide {side} invalid, using Automatic");
                }
            }
            LoadMap(file.PodSettings, _podSettings);
            foreach ((string mac, DateTime date) in file.PairingDates ?? [])
            {
                if (Mac.TryParse(mac, out ulong address))
                {
                    _pairingDates[address] = date.ToUniversalTime();
                }
            }
        }
        catch (Exception e)
        {
            Log.Error("settings", "settings.json unreadable, using defaults", e);
            LoadFailed = true;
            _lastUsed = 0;
            _ui = UiPrefs.Default;
            _mic = MicConfig.Default;
            _mixer = MixerConfig.Default;
            _hotkeys = HotkeyConfig.Default;
            _devices.Clear();
            _models.Clear();
            _capabilities.Clear();
            _stemModes.Clear();
            _earDetection.Clear();
            _allowOff.Clear();
            _micSide.Clear();
            _podSettings.Clear();
            _pairingDates.Clear();
        }
    }

    private static HostSettings Normalize(ulong address, HostSettings settings)
    {
        if (settings.DuckPercent == 0)
        {
            settings = settings with { DuckPercent = HostSettings.DefaultDuckPercent };
        }
        int duck = Math.Clamp(settings.DuckPercent, HostSettings.MinDuckPercent, HostSettings.MaxDuckPercent);
        if (duck != settings.DuckPercent)
        {
            Log.Warn("settings", $"{Mac.Format(address)}: duckPercent {settings.DuckPercent} out of range, clamped to {duck}");
            settings = settings with { DuckPercent = duck };
        }
        return settings;
    }

    private static MicConfig LoadMic(MicFile file)
    {
        if (!MicConfig.TryParseModes(file.Modes, out HashSet<MicMode> modes))
        {
            Log.Warn("settings", $"mic modes [{string.Join(',', file.Modes ?? [])}] invalid, enabling all");
            modes = [.. MicConfig.AllModes];
        }
        var models = new Dictionary<MicMode, string>(MicConfig.AllModes.Length);
        foreach (MicMode mode in MicConfig.AllModes)
        {
            string? id = file.Models?.GetValueOrDefault(ModeName(mode));
            if (id is null || MicCatalog.FindModel(mode, id) is null)
            {
                Log.Warn("settings", $"mic model {id ?? "none"} for {mode} unknown, using the default");
                id = MicCatalog.DefaultModel(mode);
            }
            models[mode] = id;
        }
        string? enhancement = file.Enhancement;
        if (enhancement is not null && MicCatalog.FindEnhancement(enhancement) is null)
        {
            Log.Warn("settings", $"mic enhancement {enhancement} unknown, using Off");
            enhancement = null;
        }
        return new MicConfig(modes, models, enhancement);
    }

    private static MicFile SaveMic(MicConfig config)
    {
        var modes = new List<string>(MicConfig.AllModes.Length);
        var models = new Dictionary<string, string>(MicConfig.AllModes.Length);
        foreach (MicMode mode in MicConfig.AllModes)
        {
            string name = ModeName(mode);
            if (config.Modes.Contains(mode))
            {
                modes.Add(name);
            }
            models[name] = config.Models[mode];
        }
        return new MicFile { Modes = modes, Models = models, Enhancement = config.Enhancement };
    }

    private static string ModeName(MicMode mode) => JsonNamingPolicy.CamelCase.ConvertName(mode.ToString());

    private static MixerConfig LoadMixer(MixerFile file)
    {
        var sources = new HashSet<string>();
        foreach (string? id in file.Sources ?? [])
        {
            if (id is not null)
            {
                sources.Add(id);
            }
        }
        var volumes = new Dictionary<string, int>();
        foreach ((string id, int volume) in file.Volumes ?? [])
        {
            volumes[id] = Math.Clamp(volume, 0, 100);
        }
        return new MixerConfig(sources, volumes) { Enabled = file.Enabled ?? true };
    }

    private static MixerFile SaveMixer(MixerConfig config) =>
        new() { Sources = [.. config.Sources], Volumes = new(config.Volumes), Enabled = config.Enabled };

    private static HotkeyConfig LoadHotkeys(HotkeyFile file)
    {
        Dictionary<string, Shortcut>? bindings = null;
        if (file.Bindings is not null)
        {
            bindings = [];
            foreach ((string action, ShortcutFile? shortcut) in file.Bindings)
            {
                if (shortcut is { Vk: > 0 and < 0xFF, Mods: >= 0 and <= 0xF })
                {
                    bindings[action] = new Shortcut(shortcut.Vk, shortcut.Mods);
                }
            }
        }
        return new HotkeyConfig(bindings, file.Sounds ?? true);
    }

    private static HotkeyFile SaveHotkeys(HotkeyConfig config)
    {
        Dictionary<string, ShortcutFile?>? bindings = null;
        if (config.Bindings is not null)
        {
            bindings = [];
            foreach ((string action, Shortcut shortcut) in config.Bindings)
            {
                bindings[action] = new ShortcutFile { Vk = shortcut.Vk, Mods = shortcut.Mods };
            }
        }
        return new HotkeyFile { Bindings = bindings, Sounds = config.Sounds };
    }

    private void Migrate(string legacyFile)
    {
        try
        {
            foreach (string line in File.ReadLines(legacyFile))
            {
                LegacyRecord? record;
                try
                {
                    record = JsonSerializer.Deserialize(line, SettingsJson.Default.LegacyRecord);
                }
                catch (JsonException e)
                {
                    Log.Warn("settings", $"legacy settings line skipped: {e.Message}");
                    continue;
                }
                if (record?.Mac is not { } mac || !Mac.TryParse(mac, out ulong address))
                {
                    continue;
                }
                _devices[address] = new HostSettings
                {
                    DisableHandsFree = record.DisableHandsFreeMode ?? true,
                    LowLatencyMic = record.LowLatencyMode ?? false,
                    MicMode = record.MicMode == "noiseCancelling" ? MicMode.VoiceIsolation : MicMode.Standard,
                };
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("settings", $"legacy settings not migrated: {e.Message}");
        }
    }

    private void SaveSettings()
    {
        var file = new SettingsFile { LastUsed = _lastUsed == 0 ? null : Mac.Format(_lastUsed), Ui = _ui, Mic = SaveMic(_mic), Mixer = SaveMixer(_mixer), Hotkeys = SaveHotkeys(_hotkeys) };
        SaveMap(_devices, file.Devices);
        SaveMap(_models, file.Models);
        SaveMap(_capabilities, file.Capabilities);
        SaveMap(_stemModes, file.StemModes);
        SaveMap(_earDetection, file.EarDetection);
        SaveMap(_allowOff, file.AllowOff);
        SaveMap(_micSide, file.MicSide);
        SaveMap(_podSettings, file.PodSettings);
        SaveMap(_pairingDates, file.PairingDates);
        WriteAtomic(_settingsPath, JsonSerializer.SerializeToUtf8Bytes(file, SettingsJson.Default.SettingsFile));
    }

    private static void SaveMap<T>(Dictionary<ulong, T> source, Dictionary<string, T> target)
    {
        foreach ((ulong address, T value) in source)
        {
            target[Mac.Format(address)] = value;
        }
    }

    private static void LoadMap<T>(Dictionary<string, T>? source, Dictionary<ulong, T> target)
    {
        foreach ((string mac, T value) in source ?? [])
        {
            if (value is not null && Mac.TryParse(mac, out ulong address))
            {
                target[address] = value;
            }
        }
    }

    private void LoadKeys()
    {
        byte[]? plain;
        try
        {
            plain = Native.Dpapi(File.ReadAllBytes(_keysPath), protect: false);
        }
        catch (Exception e)
        {
            Log.Error("settings", "keys.bin unreadable", e);
            return;
        }
        if (plain is null)
        {
            Log.Warn("settings", "keys.bin could not be decrypted");
            return;
        }
        for (int offset = 0; offset + KeyRecordSize <= plain.Length; offset += KeyRecordSize)
        {
            ReadOnlySpan<byte> record = plain.AsSpan(offset, KeyRecordSize);
            _keys[BinaryPrimitives.ReadUInt64LittleEndian(record)] = new ProximityKeys(record.Slice(8, 16).ToArray(), record.Slice(24, 16).ToArray());
        }
        Array.Clear(plain);
    }

    private void SaveKeys()
    {
        byte[] plain = new byte[_keys.Count * KeyRecordSize];
        int offset = 0;
        foreach ((ulong address, ProximityKeys keys) in _keys)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(plain.AsSpan(offset), address);
            keys.Irk.CopyTo(plain, offset + 8);
            keys.EncKey.CopyTo(plain, offset + 24);
            offset += KeyRecordSize;
        }
        byte[]? protectedData = Native.Dpapi(plain, protect: true);
        Array.Clear(plain);
        if (protectedData is not null)
        {
            WriteAtomic(_keysPath, protectedData);
        }
    }

    private void WriteAtomic(string path, ReadOnlySpan<byte> data)
    {
        Directory.CreateDirectory(_directory);
        string temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            stream.Write(data);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }
}

internal sealed class SettingsFile
{
    public string? LastUsed { get; set; }
    public UiPrefs? Ui { get; set; }
    public MicFile? Mic { get; set; }
    public MixerFile? Mixer { get; set; }
    public HotkeyFile? Hotkeys { get; set; }
    public Dictionary<string, HostSettings> Devices { get; set; } = [];
    public Dictionary<string, DeviceModel> Models { get; set; } = [];
    public Dictionary<string, DeviceCapabilities> Capabilities { get; set; } = [];
    public Dictionary<string, StemModes> StemModes { get; set; } = [];
    public Dictionary<string, bool> EarDetection { get; set; } = [];
    public Dictionary<string, bool> AllowOff { get; set; } = [];
    public Dictionary<string, MicSide> MicSide { get; set; } = [];
    public Dictionary<string, PodSettings> PodSettings { get; set; } = [];
    public Dictionary<string, DateTime> PairingDates { get; set; } = [];
}

internal sealed class MicFile
{
    public List<string>? Modes { get; set; }
    public Dictionary<string, string>? Models { get; set; }
    public string? Enhancement { get; set; }
}

internal sealed class MixerFile
{
    public List<string?>? Sources { get; set; }
    public Dictionary<string, int>? Volumes { get; set; }
    public bool? Enabled { get; set; }
}

internal sealed class HotkeyFile
{
    public Dictionary<string, ShortcutFile?>? Bindings { get; set; }
    public bool? Sounds { get; set; }
}

internal sealed class ShortcutFile
{
    public int Vk { get; set; }
    public int Mods { get; set; }
}

internal sealed class LegacyRecord
{
    public string? Mac { get; set; }
    public bool? DisableHandsFreeMode { get; set; }
    public bool? LowLatencyMode { get; set; }
    public string? MicMode { get; set; }
}

internal sealed class MicModeJsonConverter : JsonConverter<MicMode>
{
    public override MicMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        MicMode? legacy = text?.ToLowerInvariant() switch
        {
            "voiceiso1" or "voiceiso2" => MicMode.Standard,
            "voiceiso3" or "voiceiso4" => MicMode.VoiceIsolation,
            _ => null,
        };
        if (legacy is { } migrated)
        {
            Log.Info("settings", $"stored micMode {text} migrated to {migrated}");
            return migrated;
        }
        if (!MicConfig.TryParseMode(text, out MicMode mode))
        {
            throw new JsonException($"Unknown micMode {text ?? reader.TokenType.ToString()}.");
        }
        return mode;
    }

    public override void Write(Utf8JsonWriter writer, MicMode value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, WriteIndented = true)]
[JsonSerializable(typeof(SettingsFile))]
[JsonSerializable(typeof(LegacyRecord))]
internal sealed partial class SettingsJson : JsonSerializerContext;
