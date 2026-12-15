using System.Buffers.Binary;

namespace WPods.Service;

/// <summary>
/// The Device ID record (vendor, product, version) Windows gives when asked over SDP. AirPods keep two devices
/// connected, with the audio moving between them, only when both records name Apple (found by the LibrePods project).
/// </summary>
internal static class DeviceIdentity
{
    private const int L2capHeader = 4;
    private const int SdpHeader = 5; // id, transaction (2), parameter length (2)
    private const ushort AppleVendor = 0x004C;
    private const ushort BluetoothSigSource = 0x0001;

    /// <summary>
    /// Puts Apple's vendor ID, product 0 and version 0 in the Device ID record of one L2CAP packet that is a complete
    /// SDP answer. Lengths never change. False (packet untouched) for anything else.
    /// </summary>
    public static bool Rewrite(Span<byte> l2cap, out ushort vendor)
    {
        vendor = 0;
        if (l2cap.Length < L2capHeader + SdpHeader)
        {
            return false;
        }
        Span<byte> sdp = l2cap[L2capHeader..];
        // Service_Attribute or Service_Search_Attribute response.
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

    // The value of a uint16 attribute: 09 <id> 09 <value>; empty when absent.
    private static Span<byte> Value(Span<byte> attributes, ushort id)
    {
        int at = attributes.IndexOf([(byte)0x09, (byte)(id >> 8), (byte)id, (byte)0x09]);
        return at < 0 || at + 6 > attributes.Length ? [] : attributes.Slice(at + 4, 2);
    }
}
