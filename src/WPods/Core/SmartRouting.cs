using System.Buffers.Binary;
using System.Text;

namespace WPods.Core;

/// <summary>The device the AirPods play now (AAP 0x0E): its address (0 = none) and state bits.</summary>
internal readonly record struct AudioSource(ulong Address, byte Bits)
{
    public bool Call => (Bits & 0x01) != 0;

    /// <summary>Call or media audio; the mic alone (0x20) does not count.</summary>
    public bool Playing => (Bits & 0x03) != 0;
}

/// <summary>
/// AAP messages two devices on the same AirPods use to hand the audio over: connected devices (0x2E), audio source
/// (0x0E), ownership (control setting 0x06) and the relay between them (0x10 out, 0x11 in), whose body is Apple's
/// OPACK encoding. Message contents as documented by the LibrePods project (GPL-3.0).
/// </summary>
internal static class SmartRouting
{
    private const byte OwnershipId = 0x06;
    private const string Name = "Windows";
    private const int RoutingScore = 301;

    /// <summary>
    /// Addresses of every device connected or connecting to the AirPods, this PC included; null for another message.
    /// The AirPods also list devices that are gone (state byte 0; 1 = connecting, 2 = connected).
    /// </summary>
    public static List<ulong>? ConnectedDevices(ReadOnlySpan<byte> p)
    {
        if (p.Length < 9 || !Is(p, 0x2E))
        {
            return null;
        }
        var devices = new List<ulong>();
        for (int i = 0, at = 9; i < p[8] && at + 8 <= p.Length; i++, at += 8)
        {
            if (p[at + 6] != 0)
            {
                devices.Add(Address(p.Slice(at, 6), reversed: false));
            }
        }
        return devices;
    }

    public static AudioSource? Source(ReadOnlySpan<byte> p) =>
        p.Length >= 13 && Is(p, 0x0E) ? new AudioSource(Address(p.Slice(6, 6), reversed: true), p[12]) : null;

    /// <summary>The AirPods' ownership report: true = this PC owns the connection; null for another message.</summary>
    public static bool? OwnershipReport(ReadOnlySpan<byte> p) =>
        p.Length >= 8 && Is(p, 0x09) && p[6] == OwnershipId ? p[7] == 1 : null;

    /// <summary>The other device's "I take over" relay.</summary>
    public static bool IsTakenOver(ReadOnlySpan<byte> p) =>
        p.Length > 14 && Is(p, 0x11) && p.IndexOf("SetOwnershipToFalse"u8) >= 0;

    public static byte[] Ownership(bool own) => [0x04, 0x00, 0x04, 0x00, 0x09, 0x00, OwnershipId, own ? (byte)1 : (byte)0, 0x00, 0x00, 0x00];

    /// <summary>Tells a newly connected device about this PC.</summary>
    public static byte[] Introduce(ulong self, ulong target) => Relay(target,
        ("idleTime", 0), ("newTipi", true), ("btAddress", Text(self)), ("btName", Name), ("nearbyAudioScore", 6));

    public static byte[] MediaInfo(ulong self, ulong target, bool playing) => Relay(target,
        ("playingApp", "NA"), ("hostStreamingState", playing ? "YES" : "NO"), ("btAddress", Text(self)), ("btName", Name),
        ("otherDeviceAudioCategory", playing ? RoutingScore : 100));

    /// <summary>Shows the "moved to" banner on the other device.</summary>
    public static byte[] ShowBanner(ulong target) => Relay(target,
        ("SmartRoutingKeyShowNearbyUI", true), ("localscore", RoutingScore), ("reason", "Hijackv2"), ("audioRoutingScore", RoutingScore),
        ("audioRoutingSetOwnershipToFalse", true), ("remotescore", RoutingScore));

    /// <summary>Asks the other device to give up the audio.</summary>
    public static byte[] TakeOver(ulong target) => Relay(target,
        ("localscore", 100), ("reason", "Hijackv2"), ("audioRoutingScore", RoutingScore), ("audioRoutingSetOwnershipToFalse", true),
        ("remotescore", RoutingScore));

    private static bool Is(ReadOnlySpan<byte> p, byte opcode) =>
        p.Length >= 6 && BinaryPrimitives.ReadUInt32LittleEndian(p) == 0x00040004 && p[4] == opcode && p[5] == 0;

    private static ulong Address(ReadOnlySpan<byte> b, bool reversed)
    {
        ulong address = 0;
        for (int i = 0; i < 6; i++)
        {
            address = address << 8 | b[reversed ? 5 - i : i];
        }
        return address;
    }

    private static string Text(ulong address) => string.Join(':', Enumerable.Range(0, 6).Select(i => $"{(byte)(address >> (40 - 8 * i)):X2}"));

    // 04 00 04 00 10 00, target (reversed), u16 length, 01, OPACK dictionary.
    private static byte[] Relay(ulong target, params ReadOnlySpan<(string Key, object Value)> entries)
    {
        var body = new List<byte> { 0x01, (byte)(0xE0 + entries.Length) };
        foreach ((string key, object value) in entries)
        {
            Write(body, key);
            Write(body, value);
        }
        var packet = new List<byte> { 0x04, 0x00, 0x04, 0x00, 0x10, 0x00 };
        for (int i = 0; i < 6; i++)
        {
            packet.Add((byte)(target >> (8 * i)));
        }
        packet.Add((byte)body.Count);
        packet.Add((byte)(body.Count >> 8));
        packet.AddRange(body);
        return [.. packet];
    }

    // OPACK: true 01, false 02, 0-39 as 08+n, int8 30, int16 31, strings up to 32 bytes as 40+length.
    private static void Write(List<byte> to, object value)
    {
        switch (value)
        {
            case bool b:
                to.Add(b ? (byte)0x01 : (byte)0x02);
                break;
            case int and >= 0 and < 40 and var n:
                to.Add((byte)(0x08 + n));
                break;
            case int and >= 40 and <= sbyte.MaxValue and var n:
                to.AddRange([0x30, (byte)n]);
                break;
            case int and > sbyte.MaxValue and <= short.MaxValue and var n:
                to.AddRange([0x31, (byte)n, (byte)(n >> 8)]);
                break;
            case string { Length: <= 32 } s:
                to.Add((byte)(0x40 + s.Length));
                to.AddRange(Encoding.ASCII.GetBytes(s));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(value), value, "not encodable");
        }
    }
}
