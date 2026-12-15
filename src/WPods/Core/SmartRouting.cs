using System.Buffers.Binary;
using System.Text;

namespace WPods.Core;

internal readonly record struct AudioSource(ulong Address, byte Bits)
{
    public bool Call => (Bits & 0x01) != 0;

    public bool Playing => (Bits & 0x03) != 0;
}

internal static class SmartRouting
{
    private const byte OwnershipId = 0x06;
    private const string Name = "Windows";
    private const int RoutingScore = 301;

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

    public static bool? OwnershipReport(ReadOnlySpan<byte> p) =>
        p.Length >= 8 && Is(p, 0x09) && p[6] == OwnershipId ? p[7] == 1 : null;

    public static bool IsTakenOver(ReadOnlySpan<byte> p) =>
        p.Length > 14 && Is(p, 0x11) && p.IndexOf("SetOwnershipToFalse"u8) >= 0;

    public static byte[] Ownership(bool own) => [0x04, 0x00, 0x04, 0x00, 0x09, 0x00, OwnershipId, own ? (byte)1 : (byte)0, 0x00, 0x00, 0x00];

    public static byte[] Introduce(ulong self, ulong target) => Relay(target,
        ("idleTime", 0), ("newTipi", true), ("btAddress", Text(self)), ("btName", Name), ("nearbyAudioScore", 6));

    public static byte[] MediaInfo(ulong self, ulong target, bool playing) => Relay(target,
        ("playingApp", "NA"), ("hostStreamingState", playing ? "YES" : "NO"), ("btAddress", Text(self)), ("btName", Name),
        ("otherDeviceAudioCategory", playing ? RoutingScore : 100));

    public static byte[] ShowBanner(ulong target) => Relay(target,
        ("SmartRoutingKeyShowNearbyUI", true), ("localscore", RoutingScore), ("reason", "Hijackv2"), ("audioRoutingScore", RoutingScore),
        ("audioRoutingSetOwnershipToFalse", true), ("remotescore", RoutingScore));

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
