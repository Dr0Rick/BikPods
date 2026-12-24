using System.Buffers.Binary;
using WPods.Service;

namespace WPods.Tests;

public class HandsFreeRecordTests
{
    private const ushort Handle = 0x100, WindowsSdp = 0x0041, AirPodsSdp = 0x030E;
    private const string AskChannel = "060002000D350319111F0040350309000400";
    private const string AskFeatures = "060001000D350319111F0040350309031100";
    private const string AskBattery = "060002000D350319180A0040350309000900";
    private const string Nothing = "07000200050002350000";

    private readonly HciProxy _proxy = new() { AppleIdentity = true };
    private readonly List<(ushort Cid, string Data)> _toAirPods = [];

    public HandsFreeRecordTests()
    {
        _proxy.SetSender(urb =>
        {
            byte[] packet = urb.Fragments![0];
            _toAirPods.Add((BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(6)), Convert.ToHexString(packet.AsSpan(8))));
        });
        Event("0E01030C00");
        Event("0E01051000FD03FF08000000");
        Event("0E01091000010000AAAA02");
        Event("030000016655443322110100");
        Event("0800000101");
        _ = _proxy.OpenAsync(0x112233445566, CancellationToken.None);
        _toAirPods.Clear();
    }

    [Fact]
    public void The_service_answers_when_windows_has_no_hands_free()
    {
        AirPods(AskChannel);
        Assert.True(Windows(Nothing));
        Assert.Equal((AirPodsSdp, "0700020018001535133511090004350C35031901003505190003080100"), Assert.Single(_toAirPods));
    }

    [Fact]
    public void The_features_are_answered_too()
    {
        AirPods(AskFeatures);
        Assert.True(Windows("07000100050002350000"));
        Assert.Equal((AirPodsSdp, "070001000D000A3508350609031109002700"), Assert.Single(_toAirPods));
    }

    [Fact]
    public void An_answer_from_windows_goes_through()
    {
        AirPods(AskChannel);
        Assert.False(Windows("0700020018001535133511090004350C35031901003505190003080100"));
        Assert.Empty(_toAirPods);
    }

    [Fact]
    public void Nothing_to_say_about_other_services_stays_that_way()
    {
        AirPods(AskChannel);
        AirPods(AskBattery);
        Assert.False(Windows(Nothing));
        Assert.Empty(_toAirPods);
    }

    [Fact]
    public void Without_the_apple_identity_windows_answers_alone()
    {
        _proxy.AppleIdentity = false;
        AirPods(AskChannel);
        Assert.False(Windows(Nothing));
        Assert.Empty(_toAirPods);
    }

    [Fact]
    public void The_question_still_reaches_windows()
    {
        AirPods(AskChannel);
        byte[] buffer = new byte[2048];
        int n = _proxy.Take(events: false, buffer, out _);
        Assert.EndsWith(AskChannel, Convert.ToHexString(buffer, 0, n));
    }

    private void Event(string hex)
    {
        byte[] e = Convert.FromHexString(hex);
        _proxy.FeedEvents([e[0], (byte)(e.Length - 1), .. e[1..]], complete: true);
    }

    private bool Windows(string hex) => _proxy.FilterWindowsAcl(Acl(AirPodsSdp, 0, hex));

    private void AirPods(string hex) => _proxy.FeedAcl(Acl(WindowsSdp, 2, hex));

    private static byte[] Acl(ushort cid, int pb, string hex)
    {
        byte[] data = Convert.FromHexString(hex);
        var packet = new byte[8 + data.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, (ushort)(Handle | (pb << 12)));
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)(4 + data.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), (ushort)data.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), cid);
        data.CopyTo(packet, 8);
        return packet;
    }
}
