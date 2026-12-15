using System.Buffers.Binary;

namespace WPods.Service;

internal sealed partial class HciProxy
{
    public bool AppleIdentity
    {
        get => Volatile.Read(ref _appleIdentity);
        set
        {
            lock (_gate)
            {
                Volatile.Write(ref _appleIdentity, value);
                if (!value)
                {
                    foreach (Link link in _links.Values)
                    {
                        EndSharedLocked(link, "switching turned off");
                    }
                }
            }
        }
    }

    private bool _appleIdentity;

    // Shared AirPods hang up after 30 s when Hands-Free is refused.
    private bool GatewayWanted(ulong address) => AppleIdentity || HdVoiceOn(address);

    public void RewriteWindowsAcl(byte[] packets)
    {
        if (!AppleIdentity)
        {
            return;
        }
        lock (_gate)
        {
            for (int at = 0; at + 4 <= packets.Length;)
            {
                ushort header = BinaryPrimitives.ReadUInt16LittleEndian(packets.AsSpan(at));
                int length = BinaryPrimitives.ReadUInt16LittleEndian(packets.AsSpan(at + 2));
                int end = Math.Min(packets.Length, at + 4 + length);
                if (((header >> 12) & 3) != 1 && _links.TryGetValue(header & 0x0FFF, out Link? link) && link.AapDevice
                    && DeviceIdentity.Rewrite(packets.AsSpan(at + 4, end - at - 4), out ushort vendor))
                {
                    Log.Info("did", $"{link.Address:X12}: the AirPods asked for the Device ID, vendor 0x{vendor:X4} -> 0x004C");
                }
                at += 4 + length;
            }
        }
    }

    private static readonly TimeSpan OwnershipReportTimeout = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan MediaCheckDelay = TimeSpan.FromSeconds(3);
    private const int HealPauseMs = 300;
    private const int NudgeMs = 100;

    // Windows must not see this SUSPEND: it would not start the stream again by itself.
    private bool IsSuspendForOther(Link link, ushort cid, ReadOnlySpan<byte> data) =>
        AppleIdentity && link.Shared && link.Avdtp is { } a && cid == a.SignalLocal
        && data.Length >= 2 && (data[0] & 0x0F) == 0 && (data[1] & 0x3F) == AvdtpSuspend;

    private void OnSuspendForOtherLocked(Link link, ReadOnlySpan<byte> data)
    {
        AvdtpState a = link.Avdtp!;
        SendL2capLocked(link, a.SignalRemote, [(byte)((data[0] & 0xF0) | 0x02), AvdtpSuspend]);
        a.Streaming = false;
        link.A2dpHeld = true;
        link.HeldForOther = true;
        link.HoldId++;
        Log.Info("a2dp", $"{link.Address:X12}: the other device plays: stream held (Windows streams={a.WindowsStreaming})");
    }

    private void GiveBackA2dpLocked(Link link, string why)
    {
        if (!link.HeldForOther)
        {
            return;
        }
        link.HeldForOther = false;
        Log.Info("a2dp", $"{link.Address:X12}: {why}: stream given back (Windows streams={link.Avdtp?.WindowsStreaming})");
        if (link.Voice is not null || link.Avdtp is not { } a)
        {
            return;
        }
        a.MediaPackets = 0;
        if (a.OwnLabel >= 0)
        {
            link.A2dpHeld = false;
        }
        else
        {
            ReleaseA2dpLocked(link);
        }
        _ = CheckMediaAsync(link, a);
    }

    private void EndSharedLocked(Link link, string why)
    {
        link.Shared = false;
        link.OtherPlays = false;
        GiveBackA2dpLocked(link, why);
    }

    // Queued answers only reach Windows along with the next real event, so ask for one.
    private void NudgeLocked(Link link)
    {
        long now = Environment.TickCount64;
        if (now >= link.EchoNotBefore)
        {
            link.EchoNotBefore = now + NudgeMs;
            byte id = link.NextId;
            link.NextId = link.NextId == 0xFF ? (byte)0xC0 : (byte)(link.NextId + 1);
            link.EchoId = id;
            SendCommandLocked(link, 0x08, id, []);
        }
        else if (!link.EchoPlanned)
        {
            link.EchoPlanned = true;
            _ = NudgeLaterAsync(link, (int)(link.EchoNotBefore - now));
        }
    }

    private async Task NudgeLaterAsync(Link link, int delay)
    {
        await Task.Delay(delay + 1).ConfigureAwait(false);
        lock (_gate)
        {
            link.EchoPlanned = false;
            if (_links.TryGetValue(link.Handle, out Link? current) && current == link)
            {
                NudgeLocked(link);
            }
        }
    }

    public async Task SimulateTakeOverAsync(TimeSpan hold)
    {
        Link? link;
        lock (_gate)
        {
            link = _links.Values.FirstOrDefault(l => l is { Avdtp: { Seid: > 0, OwnLabel: < 0 }, HeldForOther: false, A2dpHeld: false });
            if (!AppleIdentity || link is null)
            {
                Log.Warn("a2dp", "self-test: no AirPods stream to hold");
                return;
            }
            Log.Info("a2dp", $"{link.Address:X12}: self-test: held for {hold.TotalSeconds:0.#} s");
            link.A2dpHeld = true;
            link.HeldForOther = true;
            link.OtherPlays = true;
            link.HoldId++;
            SendOwnAvdtpLocked(link, link.Avdtp!, AvdtpSuspend);
        }
        await Task.Delay(hold).ConfigureAwait(false);
        lock (_gate)
        {
            link.OtherPlays = false;
            if (_links.TryGetValue(link.Handle, out Link? current) && current == link)
            {
                GiveBackA2dpLocked(link, "self-test over");
            }
        }
    }

    // AirPods that get no sound after a START reset themselves after about 10 s.
    private async Task CheckMediaAsync(Link link, AvdtpState a)
    {
        await Task.Delay(MediaCheckDelay).ConfigureAwait(false);
        lock (_gate)
        {
            if (!_links.TryGetValue(link.Handle, out Link? current) || current != link || link.Avdtp != a || link.A2dpHeld)
            {
                return;
            }
            Log.Info("a2dp", $"{link.Address:X12}: {a.MediaPackets} media packets in {MediaCheckDelay.TotalSeconds:0} s (streams at the AirPods={a.Streaming})");
            if (a.MediaPackets == 0 && a.Streaming && a.OwnLabel < 0 && a.Seid > 0)
            {
                a.IdleSuspend = true;
                SendOwnAvdtpLocked(link, a, AvdtpSuspend);
            }
        }
    }

    private void HealStreamLocked(Link link, AvdtpState a)
    {
        long now = Environment.TickCount64;
        if (!AppleIdentity || a.Streaming || !a.WindowsStreaming || a.OwnLabel >= 0 || a.Seid == 0 || link.Voice is not null
            || now < a.HealNotBefore)
        {
            return;
        }
        a.HealNotBefore = now + HealPauseMs;
        SendOwnAvdtpLocked(link, a, AvdtpStart);
    }

    private void OnSharedMessageLocked(Link link, ReadOnlySpan<byte> p)
    {
        if (!AppleIdentity || p.Length < 9 || p[0] != 0x04 || p[2] != 0x04 || p[5] != 0)
        {
            return;
        }
        if (p[4] == 0x2E)
        {
            int connected = 0;
            for (int i = 0, at = 9; i < p[8] && at + 8 <= p.Length; i++, at += 8)
            {
                connected += p[at + 6] != 0 ? 1 : 0;
            }
            link.Shared = connected > 1;
            if (!link.Shared)
            {
                EndSharedLocked(link, "the other device left");
            }
        }
        else if (p[4] == 0x0E && p.Length >= 13)
        {
            ulong source = ReadAddress(p[6..]);
            bool plays = (p[12] & 0x03) != 0;
            link.OtherPlays = source != 0 && source != _localAddress && plays;
            link.PlaysHere = source != 0 && source == _localAddress && plays;
        }
        else if (p[4] == 0x09 && p[6] == 0x06 && p[7] == 1)
        {
            GiveBackA2dpLocked(link, "this PC owns the connection");
            _ = CheckOwnedStreamAsync(link, link.HoldId);
        }
    }

    private async Task CheckOwnedStreamAsync(Link link, int hold)
    {
        await Task.Delay(OwnershipReportTimeout).ConfigureAwait(false);
        lock (_gate)
        {
            if (!_links.TryGetValue(link.Handle, out Link? current) || current != link || link.HoldId != hold || !AppleIdentity
                || link.PlaysHere || link.OtherPlays || link.A2dpHeld || link.Voice is not null
                || link.Avdtp is not { WindowsStreaming: true, Streaming: true, Seid: > 0, OwnLabel: < 0 } a)
            {
                return;
            }
            Log.Info("a2dp", $"{link.Address:X12}: the AirPods do not play this PC's stream: restarting it");
            SendOwnAvdtpLocked(link, a, AvdtpSuspend);
        }
    }

    private void NoteOwnershipRequestLocked(Link link, ReadOnlySpan<byte> p)
    {
        if (link.HeldForOther && p.Length >= 8 && p[0] == 0x04 && p[2] == 0x04 && p[4] == 0x09 && p[5] == 0 && p[6] == 0x06 && p[7] == 1)
        {
            _ = GiveBackLateAsync(link, link.HoldId);
        }
    }

    private async Task GiveBackLateAsync(Link link, int hold)
    {
        await Task.Delay(OwnershipReportTimeout).ConfigureAwait(false);
        lock (_gate)
        {
            if (_links.TryGetValue(link.Handle, out Link? current) && current == link && link.HoldId == hold)
            {
                GiveBackA2dpLocked(link, "no ownership report");
            }
        }
    }

    private void LogAvdtp(Link link, string from, ReadOnlySpan<byte> data)
    {
        if (!AppleIdentity || data.Length < 2 || (data[0] & 0x0C) != 0 || (data[1] & 0x3F) is not (AvdtpOpen or AvdtpStart or AvdtpClose or AvdtpSuspend or 0x0A))
        {
            return;
        }
        string signal = (data[1] & 0x3F) switch
        {
            AvdtpOpen => "OPEN",
            AvdtpStart => "START",
            AvdtpClose => "CLOSE",
            AvdtpSuspend => "SUSPEND",
            _ => "ABORT",
        };
        string kind = (data[0] & 0x03) switch { 0 => "", 2 => " accepted", _ => $" rejected ({Convert.ToHexString(data[2..Math.Min(data.Length, 4)])})" };
        Log.Info("a2dp", $"{link.Address:X12}: {from} {signal}{kind}");
    }
}
