using WPods.Service;

namespace WPods.Tests;

public class DeviceIdentityTests
{
    // L2CAP header (length, CID 0x0041) + SDP_ServiceSearchAttributeResponse with a Device ID record as Windows sends it.
    private static byte[] Response(string attributes, byte pdu = 0x07)
    {
        byte[] list = Convert.FromHexString(attributes);
        byte[] sdp = [pdu, 0x00, 0x01, 0, (byte)(list.Length + 3), 0, (byte)list.Length, .. list, 0x00];
        return [(byte)sdp.Length, 0x00, 0x41, 0x00, .. sdp];
    }

    private const string Windows = "3525" + "3523" + "090200090103" + "090201090006" + "090202090001" + "090203090A00" + "0902042801" + "090205090001";

    [Fact]
    public void Device_id_record_becomes_apples()
    {
        byte[] packet = Response(Windows);
        int length = packet.Length;

        Assert.True(DeviceIdentity.Rewrite(packet, out ushort vendor));

        Assert.Equal(0x0006, vendor);
        Assert.Equal(length, packet.Length);
        string hex = Convert.ToHexString(packet);
        Assert.Contains("09020109004C", hex);
        Assert.Contains("090202090000", hex);
        Assert.Contains("090203090000", hex);
        Assert.Contains("090205090001", hex);
        Assert.Contains("090200090103", hex);
    }

    [Fact]
    public void Usb_vendor_source_becomes_bluetooth_sig()
    {
        byte[] packet = Response(Windows[..^4] + "0002");
        Assert.True(DeviceIdentity.Rewrite(packet, out _));
        Assert.Contains("090205090001", Convert.ToHexString(packet));
    }

    [Theory]
    [InlineData("3508" + "090001350319110B")]          // another service's record
    [InlineData("3503" + "090201")]                    // attribute id without a value
    public void Other_answers_stay_as_they_are(string attributes)
    {
        byte[] packet = Response(attributes);
        byte[] before = [.. packet];
        Assert.False(DeviceIdentity.Rewrite(packet, out _));
        Assert.Equal(before, packet);
    }

    [Fact]
    public void Data_that_is_no_sdp_answer_stays_as_it_is()
    {
        // The same bytes inside a request (0x06) or media must never be touched.
        byte[] request = Response(Windows, pdu: 0x06);
        byte[] before = [.. request];
        Assert.False(DeviceIdentity.Rewrite(request, out _));
        Assert.Equal(before, request);
        Assert.False(DeviceIdentity.Rewrite([], out _));
        Assert.False(DeviceIdentity.Rewrite([0x05, 0x00, 0x41], out _));
        // A length that does not fit the packet.
        byte[] wrong = Response(Windows);
        wrong[8]++;
        Assert.False(DeviceIdentity.Rewrite(wrong, out _));
    }
}
