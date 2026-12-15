using System.Buffers;
using System.Collections.Frozen;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using WPods.Audio;
using WPods.Core;
using WPods.Nearby;
using Shortcut = WPods.Core.Shortcut;

namespace WPods.Ui;

internal sealed class PageMessage
{
    public string Type { get; set; } = "";
    public string? Id { get; set; }
    public string? Mode { get; set; }
    public string? Name { get; set; }
    public string? Side { get; set; }
    public string? Theme { get; set; }
    public string? Code { get; set; }
    public JsonElement Value { get; set; }
    public string[]? Ids { get; set; }
    public string[]? Modes { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PageMessage))]
internal sealed partial class PageJson : JsonSerializerContext;

internal sealed class MessageWriter
{
    private static readonly DeviceCapabilities[] Capabilities = Enum.GetValues<DeviceCapabilities>();

    private static readonly StemModes[] StemModeOrder = [StemModes.Off, StemModes.NoiseCancellation, StemModes.Transparency, StemModes.Adaptive];

    private readonly ArrayBufferWriter<byte> _buffer = new(4096);
    private readonly Utf8JsonWriter _json;

    public MessageWriter()
    {
        _json = new Utf8JsonWriter(_buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, SkipValidation = true });
    }

    public Utf8JsonWriter Begin(string type)
    {
        _buffer.ResetWrittenCount();
        _json.Reset(_buffer);
        _json.WriteStartObject();
        _json.WriteString("type", type);
        return _json;
    }

    public string End()
    {
        _json.WriteEndObject();
        _json.Flush();
        return Encoding.UTF8.GetString(_buffer.WrittenSpan);
    }

    public static string Camel<T>(T value) where T : struct, Enum =>
        CamelNames<T>.Map.TryGetValue(value, out string? name) ? name : CamelName(value);

    private static string CamelName<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    public static bool TryParse<T>(string? text, out T value) where T : struct, Enum =>
        Enum.TryParse(text, ignoreCase: true, out value) && Enum.IsDefined(value) && !char.IsAsciiDigit(text![0]);

    public static void WriteBattery(Utf8JsonWriter w, string name, Battery battery)
    {
        if (battery.Percent is not { } pct)
        {
            w.WriteNull(name);
            return;
        }
        w.WriteStartObject(name);
        w.WriteNumber("pct", pct);
        w.WriteBoolean("charging", battery.Status == BatteryStatus.Charging);
        w.WriteEndObject();
    }

    public static void WriteBatteries(Utf8JsonWriter w, string name, Battery left, Battery right, Battery @case, Battery headphone)
    {
        w.WriteStartObject(name);
        WriteBattery(w, "left", left);
        WriteBattery(w, "right", right);
        WriteBattery(w, "case", @case);
        WriteBattery(w, "headphone", headphone);
        w.WriteEndObject();
    }

    public static void WriteBatteries(Utf8JsonWriter w, DeviceState s)
    {
        DeviceState b = s.BatterySource;
        WriteBatteries(w, "battery", b.LeftBattery, b.RightBattery, b.CaseBattery, b.HeadphoneBattery);
    }

    public static void WriteEar(Utf8JsonWriter w, DeviceState s)
    {
        DeviceState e = s.EarSource;
        w.WriteStartObject("ear");
        WriteEar(w, "left", e.LeftEar);
        WriteEar(w, "right", e.RightEar);
        w.WriteEndObject();
    }

    private static void WriteEar(Utf8JsonWriter w, string name, EarStatus? ear)
    {
        string? value = ear switch
        {
            EarStatus.InEar => "inEar",
            EarStatus.OutOfEar => "out",
            EarStatus.InCase => "inCase",
            EarStatus.Disconnected => "disconnected",
            _ => null,
        };
        if (value is null)
        {
            w.WriteNull(name);
        }
        else
        {
            w.WriteString(name, value);
        }
    }

    public static void WriteListeningMode(Utf8JsonWriter w, DeviceState s) => WriteEnum(w, "listeningMode", Shown(s).ListeningMode);

    public static void WriteHeartRate(Utf8JsonWriter w, DeviceState s)
    {
        w.WriteString("heartRate", Camel(s.HeartRate));
        WriteNumber(w, "heartRateBpm", s.HeartRateBpm);
    }

    public static void WriteSettingFields(Utf8JsonWriter w, DeviceState s) => WriteSettingFields(w, Shown(s), s.EarDetection, s.AllowOff, s.MicSide);

    private static void WriteSettingFields(Utf8JsonWriter w, PodSettings pod, bool? earDetection, bool? allowOff, MicSide? micSide)
    {
        WriteBool(w, "earDetection", earDetection);
        WriteBool(w, "conversationAwareness", pod.ConversationAwareness);
        WriteBool(w, "personalizedVolume", pod.PersonalizedVolume);
        WriteBool(w, "oneBudAnc", pod.OneBudAnc);
        WriteBool(w, "allowOff", allowOff);
        WriteEnum(w, "micSide", micSide);
        WriteEnum(w, "pressSpeed", pod.PressSpeed);
        WriteEnum(w, "holdDuration", pod.HoldDuration);
        WriteNumber(w, "toneVolume", pod.ToneVolume);
        WriteBool(w, "hearingAidEnrolled", pod.HearingAidEnrolled);
        w.WriteBoolean("hearingAidEnabled", pod.HearingAidEnabled);
        WriteBool(w, "mediaAssistCalls", pod.MediaAssistCalls);
        WriteBool(w, "mediaAssistMedia", pod.MediaAssistMedia);
    }

    private static PodSettings Shown(DeviceState s) => s.GetPodSettings(IsChecking(s) ? s.RememberedSettings : PodSettings.None);

    public static void WriteState(Utf8JsonWriter w, DeviceState? s)
    {
        if (s is null)
        {
            w.WriteNull("state");
            return;
        }
        w.WriteStartObject("state");
        WriteBatteries(w, s);
        WriteEar(w, s);
        WriteListeningMode(w, s);
        WriteSettingFields(w, s);
        WriteHeartRate(w, s);
        WriteCaps(w, s);
        WriteChecking(w, s);
        w.WriteEndObject();
    }

    public static void WriteCaps(Utf8JsonWriter w, DeviceState s) => WriteCaps(w, s.Capabilities, s.ModelNumber);

    public static void WriteChecking(Utf8JsonWriter w, DeviceState s)
    {
        w.WriteBoolean("checking", IsChecking(s));
        w.WriteBoolean("ready", s.Status == SessionStatus.Ready);
    }

    private static bool IsChecking(DeviceState s) => !s.InitialReportDone && s.Status != SessionStatus.NoResponse;

    public static void WriteHost(Utf8JsonWriter w, HostSettings host)
    {
        w.WriteStartObject("host");
        w.WriteBoolean("disableHandsFree", host.DisableHandsFree);
        w.WriteBoolean("lowLatency", host.LowLatency);
        w.WriteBoolean("lowLatencyMic", host.LowLatencyMic);
        w.WriteString("micMode", Camel(host.MicMode));
        w.WriteNumber("duckPercent", host.DuckPercent);
        w.WriteBoolean("hdVoice", host.HdVoice);
        w.WriteEndObject();
    }

    public static void WriteMicCatalog(Utf8JsonWriter w)
    {
        w.WriteStartObject("micCatalog");
        WriteMicOptions(w, "standard", MicCatalog.Standard);
        WriteMicOptions(w, "voiceIsolation", MicCatalog.VoiceIsolation);
        WriteMicOptions(w, "wideSpectrum", MicCatalog.WideSpectrum);
        WriteMicOptions(w, "enhancement", MicCatalog.Enhancements);
        w.WriteEndObject();
    }

    private static void WriteMicOptions(Utf8JsonWriter w, string name, MicOption[] options)
    {
        w.WriteStartArray(name);
        foreach (MicOption option in options)
        {
            w.WriteStartObject();
            w.WriteString("id", option.Id);
            w.WriteString("name", option.Name);
            w.WriteString("weight", option.Weight);
            w.WriteNumber("threads", option.Threads);
            w.WriteNumber("mmacs", option.Mmacs);
            w.WriteNumber("latencyMs", option.LatencyMs);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    public static void WriteMicConfig(Utf8JsonWriter w, string name, MicConfig config)
    {
        w.WriteStartObject(name);
        w.WriteStartArray("modes");
        foreach (MicMode mode in MicConfig.AllModes)
        {
            if (config.Modes.Contains(mode))
            {
                w.WriteStringValue(Camel(mode));
            }
        }
        w.WriteEndArray();
        w.WriteStartObject("models");
        foreach (MicMode mode in MicConfig.AllModes)
        {
            w.WriteString(Camel(mode), config.Models[mode]);
        }
        w.WriteEndObject();
        w.WriteString("enhancement", config.Enhancement);
        w.WriteEndObject();
    }

    public static void WriteMixer(Utf8JsonWriter w, IReadOnlyList<MixerDevice> devices, SettingsStore settings, UiPrefs prefs)
    {
        MixerConfig config = settings.Mixer;
        w.WriteStartObject("mixer");
        w.WriteStartArray("devices");
        foreach (MixerDevice device in devices)
        {
            bool on = config.Sources.Contains(device.Id);
            if (device.Pair != 0 && !on && settings.Get(device.Pair).DisableHandsFree)
            {
                continue;
            }
            w.WriteStartObject();
            w.WriteString("id", device.Id);
            w.WriteString("name", device.Name);
            w.WriteString("flow", Camel(device.Flow));
            w.WriteString("state", Camel(device.State));
            w.WriteBoolean("on", on);
            w.WriteNumber("volume", config.Volume(device.Id));
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteBoolean("enabled", config.Enabled);
        w.WriteBoolean("hideDisconnected", prefs.MixerHideDisconnected);
        w.WriteBoolean("hideDisabled", prefs.MixerHideDisabled);
        w.WriteEndObject();
    }

    public static void WriteHotkeys(Utf8JsonWriter w, Hotkeys hotkeys, bool sounds)
    {
        w.WriteStartObject("hotkeys");
        w.WriteBoolean("sounds", sounds);
        w.WriteStartArray("items");
        foreach ((string action, Shortcut shortcut) in hotkeys.Bindings)
        {
            w.WriteStartObject();
            w.WriteString("action", action);
            w.WriteNumber("vk", shortcut.Vk);
            w.WriteNumber("mods", shortcut.Mods);
            uint ch = shortcut.Vk is (>= 0xBA and <= 0xC0) or (>= 0xDB and <= 0xDF) or 0xE2
                ? NativeUi.MapVirtualKey((uint)shortcut.Vk, 2) & 0xFFFF
                : 0;
            if (ch != 0)
            {
                w.WriteString("char", char.ToUpper((char)ch, System.Globalization.CultureInfo.CurrentCulture).ToString());
            }
            else
            {
                w.WriteNull("char");
            }
            w.WriteString("status", Camel(hotkeys.StatusOf(action)));
            w.WriteStartArray("with");
            foreach (string other in hotkeys.SharedWith(action))
            {
                w.WriteStringValue(other);
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    public static void WriteDevice(Utf8JsonWriter w, KnownDevice d, string conn, PodBatteries? batteries, HostSettings host,
        PodSettings saved, bool earDetection, bool allowOff, MicSide micSide)
    {
        AirPodsModel model = Models.FromModelNumber(d.ModelNumber) ?? Models.Unknown;
        w.WriteStartObject();
        w.WriteString("id", Mac.Format(d.Address));
        w.WriteString("name", d.Name);
        w.WriteString("model", model.Name);
        w.WriteString("art", model.Art);
        WriteCaps(w, d.Capabilities, d.ModelNumber);
        w.WriteString("conn", conn);
        w.WriteBoolean("hasKeys", d.HasKeys);
        if (batteries is { } b)
        {
            WriteBatteries(w, "batteries", b.Left, b.Right, b.Case, b.Headphone);
        }
        else
        {
            w.WriteNull("batteries");
        }
        WriteHost(w, host);
        w.WriteStartArray("stemModes");
        foreach (StemModes mode in StemModeOrder)
        {
            if ((d.StemModes & mode) != 0)
            {
                w.WriteStringValue(Camel(mode));
            }
        }
        w.WriteEndArray();
        w.WriteStartObject("saved");
        WriteEnum(w, "listeningMode", saved.ListeningMode);
        WriteSettingFields(w, saved, earDetection, allowOff, micSide);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    public static bool TryParseStemModes(string[] names, out StemModes modes)
    {
        modes = StemModes.None;
        foreach (string name in names)
        {
            if (!TryParse(name, out StemModes mode) || mode == StemModes.None)
            {
                return false;
            }
            modes |= mode;
        }
        return true;
    }

    private static void WriteCaps(Utf8JsonWriter w, DeviceCapabilities capabilities, string? modelNumber)
    {
        w.WriteStartArray("caps");
        foreach (DeviceCapabilities capability in Capabilities)
        {
            if (capability != DeviceCapabilities.None && (capabilities & capability) != 0)
            {
                w.WriteStringValue(Camel(capability));
            }
        }
        if (Models.FromModelNumber(modelNumber)?.SingleBattery == true)
        {
            w.WriteStringValue("singleBattery");
        }
        if (!Models.HasStereoMic(modelNumber))
        {
            w.WriteStringValue("noStereoMic");
        }
        if (ServiceStatus.HdVoiceAllowed(modelNumber))
        {
            w.WriteStringValue("hdVoice");
        }
        w.WriteEndArray();
    }

    public static void WriteOffer(Utf8JsonWriter w, NearbyOffer offer)
    {
        w.WriteStartObject();
        w.WriteString("id", Mac.Format(offer.Address));
        w.WriteString("name", offer.Name);
        w.WriteString("art", offer.Model.Art);
        PodBatteries b = offer.Batteries;
        WriteBatteries(w, "batteries", b.Left, b.Right, b.Case, b.Headphone);
        w.WriteString("state", Camel(offer.State));
        w.WriteEndObject();
    }

    public static void WriteAccent(Utf8JsonWriter w, AccentRamp? ramp)
    {
        if (ramp is null)
        {
            w.WriteNull("accent");
            return;
        }
        w.WriteStartObject("accent");
        w.WriteString("accent", ramp.Accent);
        w.WriteString("dark1", ramp.Dark1);
        w.WriteString("dark2", ramp.Dark2);
        w.WriteString("dark3", ramp.Dark3);
        w.WriteString("light1", ramp.Light1);
        w.WriteString("light2", ramp.Light2);
        w.WriteString("light3", ramp.Light3);
        w.WriteEndObject();
    }

    public static void WriteLocale(Utf8JsonWriter w, ResolvedLocale locale)
    {
        w.WriteStartObject("labels");
        foreach ((string key, string text) in locale.Labels)
        {
            w.WriteString(key, text);
        }
        w.WriteEndObject();
        w.WriteString("lang", locale.Code);
        w.WriteBoolean("rtl", locale.Rtl);
    }

    private static class CamelNames<T> where T : struct, Enum
    {
        public static readonly FrozenDictionary<T, string> Map = Enum.GetValues<T>().ToFrozenDictionary(v => v, CamelName);
    }

    private static void WriteEnum<T>(Utf8JsonWriter w, string name, T? value) where T : struct, Enum
    {
        if (value is { } v)
        {
            w.WriteString(name, Camel(v));
        }
        else
        {
            w.WriteNull(name);
        }
    }

    private static void WriteBool(Utf8JsonWriter w, string name, bool? value)
    {
        if (value is { } v)
        {
            w.WriteBoolean(name, v);
        }
        else
        {
            w.WriteNull(name);
        }
    }

    private static void WriteNumber(Utf8JsonWriter w, string name, byte? value)
    {
        if (value is { } v)
        {
            w.WriteNumber(name, v);
        }
        else
        {
            w.WriteNull(name);
        }
    }
}
