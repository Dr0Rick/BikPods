using System.Buffers.Binary;

namespace WPods.Service;

internal sealed partial class HciProxy
{
    private const ushort AvdtpPsm = 0x0019;
    private const byte AvdtpOpen = 0x06;
    private const byte AvdtpStart = 0x07;
    private const byte AvdtpClose = 0x08;
    private const byte AvdtpSuspend = 0x09;
    private const byte AvdtpSetConfiguration = 0x03;
    private static readonly TimeSpan AvdtpAnswerTimeout = TimeSpan.FromSeconds(1);

    public bool FilterWindowsAcl(byte[] packets)
    {
        lock (_gate)
        {
            bool drop = true;
            bool any = false;
            ForEachPacket(packets, (handle, pb, payload) =>
            {
                any = true;
                if (!_links.TryGetValue(handle, out Link? link) || !OnWindowsPacketLocked(link, pb, payload))
                {
                    drop = false;
                }
            });
            if (!any || !drop)
            {
                return false;
            }
            ForEachPacket(packets, (handle, _, _) => CompleteDroppedLocked(handle));
            ForEachPacket(packets, (handle, _, _) =>
            {
                if (_links.TryGetValue(handle, out Link? link) && link.HeldForOther)
                {
                    NudgeLocked(link);
                }
            });
            return true;
        }
    }

    private bool OnWindowsPacketLocked(Link link, int pb, ReadOnlySpan<byte> payload)
    {
        if (pb == 1)
        {
            return link.DroppingPdu;
        }
        link.DroppingPdu = false;
        if (payload.Length < 4)
        {
            return false;
        }
        ushort cid = BinaryPrimitives.ReadUInt16LittleEndian(payload[2..]);
        ReadOnlySpan<byte> data = payload[4..];
        if (cid == 0x0001)
        {
            NoteWindowsSignalingLocked(link, data);
            NoteWindowsRfcommLocked(link, data);
            return false;
        }
        if (link.HandsFreeAnswer is { } record && data.Length >= 3 && data[..3].SequenceEqual(record.AsSpan(0, 3)))
        {
            link.HandsFreeAnswer = null;
            if (HandsFreeRecord.IsMissing(data, record))
            {
                Log.Info("hfp", $"{link.Address:X12}: Windows has no Hands-Free record: the service gives it");
                SendL2capLocked(link, cid, record);
                return true;
            }
        }
        if (link.Avdtp is not { } a)
        {
            return false;
        }
        if (cid == a.MediaRemote && link.A2dpHeld)
        {
            link.DroppingPdu = BinaryPrimitives.ReadUInt16LittleEndian(payload) + 4 > payload.Length;
            return true;
        }
        if (cid == a.MediaRemote)
        {
            a.MediaPackets++;
            HealStreamLocked(link, a);
        }
        if (cid == a.SignalRemote)
        {
            LogAvdtp(link, "Windows", data);
        }
        if (cid != a.SignalRemote || data.Length < 2 || (data[0] & 0x0F) != 0)
        {
            return false;
        }
        byte label = (byte)(data[0] >> 4);
        byte signal = (byte)(data[1] & 0x3F);
        a.LastWindowsLabel = label;
        if (signal is AvdtpSetConfiguration or AvdtpOpen or AvdtpStart or AvdtpSuspend && data.Length >= 3)
        {
            a.Seid = (byte)(data[2] >> 2);
        }
        switch (signal)
        {
            case AvdtpStart:
                a.WindowsStreaming = true;
                if (link.HeldForOther && !link.OtherPlays && link.Voice is null)
                {
                    Log.Info("a2dp", $"{link.Address:X12}: Windows starts while the other device is quiet: stream given back");
                    link.HeldForOther = false;
                    link.A2dpHeld = false;
                }
                if (link.A2dpHeld)
                {
                    AnswerWindowsLocked(link, a, label, signal);
                    return true;
                }
                a.Streaming = true;
                break;
            case AvdtpSuspend:
                a.WindowsStreaming = false;
                if (link.A2dpHeld)
                {
                    AnswerWindowsLocked(link, a, label, signal);
                    return true;
                }
                a.Streaming = false;
                break;
            case AvdtpClose:
                a.WindowsStreaming = false;
                a.Streaming = false;
                break;
        }
        return false;
    }

    private void NoteWindowsSignalingLocked(Link link, ReadOnlySpan<byte> sig)
    {
        for (int at = 0; at + 4 <= sig.Length;)
        {
            byte code = sig[at];
            byte id = sig[at + 1];
            int length = BinaryPrimitives.ReadUInt16LittleEndian(sig[(at + 2)..]);
            ReadOnlySpan<byte> d = sig.Slice(at + 4, Math.Min(length, sig.Length - at - 4));
            if (code == 0x02 && d.Length >= 4 && BinaryPrimitives.ReadUInt16LittleEndian(d) == AvdtpPsm)
            {
                link.AvdtpRequests[id] = BinaryPrimitives.ReadUInt16LittleEndian(d[2..]);
            }
            else if (code == 0x03 && d.Length >= 8 && BinaryPrimitives.ReadUInt16LittleEndian(d[4..]) == 0
                && link.AvdtpIncoming.Remove(BinaryPrimitives.ReadUInt16LittleEndian(d[2..])))
            {
                AddAvdtpChannel(link, BinaryPrimitives.ReadUInt16LittleEndian(d), BinaryPrimitives.ReadUInt16LittleEndian(d[2..]));
            }
            at += 4 + length;
        }
    }

    private void NoteInboundSignalingLocked(Link link, ReadOnlySpan<byte> sig)
    {
        for (int at = 0; at + 8 <= sig.Length;)
        {
            byte code = sig[at];
            byte id = sig[at + 1];
            int length = BinaryPrimitives.ReadUInt16LittleEndian(sig[(at + 2)..]);
            ReadOnlySpan<byte> d = sig.Slice(at + 4, Math.Min(length, sig.Length - at - 4));
            at += 4 + length;
            if (d.Length < 4)
            {
                continue;
            }
            if (code == 0x03 && d.Length >= 6 && link.AvdtpRequests.TryGetValue(id, out ushort local))
            {
                ushort result = BinaryPrimitives.ReadUInt16LittleEndian(d[4..]);
                if (result != 1)
                {
                    link.AvdtpRequests.Remove(id);
                }
                if (result == 0)
                {
                    AddAvdtpChannel(link, local, BinaryPrimitives.ReadUInt16LittleEndian(d));
                }
            }
            else if (code == 0x02 && BinaryPrimitives.ReadUInt16LittleEndian(d) == AvdtpPsm)
            {
                link.AvdtpIncoming.Add(BinaryPrimitives.ReadUInt16LittleEndian(d[2..]));
            }
            else
            {
                NoteInboundRfcommLocked(link, code, id, d);
            }
        }
    }

    private void AddAvdtpChannel(Link link, ushort local, ushort remote)
    {
        if (link.Avdtp is not { } a || a.MediaRemote != 0)
        {
            link.Avdtp = new AvdtpState { SignalLocal = local, SignalRemote = remote };
            if (link.HeldForOther)
            {
                link.HeldForOther = false;
                link.A2dpHeld = link.Voice is not null;
            }
            EndA2dpRestartLocked(link);
            Log.Info("a2dp", $"{link.Address:X12}: AVDTP signaling 0x{local:X4}/0x{remote:X4}");
            return;
        }
        a.MediaRemote = remote;
        Log.Info("a2dp", $"{link.Address:X12}: AVDTP media 0x{local:X4}/0x{remote:X4}");
    }

    private static bool IsOwnAvdtpAnswer(Link link, ushort cid, ReadOnlySpan<byte> l2data) =>
        link.Avdtp is { OwnLabel: >= 0 } a && cid == a.SignalLocal && l2data.Length >= 2
        && l2data[0] >> 4 == a.OwnLabel && (l2data[0] & 0x03) is 0x02 or 0x03;

    private void OnOwnAvdtpAnswerLocked(Link link, ReadOnlySpan<byte> l2data)
    {
        AvdtpState a = link.Avdtp!;
        a.OwnLabel = -1;
        bool accepted = (l2data[0] & 0x03) == 0x02;
        byte signal = (byte)(l2data[1] & 0x3F);
        Log.Info("a2dp", $"{link.Address:X12}: our AVDTP {(signal == AvdtpSuspend ? "SUSPEND" : "START")} {(accepted ? "accepted" : $"rejected, error 0x{(l2data.Length > 2 ? l2data[2] : 0):X2}")}");
        if (signal == AvdtpSuspend)
        {
            bool stopped = accepted || (AppleIdentity && l2data.Length > 3 && l2data[3] == 0x31);
            a.Streaming = !stopped;
            bool idle = a.IdleSuspend;
            a.IdleSuspend = false;
            ContinueVoiceAfterSuspendLocked(link);
            if (accepted && !idle && !link.A2dpHeld && a.WindowsStreaming)
            {
                SendOwnAvdtpLocked(link, a, AvdtpStart);
            }
            EndA2dpRestartLocked(link);
        }
        else if (accepted)
        {
            a.Streaming = true;
        }
    }

    private bool HoldA2dpLocked(Link link)
    {
        link.A2dpHeld = true;
        if (link.Avdtp is not { Streaming: true, Seid: > 0 } a)
        {
            return false;
        }
        SendOwnAvdtpLocked(link, a, AvdtpSuspend);
        return true;
    }

    private void ReleaseA2dpLocked(Link link)
    {
        if (!link.A2dpHeld || link.HeldForOther)
        {
            return;
        }
        link.A2dpHeld = false;
        if (link.Avdtp is { } a && a.WindowsStreaming && !a.Streaming && a.Seid > 0)
        {
            SendOwnAvdtpLocked(link, a, AvdtpStart);
        }
    }

    private void SendOwnAvdtpLocked(Link link, AvdtpState a, byte signal)
    {
        a.OwnLabel = (a.LastWindowsLabel + 8) & 0x0F;
        int sent = ++a.OwnSent;
        Log.Info("a2dp", $"{link.Address:X12}: our AVDTP {(signal == AvdtpSuspend ? "SUSPEND" : "START")} for SEID {a.Seid}");
        SendL2capLocked(link, a.SignalRemote, [(byte)(a.OwnLabel << 4), signal, (byte)(a.Seid << 2)]);
        _ = OwnAvdtpTimeoutAsync(link, a, signal, sent);
    }

    private async Task OwnAvdtpTimeoutAsync(Link link, AvdtpState a, byte signal, int sent)
    {
        await Task.Delay(AvdtpAnswerTimeout).ConfigureAwait(false);
        lock (_gate)
        {
            if (link.Avdtp != a || a.OwnLabel < 0 || a.OwnSent != sent
                || !_links.TryGetValue(link.Handle, out Link? current) || current != link)
            {
                return;
            }
            Log.Warn("a2dp", $"{link.Address:X12}: no answer to our AVDTP {(signal == AvdtpSuspend ? "SUSPEND" : "START")}");
            a.OwnLabel = -1;
            if (signal == AvdtpSuspend)
            {
                a.Streaming = false;
                a.IdleSuspend = false;
                ContinueVoiceAfterSuspendLocked(link);
                EndA2dpRestartLocked(link);
            }
        }
    }

    private void RestartA2dpAfterMicLocked(Link link)
    {
        if (link.A2dpHeld || link.CallAudio || link.Voice is not null
            || link.Avdtp is not { Streaming: true, WindowsStreaming: true, Seid: > 0, OwnLabel: < 0 })
        {
            return;
        }
        Log.Info("a2dp", $"{link.Address:X12}: the mic stopped: restarting the stream");
        link.A2dpRestart = true;
        HoldA2dpLocked(link);
    }

    private void EndA2dpRestartLocked(Link link)
    {
        if (link.A2dpRestart)
        {
            link.A2dpRestart = false;
            ReleaseA2dpLocked(link);
        }
    }

    private void AnswerWindowsLocked(Link link, AvdtpState a, byte label, byte signal)
    {
        Log.Info("a2dp", $"{link.Address:X12}: Windows' AVDTP {(signal == AvdtpStart ? "START" : "SUSPEND")} answered here (stream held for the voice link)");
        var frame = new byte[4 + 4 + 2];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)(link.Handle | (0b10 << 12)));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), 4 + 2);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6), a.SignalLocal);
        frame[8] = (byte)((label << 4) | 0x02);
        frame[9] = signal;
        _aclOut.Add(frame);
        _aclOut.End();
    }

    private void CompleteDroppedLocked(int handle)
    {
        if (!_links.TryGetValue(handle, out Link? link) || !Counted(link))
        {
            return;
        }
        byte[] e = [0x13, 5, 1, (byte)handle, (byte)(handle >> 8), 1, 0];
        _eventsOut.Add(e);
        _eventsOut.End();
    }

    internal sealed class AvdtpState
    {
        public ushort SignalLocal;
        public ushort SignalRemote;
        public ushort MediaRemote;
        public byte Seid;
        public bool Streaming;
        public bool WindowsStreaming;
        public int LastWindowsLabel;
        public int MediaPackets;
        public long HealNotBefore;
        public bool IdleSuspend;
        public int OwnLabel = -1;
        public int OwnSent;
    }
}
