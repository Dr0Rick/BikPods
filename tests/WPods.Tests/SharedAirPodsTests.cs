using System.Buffers.Binary;
using WPods.Service;

namespace WPods.Tests;

/// <summary>
/// The A2DP stream while the AirPods are shared with an iPhone, in the order of the log of 2026-12-15 15:37: the iPhone
/// takes over, the AirPods suspend the stream, sound starts here, this PC owns the connection again.
/// </summary>
public class SharedAirPodsTests
{
    private const ushort Handle = 0x100;
    private const ushort WindowsSignal = 0x0040, AirPodsSignal = 0xA30D;
    private const ushort WindowsMedia = 0x0043, AirPodsMedia = 0xA710;
    private const byte Open = 0x06, Start = 0x07, Suspend = 0x09;

    private readonly HciProxy _proxy = new() { AppleIdentity = true };
    private readonly List<(ushort Cid, byte[] Data)> _toAirPods = [];
    private ushort _aapLocal;
    private readonly List<byte[]> _echoes = [];

    public SharedAirPodsTests()
    {
        _proxy.SetSender(urb =>
        {
            byte[] packet = urb.Fragments![0];
            ushort cid = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(6));
            if (cid == 1 && packet[8] == 0x08)
            {
                lock (_echoes)
                {
                    _echoes.Add(packet[8..]);
                }
                return;
            }
            _toAirPods.Add((cid, packet[8..]));
        });
        Event(0x0E, 0x01, 0x03, 0x0C, 0x00);                               // HCI_Reset done: ACL data is framed
        Event(0x0E, 0x01, 0x05, 0x10, 0x00, 0xFD, 0x03, 0xFF, 0x08, 0x00, 0x00, 0x00); // 8 buffers of 1021 bytes
        Event(0x0E, 0x01, 0x09, 0x10, 0x00, 0x01, 0x00, 0x00, 0xAA, 0xAA, 0x02); // this PC's address
        Event(0x03, 0x00, 0x00, 0x01, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11, 0x01, 0x00);
        Event(0x08, 0x00, 0x00, 0x01, 0x01);
        // Windows opens the AVDTP signaling and media channels; the AirPods accept both.
        OpenWindowsChannel(0x05, WindowsSignal, AirPodsSignal);
        Windows(AirPodsSignal, 0x10, Open, 0x08);
        AirPods(WindowsSignal, 0x12, Open);
        OpenWindowsChannel(0x06, WindowsMedia, AirPodsMedia);
        OpenAap();
        // Windows plays.
        Windows(AirPodsSignal, 0x20, Start, 0x08);
        AirPods(WindowsSignal, 0x22, Start);
        _toAirPods.Clear();
        FromAirPods();
    }

    [Fact]
    public void The_iphone_takes_over_and_windows_keeps_its_stream()
    {
        Connected(2);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        // Answered for Windows, which never hears of it: told, it would not start its stream again by itself.
        Assert.Equal([(AirPodsSignal, new byte[] { 0x52, Suspend })], _toAirPods, Same);
        Assert.Empty(FromAirPods());
        // What Windows still plays goes nowhere.
        Assert.True(Media());
    }

    [Fact]
    public void Back_at_this_pc_the_stream_starts_at_once_and_media_flows()
    {
        Connected(2);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        _toAirPods.Clear();

        Ownership(true);

        (ushort cid, byte[] start) = Assert.Single(_toAirPods);
        Assert.Equal(AirPodsSignal, cid);
        Assert.Equal((Start, (byte)0x08), (start[1], start[2]));
        AirPods(WindowsSignal, (byte)((start[0] & 0xF0) | 0x02), Start);
        Assert.Empty(FromAirPods());
        Assert.False(Media());
    }

    [Fact]
    public void Sound_that_starts_here_meanwhile_waits_for_the_ownership()
    {
        Connected(2);
        // Windows paused, then the iPhone takes over, then Windows plays again.
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        Source(Phone, 0x02);
        Assert.True(Windows(AirPodsSignal, 0x30, Suspend, 0x08));
        Assert.True(Windows(AirPodsSignal, 0x40, Start, 0x08));
        Assert.Equal([0x32, 0x42], FromAirPods().Select(p => p[8]));
        Assert.True(Media());
        _toAirPods.Clear();

        Ownership(true);

        Assert.Equal(Start, Assert.Single(_toAirPods).Data[1]);
        Assert.False(Media());
    }

    [Fact]
    public void With_windows_silent_nothing_starts_and_its_next_start_goes_through()
    {
        Connected(2);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        Windows(AirPodsSignal, 0x30, Suspend, 0x08);
        _toAirPods.Clear();

        Ownership(true);

        Assert.Empty(_toAirPods);
        Assert.False(Windows(AirPodsSignal, 0x40, Start, 0x08));
        Assert.False(Media());
    }

    [Fact]
    public void The_iphone_leaving_gives_the_stream_back()
    {
        Connected(2);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        _toAirPods.Clear();
        Connected(1);
        Assert.Equal(Start, Assert.Single(_toAirPods).Data[1]);
        Assert.False(Media());
    }

    [Fact]
    public async Task Without_an_ownership_report_the_stream_comes_back_anyway()
    {
        Connected(2);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        _toAirPods.Clear();
        _proxy.Send(_channel!, [0x04, 0x00, 0x04, 0x00, 0x09, 0x00, 0x06, 0x01, 0x00, 0x00, 0x00]);
        Assert.Single(_toAirPods);
        await Task.Delay(900);
        Assert.Contains(_toAirPods, p => p.Cid == AirPodsSignal && p.Data[1] == Start);
        Assert.False(Media());
    }

    [Fact]
    public void Alone_or_switched_off_windows_gets_the_suspend()
    {
        Connected(1);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        Assert.Single(FromAirPods());
        Assert.Empty(_toAirPods);

        _proxy.AppleIdentity = false;
        Connected(2);
        FromAirPods();
        AirPods(WindowsSignal, 0x60, Suspend, 0x04);
        Assert.Single(FromAirPods());
        Assert.Empty(_toAirPods);
        Assert.False(Media());
    }

    [Fact]
    public void With_the_iphone_paused_new_sound_here_plays_at_once()
    {
        // Log 15:39:54 to 15:40:07: the iPhone played, paused, then Windows started on its own.
        Connected(2);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        Source(Phone, 0x02);
        Windows(AirPodsSignal, 0x30, Suspend, 0x08);
        Source(0, 0x00);
        _toAirPods.Clear();

        Assert.False(Windows(AirPodsSignal, 0x40, Start, 0x08));
        Assert.Empty(_toAirPods);
        Assert.False(Media());
    }

    [Fact]
    public void An_iphone_listed_as_gone_does_not_count()
    {
        // Log 15:38:18: still listed after the AirPods lost it, with state 0.
        Connected(2, phoneState: 0);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        Assert.Single(FromAirPods());
        Assert.Empty(_toAirPods);
    }

    [Fact]
    public async Task A_refused_start_is_tried_again_while_windows_plays()
    {
        Connected(2);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        _toAirPods.Clear();
        Ownership(true);
        byte[] start = Assert.Single(_toAirPods).Data;
        AirPods(WindowsSignal, (byte)((start[0] & 0xF0) | 0x03), Start, 0x08, 0x31);
        _toAirPods.Clear();

        Assert.False(Media());
        byte[] again = Assert.Single(_toAirPods).Data;
        Assert.Equal(Start, again[1]);
        // Not once per packet.
        Assert.False(Media());
        Assert.Single(_toAirPods);
        AirPods(WindowsSignal, (byte)((again[0] & 0xF0) | 0x03), Start, 0x08, 0x31);
        Assert.False(Media());
        Assert.Single(_toAirPods);
        await Task.Delay(350);
        Assert.False(Media());
        Assert.Equal(2, _toAirPods.Count);
    }

    [Fact]
    public async Task Without_media_the_airpods_are_not_left_waiting()
    {
        // They reset after 10 s without sound and lose the iPhone (log 15:33:23, 15:37:41, 15:40:31).
        Connected(2);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        _toAirPods.Clear();
        Ownership(true);
        Accept(Start);
        await Task.Delay(3300);
        byte[] suspend = Assert.Single(_toAirPods).Data;
        Assert.Equal(Suspend, suspend[1]);
        Accept(Suspend);
        // Started again only by Windows' sound, not by the answer.
        Assert.Empty(_toAirPods);
        Assert.False(Media());
        Assert.Equal(Start, Assert.Single(_toAirPods).Data[1]);
    }

    [Fact]
    public void Closing_the_app_gives_the_stream_back()
    {
        Connected(2);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        _toAirPods.Clear();
        _proxy.Close(_channel!);
        Assert.Contains(_toAirPods, p => p.Cid == AirPodsSignal && p.Data[1] == Start);
        Assert.False(Media());
    }

    [Fact]
    public void Switching_off_gives_the_stream_back()
    {
        Connected(2);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        _toAirPods.Clear();
        _proxy.AppleIdentity = false;
        Assert.Equal(Start, Assert.Single(_toAirPods).Data[1]);
        Assert.False(Media());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void A_packet_longer_than_its_message_is_harmless(int declared)
    {
        Connected(2);
        // The bytes after the declared L2CAP length look like a SUSPEND, or like an answer to a command of ours.
        foreach (byte first in (byte[])[0x50, 0x52, 0x53, 0x82])
        {
            byte[] packet = Acl(WindowsSignal, 2, [first, Suspend, 0x04, 0x00]);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), (ushort)declared);
            _proxy.FeedAcl(packet);
        }
        FromAirPods();
        // The proxy still works.
        AirPods(WindowsSignal, 0x60, Suspend, 0x04);
        _toAirPods.Clear();
        Ownership(true);
        Assert.Contains(_toAirPods, p => p.Cid == AirPodsSignal && p.Data[1] == Start);
        // An answer cut short while a command of ours waits for it.
        byte[] answer = Acl(WindowsSignal, 2, [(byte)((_toAirPods[^1].Data[0] & 0xF0) | 0x02), Start]);
        BinaryPrimitives.WriteUInt16LittleEndian(answer.AsSpan(4), 1);
        _proxy.FeedAcl(answer);
        Assert.False(Media());
    }

    [Theory]
    [InlineData(13)]
    [InlineData(0x1000)]
    [InlineData(0xFFFF)]
    public void A_message_that_is_not_complete_in_its_first_bytes_goes_to_windows_unchanged(int declared)
    {
        Connected(2);
        byte[] packet = Acl(WindowsSignal, 2, [0x50, Suspend, 0x04, 0x00]);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), (ushort)declared);
        _proxy.FeedAcl(packet);
        Assert.Equal(packet, Assert.Single(FromAirPods()));
        Assert.Empty(_toAirPods);
        Assert.False(Media());
    }

    [Fact]
    public async Task The_late_give_back_does_not_undo_a_newer_hold()
    {
        Connected(2);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        _proxy.Send(_channel!, [0x04, 0x00, 0x04, 0x00, 0x09, 0x00, 0x06, 0x01, 0x00, 0x00, 0x00]);
        Ownership(true);
        Accept(Start);
        // The iPhone takes over again within the 500 ms the proxy waits for the ownership report.
        AirPods(WindowsSignal, 0x60, Suspend, 0x04);
        Source(Phone, 0x02);
        _toAirPods.Clear();
        await Task.Delay(800);
        Assert.Empty(_toAirPods);
        Assert.True(Media());
    }

    [Fact]
    public async Task Owned_but_not_played_the_stream_is_restarted()
    {
        // The iPhone is quiet, Windows' START goes through, then the ownership comes and the AirPods stop playing this PC.
        Connected(2);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        Windows(AirPodsSignal, 0x30, Suspend, 0x08);
        Windows(AirPodsSignal, 0x40, Start, 0x08);
        AirPods(WindowsSignal, 0x42, Start);
        Source(Pc, 0x02);
        Ownership(true);
        Source(0, 0x00);
        FromAirPods();
        _toAirPods.Clear();
        await Task.Delay(700);
        Assert.Equal(Suspend, Assert.Single(_toAirPods).Data[1]);
        // "Bad state" (0x31): they had stopped it already. Windows' media starts it again.
        Refuse(Suspend, 0x31);
        Assert.False(Media());
        Assert.Equal(Start, Assert.Single(_toAirPods).Data[1]);
        Accept(Start);
        Assert.Empty(FromAirPods());
    }

    [Fact]
    public async Task Owned_and_played_the_stream_is_left_alone()
    {
        Connected(2);
        Source(Pc, 0x02);
        _toAirPods.Clear();
        Ownership(true);
        await Task.Delay(700);
        Assert.Empty(_toAirPods);
    }

    [Fact]
    public void Windows_gets_every_dropped_packet_reported_in_a_transfer_of_its_own()
    {
        // Windows has 4 packets on the way at most and reads one event per transfer: an event glued to another one is
        // lost, and after four lost reports it sends nothing to the AirPods any more (2026-12-15 15:59: no sound, and
        // Disconnect hung).
        Connected(2);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        Events();
        int dropped = 0, reported = 0;
        var windowsCredits = 4;
        for (int round = 0; round < 200; round++)
        {
            while (windowsCredits > 0)
            {
                Assert.True(Media());
                windowsCredits--;
                dropped++;
            }
            // An LE advertising report from the controller arrives between them.
            Event(0x3E, 0x02, 0x01, 0x00, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x00, 0xB0);
            byte[] transfer = new byte[64];
            for (int i = 0; i < 3 && _proxy.Take(events: true, transfer, out _) is > 0 and int n; i++)
            {
                Assert.Equal(n, 2 + transfer[1]);
                if (transfer[0] == 0x13)
                {
                    windowsCredits++;
                    reported++;
                }
                if (windowsCredits > 0)
                {
                    Assert.True(Media());
                    windowsCredits--;
                    dropped++;
                }
            }
        }
        foreach (byte[] e in Events())
        {
            Assert.Equal(e.Length, 2 + e[1]);
            reported += e[0] == 0x13 ? 1 : 0;
        }
        Assert.Equal(dropped, reported);
    }

    [Fact]
    public async Task While_held_the_airpods_are_asked_for_a_sign_of_life_so_windows_gets_its_answers()
    {
        // What the proxy answers itself reaches Windows only with the controller's next event or packet.
        Connected(2);
        AirPods(WindowsSignal, 0x50, Suspend, 0x04);
        Source(Phone, 0x02);
        Assert.True(Windows(AirPodsSignal, 0x30, Suspend, 0x08));
        byte[] echo = Assert.Single(_echoes);
        Assert.Equal((0x08, 4), (echo[0], echo.Length));
        // Not for every dropped packet, but the last one is followed by one too.
        Assert.True(Media());
        Assert.True(Media());
        Assert.Single(_echoes);
        await Task.Delay(200);
        Assert.Equal(2, _echoes.Count);
        // The answers are the proxy's: Windows sees only its SUSPEND accepted.
        foreach (byte[] e in _echoes)
        {
            AirPods(0x0001, 0x09, e[1], 0x00, 0x00);
        }
        Assert.Equal(0x32, Assert.Single(FromAirPods())[8]);
    }

    [Fact]
    public async Task The_self_test_holds_and_gives_back()
    {
        Connected(2);
        Task test = _proxy.SimulateTakeOverAsync(TimeSpan.FromMilliseconds(300));
        Accept(Suspend);
        Assert.True(Media());
        await test;
        Accept(Start);
        Assert.False(Media());
        Assert.Empty(FromAirPods());
    }

    [Fact]
    public void Back_and_forth_many_times()
    {
        Connected(2);
        for (int i = 0; i < 50; i++)
        {
            AirPods(WindowsSignal, (byte)(i << 4), Suspend, 0x04);
            Source(Phone, 0x02);
            Assert.True(Media());
            _toAirPods.Clear();
            Ownership(true);
            Accept(Start);
            Source(Pc, 0x02);
            Assert.False(Media());
            Assert.Empty(FromAirPods());
        }
    }

    // ---- Simulated traffic ----

    private const ulong Pc = 0x02AAAA000001, Phone = 0x02BBBB000002;

    // The AirPods accept the command of ours they got last.
    private void Accept(byte signal)
    {
        byte[] sent = _toAirPods.Last(p => p.Cid == AirPodsSignal && p.Data[1] == signal).Data;
        _toAirPods.Clear();
        AirPods(WindowsSignal, (byte)((sent[0] & 0xF0) | 0x02), signal);
    }

    private void Refuse(byte signal, byte error)
    {
        byte[] sent = _toAirPods.Last(p => p.Cid == AirPodsSignal && p.Data[1] == signal).Data;
        _toAirPods.Clear();
        AirPods(WindowsSignal, (byte)((sent[0] & 0xF0) | 0x03), signal, 0x08, error);
    }

    private void Source(ulong address, byte bits) => AirPods(_aapLocal, [0x04, 0x00, 0x04, 0x00, 0x0E, 0x00,
        .. Enumerable.Range(0, 6).Select(i => (byte)(address >> (8 * i))), bits]);

    private AapChannel? _channel;

    private static bool Same((ushort Cid, byte[] Data) a, (ushort Cid, byte[] Data) b) => a.Cid == b.Cid && a.Data.AsSpan().SequenceEqual(b.Data);

    private void Event(byte code, params byte[] parameters) => _proxy.FeedEvents([code, (byte)parameters.Length, .. parameters], complete: true);

    private static byte[] Acl(ushort cid, int boundary, ReadOnlySpan<byte> data)
    {
        byte[] packet = [0, 0, 0, 0, 0, 0, 0, 0, .. data];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, (ushort)(Handle | boundary << 12));
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)(4 + data.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), (ushort)data.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), cid);
        return packet;
    }

    // Windows sends; true when the proxy keeps it from the radio.
    private bool Windows(ushort cid, params byte[] data) => _proxy.FilterWindowsAcl(Acl(cid, 0, data));

    private bool Media() => Windows(AirPodsMedia, 0x80, 0x60, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00);

    private void AirPods(ushort cid, params byte[] data) => _proxy.FeedAcl(Acl(cid, 2, data));

    // Packets Windows got since the last call.
    private List<byte[]> FromAirPods()
    {
        var packets = new List<byte[]>();
        byte[] buffer = new byte[2048];
        while (_proxy.Take(events: false, buffer, out _) is > 0 and int n)
        {
            packets.Add(buffer[..n]);
        }
        return packets;
    }

    private List<byte[]> Events()
    {
        var events = new List<byte[]>();
        byte[] transfer = new byte[300];
        while (_proxy.Take(events: true, transfer, out _) is > 0 and int n)
        {
            events.Add(transfer[..n]);
        }
        return events;
    }

    private void OpenWindowsChannel(byte id, ushort windows, ushort airPods)
    {
        Windows(0x0001, 0x02, id, 0x04, 0x00, 0x19, 0x00, (byte)windows, (byte)(windows >> 8));
        AirPods(0x0001, 0x03, id, 0x08, 0x00, (byte)airPods, (byte)(airPods >> 8), (byte)windows, (byte)(windows >> 8), 0x00, 0x00, 0x00, 0x00);
    }

    private void OpenAap()
    {
        Task<(int Error, AapChannel? Channel)> open = _proxy.OpenAsync(0x112233445566, CancellationToken.None);
        byte[] request = _toAirPods[^1].Data;
        _aapLocal = BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(6));
        byte lo = (byte)_aapLocal, hi = (byte)(_aapLocal >> 8);
        AirPods(0x0001, 0x03, request[1], 0x08, 0x00, 0x09, 0x75, lo, hi, 0x00, 0x00, 0x00, 0x00);
        byte[] configure = _toAirPods.Last(p => p.Cid == 1 && p.Data[0] == 0x04).Data;
        AirPods(0x0001, 0x05, configure[1], 0x06, 0x00, lo, hi, 0x00, 0x00, 0x00, 0x00);
        AirPods(0x0001, 0x04, 0x33, 0x04, 0x00, lo, hi, 0x00, 0x00);
        Assert.True(open.Wait(2000));
        Assert.Equal(0, open.Result.Error);
        _channel = open.Result.Channel;
    }

    private void Ownership(bool here) => AirPods(_aapLocal, 0x04, 0x00, 0x04, 0x00, 0x09, 0x00, 0x06, here ? (byte)1 : (byte)0, 0x00, 0x00, 0x00);

    private void Connected(int devices, byte phoneState = 2)
    {
        byte[] self = [0x02, 0xAA, 0xAA, 0x00, 0x00, 0x01, 0x02, 0x07], phone = [0x02, 0xBB, 0xBB, 0x00, 0x00, 0x02, phoneState, 0x11];
        AirPods(_aapLocal, [0x04, 0x00, 0x04, 0x00, 0x2E, 0x00, 0x01, 0x00, (byte)devices, .. self, .. devices > 1 ? phone : []]);
    }
}
