using System.Buffers.Binary;

namespace WPods.Service;

// AirPods keep two devices connected only if both say they are made by Apple.
internal static class DeviceIdentity
{
    private const int L2capHeader = 4;
    private const int SdpHeader = 5;
    private const ushort AppleVendor = 0x004C;
    private const ushort BluetoothSigSource = 0x0001;

    public static bool Rewrite(Span<byte> l2cap, out ushort vendor)
    {
        vendor = 0;
        if (l2cap.Length < L2capHeader + SdpHeader)
        {
            return false;
        }
        Span<byte> sdp = l2cap[L2capHeader..];
        if (BinaryPrimitives.ReadUInt16LittleEndian(l2cap) != sdp.Length || sdp[0] is not (0x05 or 0x07)
            || BinaryPrimitives.ReadUInt16BigEndian(sdp[3..]) != sdp.Length - SdpHeader)
        {
            return false;
        }
        Span<byte> attributes = sdp[SdpHeader..];
        if (Value(attributes, 0x0201) is not { Length: 2 } vendorId)
        {
            return false;
        }
        vendor = BinaryPrimitives.ReadUInt16BigEndian(vendorId);
        BinaryPrimitives.WriteUInt16BigEndian(vendorId, AppleVendor);
        Set(attributes, 0x0202, 0);
        Set(attributes, 0x0203, 0);
        Set(attributes, 0x0205, BluetoothSigSource);
        return true;
    }

    private static void Set(Span<byte> attributes, ushort id, ushort value)
    {
        if (Value(attributes, id) is { Length: 2 } v)
        {
            BinaryPrimitives.WriteUInt16BigEndian(v, value);
        }
    }

    private static Span<byte> Value(Span<byte> attributes, ushort id)
    {
        int at = attributes.IndexOf([(byte)0x09, (byte)(id >> 8), (byte)id, (byte)0x09]);
        return at < 0 || at + 6 > attributes.Length ? [] : attributes.Slice(at + 4, 2);
    }
}
