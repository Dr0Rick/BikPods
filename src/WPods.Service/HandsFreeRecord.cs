using System.Buffers.Binary;

namespace WPods.Service;

/// <summary>
/// The service record that says "this PC takes part in Hands-Free calls". AirPods look it up on every link and hang
/// up after about 35 s when an Apple device does not have it. Windows only has it while its audio gateway service is
/// registered, which it often is not after the PC has started.
/// </summary>
internal static class HandsFreeRecord
{
    private const byte SearchAttributeRequest = 0x06;
    private const byte SearchAttributeResponse = 0x07;
    private const ushort ProtocolList = 0x0004;
    private const ushort SupportedFeatures = 0x0311;

    // One search pattern: the service class 0x111F, Hands-Free Audio Gateway.
    private static ReadOnlySpan<byte> SearchPattern => [0x35, 0x03, 0x19, 0x11, 0x1F];

    // The same values that Windows gives.
    private static ReadOnlySpan<byte> Protocols =>
        [0x35, 0x13, 0x35, 0x11, 0x09, 0x00, 0x04, 0x35, 0x0C, 0x35, 0x03, 0x19, 0x01, 0x00, 0x35, 0x05, 0x19, 0x00, 0x03, 0x08, 0x01];

    private static ReadOnlySpan<byte> Features => [0x35, 0x08, 0x35, 0x06, 0x09, 0x03, 0x11, 0x09, 0x00, 0x27];

    public static bool IsRequest(ReadOnlySpan<byte> sdp) => sdp.Length >= 5 && sdp[0] == SearchAttributeRequest;

    /// <summary>The answer to a request for the record, or null when <paramref name="sdp"/> asks for something else.</summary>
    public static byte[]? AnswerTo(ReadOnlySpan<byte> sdp)
    {
        if (sdp.Length != 18 || sdp[0] != SearchAttributeRequest || !sdp[5..10].SequenceEqual(SearchPattern)
            || !sdp[12..15].SequenceEqual((ReadOnlySpan<byte>)[0x35, 0x03, 0x09]) || sdp[17] != 0)
        {
            return null;
        }
        ReadOnlySpan<byte> record;
        switch (BinaryPrimitives.ReadUInt16BigEndian(sdp[15..]))
        {
            case ProtocolList:
                record = Protocols;
                break;
            case SupportedFeatures:
                record = Features;
                break;
            default:
                return null;
        }
        byte[] answer = [SearchAttributeResponse, sdp[1], sdp[2], 0, 0, 0, 0, .. record, 0];
        BinaryPrimitives.WriteUInt16BigEndian(answer.AsSpan(3), (ushort)(record.Length + 3));
        BinaryPrimitives.WriteUInt16BigEndian(answer.AsSpan(5), (ushort)record.Length);
        return answer;
    }

    /// <summary>True when Windows answers the request behind <paramref name="answer"/> with an empty list.</summary>
    public static bool IsMissing(ReadOnlySpan<byte> sdp, ReadOnlySpan<byte> answer) =>
        sdp.Length == 10 && sdp[..3].SequenceEqual(answer[..3])
        && sdp[3..].SequenceEqual((ReadOnlySpan<byte>)[0x00, 0x05, 0x00, 0x02, 0x35, 0x00, 0x00]);
}
