namespace WPods.Service;

/// <summary>
/// Pipe contract between the WPods service (LocalSystem) and the per-user app. Local only, message mode, ACL'd to
/// SYSTEM, Administrators and interactive users; integers little-endian.
///
/// \\.\pipe\WPods.Aap - one connection = one AAP channel (L2CAP PSM 0x1001) to one AirPods.
///   app -> service, first: "AP" + u64 Bluetooth address.
///   service -> app: 0x02 + u32 Win32 error (0 open, 1167 no ACL link, 170 already open, 1225 refused, 121 timeout);
///     the pipe closes after a nonzero reply.
///   Open: app -> service = one AAP packet per message (max 1691 bytes).
///         service -> app = 0x00 + inbound AAP packet; 0x01 + u32 error when the channel ended (1167 link lost,
///         0 closed by the AirPods), then the pipe closes; 0x03 + u8 call audio (Hands-Free) starting or up (1) or
///         ended (0), sent before the call audio link is up, on change and on open.
///   Closing the pipe closes the channel.
///   HD voice (experimental; the service runs Hands-Free with the AirPods itself, see 0x27):
///     app -> service: 0xF1 + u8 (1 start, 0 stop) the voice link; 0xF2 + bytes = downlink voice data in the link's
///       framing, queued and sent at the link's pace; 0xF3 + bytes = one framed silent unit, sent whenever the queue
///       is empty.
///     service -> app: 0x04 + u8 state (0 down, 1 up, 2 failed) + u16 HFP codec ID + u8 interval in
///       slots (0.625 ms) + u16 packet length in + u16 packet length out, on change; 0x05 + bytes = uplink voice data
///       as it came over the air (whole packets, in order).
///
/// \\.\pipe\WPods.Mic - the virtual microphone "Headset (A2DP, &lt;AirPods name&gt;)", "Headset (HD, ...)" for HD voice
///   of a model without the stereo mic. One client at a time.
///   app -> service: 0x10 + u64 address + u8 flags + UTF-8 name, on connect and on change. Flag 1 = AirPods' name
///     (else Windows' name, used only while the service has none), flag 2 = HD voice mic. Only that pair's mic is shown;
///     renaming the mic being recorded from waits until recording stops. Address 0 = no mic.
///   app -> service: 0x11 + i64 position of the first sample on the AirPods' clock (48 kHz samples) + PCM,
///     mono 48 kHz s16le, even length, max 65536 bytes.
///   service -> app: 0x12 + u8 capture state (1 = an app records). After connect and on change.
///
/// \\.\pipe\WPods.Service - service state and updates.
///   service -> app: 0x20 + u8 state + UTF-8 detail. After connect and on change.
///   service -> app: 0x22 + u8 UpdateStatus + u8 flags (1 auto-update on, 2 check finished)
///     + UTF-8 "installed\0available\0release notes URL\0error code" (fields empty when none). After connect and on change.
///   app -> service: 0x21 = retry the adapter takeover after the Guard handed it back.
///   app -> service: 0x23 + u8 (1 on, 0 off) = auto-update; 0x24 = check for updates; 0x25 = update now;
///     0x26 = app started (a downloaded update installs then).
///   app -> service: 0x27 + u64 address + u8 (1 on, 0 off) = HD voice for that pair (kept across restarts). With it on
///     and Windows' Hands-Free off for the pair, the service runs Hands-Free itself instead of declining it.
///   app -> service: 0x28 + u8 (1 on, 0 off) = switching between this PC and an iPhone (kept across restarts).
///   any client -> service: 0x29 + u8 seconds (1..30) = self-test: the stream is held that long, as if an iPhone played.
/// </summary>
internal static class Protocol
{
    public const string AapPipe = Brand.Name + ".Aap";
    public const string MicPipe = Brand.Name + ".Mic";
    public const string StatusPipe = Brand.Name + ".Service";

    public const byte AapData = 0x00;
    public const byte AapEnded = 0x01;
    public const byte AapOpenResult = 0x02;
    public const byte AapCallAudio = 0x03;
    public const byte VoiceState = 0x04;
    public const byte VoiceData = 0x05;
    public const byte VoiceControl = 0xF1;
    public const byte VoiceDownlink = 0xF2;
    public const byte VoiceSilence = 0xF3;
    public const byte MicDevice = 0x10;
    public const byte MicNameReported = 1;
    public const byte MicHdVoice = 2;
    public const byte MicPcm = 0x11;
    public const byte MicCapture = 0x12;
    public const byte Status = 0x20;
    public const byte Retry = 0x21;
    public const byte UpdateInfo = 0x22;
    public const byte SetAutoUpdate = 0x23;
    public const byte CheckUpdate = 0x24;
    public const byte UpdateNow = 0x25;
    public const byte AppStarted = 0x26;
    public const byte SetHdVoice = 0x27;
    public const byte SetAutoSwitch = 0x28;
    public const byte TestTakeOver = 0x29;

    public const int MaxAapPacket = 1691;
    public const int MaxPcm = 65536;

    public const int ErrorTimeout = 121;
    public const int ErrorBusy = 170;
    public const int ErrorNotConnected = 1167;
    public const int ErrorRefused = 1225;
}

/// <summary>Values of the 0x20 status message.</summary>
internal enum ServiceState : byte
{
    /// <summary>Taking over the adapter.</summary>
    Starting = 0,
    /// <summary>The adapter runs through WPods; all features available.</summary>
    Running = 1,
    /// <summary>The Guard gave the adapter back to Windows' own driver after repeated failures (error B2).</summary>
    Native = 2,
    /// <summary>
    /// No adapter to take over. Detail: "not-usb" = only non-USB adapters (UART, SDIO; error B3), "none" = no adapter,
    /// "usbip-missing" = usbip-win2 not installed.
    /// </summary>
    Unsupported = 3,
    /// <summary>An update is installing: the app closes and the new service reopens it.</summary>
    Updating = 4,
}
