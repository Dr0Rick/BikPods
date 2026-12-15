using System.Text;
using WPods.Core;

namespace WPods.Tests;

public class SmartRoutingTests
{
    private const ulong Pc = 0x02AAAA000001;
    private const ulong Phone = 0x02BBBB000002;

    private static byte[] Hex(string s) => Convert.FromHexString(s);

    [Fact]
    public void Connected_devices_are_read_from_a_real_packet()
    {
        // Log 2026-12-15 14:52:47.743: the iPhone joined, 50 ms before the AirPods dropped the PC.
        Assert.Equal([Phone, Pc], SmartRouting.ConnectedDevices(Hex("040004002E0001000202BBBB000002010002AAAA0000010206"))!);
        Assert.Equal([Pc], SmartRouting.ConnectedDevices(Hex("040004002E0001000102AAAA0000010206"))!);
    }

    [Fact]
    public void Truncated_or_other_packets_give_no_devices()
    {
        Assert.Null(SmartRouting.ConnectedDevices(Hex("040004000E00010000AAAA0200")));
        Assert.Equal([Phone], SmartRouting.ConnectedDevices(Hex("040004002E0001000202BBBB000002010002AAAA"))!);
        Assert.Null(SmartRouting.ConnectedDevices(Hex("040004002E00")));
    }

    [Fact]
    public void Audio_source_is_read_from_real_packets()
    {
        // The address is reversed in this message; 0x22 = media + mic.
        Assert.Equal(new AudioSource(Pc, 0x22), SmartRouting.Source(Hex("040004000E00010000AAAA0222")));
        Assert.Equal(new AudioSource(Pc, 0x00), SmartRouting.Source(Hex("040004000E00010000AAAA0200")));
        Assert.Null(SmartRouting.Source(Hex("040004002E0001000102AAAA0000010206")));
    }

    [Theory]
    [InlineData(0x00, false, false)]
    [InlineData(0x01, true, true)]
    [InlineData(0x02, true, false)]
    [InlineData(0x20, false, false)]
    [InlineData(0x22, true, false)]
    public void Source_bits(byte bits, bool playing, bool call)
    {
        var source = new AudioSource(Phone, bits);
        Assert.Equal(playing, source.Playing);
        Assert.Equal(call, source.Call);
    }

    [Fact]
    public void Ownership_is_a_control_setting()
    {
        Assert.Equal(Hex("0400040009000601000000"), SmartRouting.Ownership(true));
        Assert.Equal(Hex("0400040009000600000000"), SmartRouting.Ownership(false));
        Assert.False(SmartRouting.OwnershipReport(Hex("0400040009000600000000")));
        Assert.True(SmartRouting.OwnershipReport(Hex("0400040009000601000000")));
        Assert.Null(SmartRouting.OwnershipReport(Hex("0400040009000D02000000")));
    }

    [Fact]
    public void Introduction_matches_the_known_layout()
    {
        byte[] packet = SmartRouting.Introduce(Pc, Phone);
        // 04 00 04 00, opcode 0x10, target address reversed, length, 01, dictionary of 5.
        Assert.Equal("04000400" + "1000" + "020000BBBB02" + "5200" + "01E5", Convert.ToHexString(packet)[..32]);
        Assert.Equal(4 + 2 + 90, packet.Length);
        string text = Encoding.Latin1.GetString(packet);
        Assert.Contains("\x48idleTime\x08\x47newTipi\x01\x49" + "btAddress\x51" + "02:AA:AA:00:00:01\x46" + "btName\x47Windows\x50nearbyAudioScore\x0E", text);
    }

    [Fact]
    public void Take_over_asks_the_other_device_to_give_up_ownership()
    {
        byte[] packet = SmartRouting.TakeOver(Phone);
        string text = Encoding.Latin1.GetString(packet);
        Assert.StartsWith("040004001000020000BBBB02", Convert.ToHexString(packet));
        Assert.Contains("\x4Alocalscore\x30\x64\x46reason\x48Hijackv2\x51" + "audioRoutingScore\x31\x2D\x01\x5F" + "audioRoutingSetOwnershipToFalse\x01\x4Bremotescore", text);
        Assert.Equal(packet.Length - 14, packet[12] | packet[13] << 8);
    }

    [Fact]
    public void A_take_over_by_the_other_device_is_recognised()
    {
        byte[] theirs = SmartRouting.TakeOver(Pc);
        theirs[4] = 0x11;
        Assert.True(SmartRouting.IsTakenOver(theirs));
        // Our own outgoing message (0x10) and other relays are not.
        Assert.False(SmartRouting.IsTakenOver(SmartRouting.TakeOver(Pc)));
        byte[] other = SmartRouting.Introduce(Phone, Pc);
        other[4] = 0x11;
        Assert.False(SmartRouting.IsTakenOver(other));
    }
}
