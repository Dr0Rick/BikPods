namespace WPods.Service;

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

internal enum ServiceState : byte
{
    Starting = 0,
    Running = 1,
    Native = 2,
    Unsupported = 3,
    Updating = 4,
}
