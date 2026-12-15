using System.Buffers.Binary;

namespace WPods.Service;

internal sealed record VoiceLinkInfo(int Handle, int TxLength, bool Transparent);

internal readonly record struct VoiceAttempt(int Codec, uint Bandwidth, ushort MaxLatency, ushort VoiceSetting, byte Retransmission, ushort PacketTypes);

internal enum VoiceStep
{
    Selecting,
    Setting,
    Checking,
    Up,
    Stopping,
}

internal sealed class VoiceLink(AapChannel owner, List<VoiceAttempt> attempts)
{
    public AapChannel Owner { get; } = owner;
    public List<VoiceAttempt> Attempts { get; } = attempts;
    public int Index;
    public VoiceStep Step;
    public int Handle = -1;
    public int Slots;
    public int RxLength;
    public int TxLength;
    public int Generation;
    public bool StopWanted;
    public bool Retrying;
    public bool WaitingForA2dp;

    public VoiceAttempt Current => Attempts[Index];
}

internal sealed partial class HciProxy
{
    private static readonly VoiceAttempt[] VoiceAttempts =
    [
        new(127, 0x1F40, 0xFFFF, 0x0003, 0xFF, 0x003F),
        new(256, 0x1F40, 0xFFFF, 0x0003, 0xFF, 0x003F),
        new(2, 0x1F40, 0x000D, 0x0003, 0x02, 0x0380),
        new(2, 0x1F40, 0x0008, 0x0003, 0x02, 0x03C8),
        new(1, 0x1F40, 0x000C, 0x0060, 0x02, 0x0380),
        new(1, 0x1F40, 0x000A, 0x0060, 0x01, 0x03C8),
        new(1, 0x1F40, 0xFFFF, 0x0060, 0xFF, 0x003F),
    ];
    private static readonly TimeSpan CodecAnswerTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FirstVoiceDataTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan[] GatewayRechecks = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6)];

    private Action<byte[]>? _sendCommand;
    private int _ownOpcode;
    private Link? _voiceLink;

    public Func<ulong, bool> HdVoiceOn { get; set; } = static _ => false;

    public event Action<VoiceLinkInfo?>? VoiceLinkChanged;

    public bool OwnCommandPending => Volatile.Read(ref _ownOpcode) != 0;

    public void SetCommandSender(Action<byte[]>? send)
    {
        lock (_gate)
        {
            _sendCommand = send;
            Volatile.Write(ref _ownOpcode, 0);
        }
    }

    public void OwnCommandSent(ushort opcode) => Volatile.Write(ref _ownOpcode, opcode);

    public void HdVoiceChanged(ulong address)
    {
        lock (_gate)
        {
            if (FindLinkLocked(address) is { } link)
            {
                link.GatewayRetries = 0;
                link.GatewayNotBefore = 0;
            }
            CheckGatewayLocked(address);
        }
        foreach (TimeSpan delay in GatewayRechecks)
        {
            _ = RecheckGatewayAsync(address, delay);
        }
    }

    public void OnVoiceMessage(AapChannel ch, ReadOnlySpan<byte> message)
    {
        switch (message[0])
        {
            case Protocol.VoiceControl when message.Length >= 2:
                lock (_gate)
                {
                    if (message[1] != 0)
                    {
                        StartVoiceLocked(ch);
                    }
                    else if (ch.Link.Voice is { } v && v.Owner == ch)
                    {
                        StopVoiceLocked(ch.Link, "the app stopped it");
                    }
                    else
                    {
                        ch.Link.VoiceWanted = null;
                    }
                }
                break;
            case Protocol.VoiceDownlink:
                ch.AddDownlink(message[1..]);
                break;
            case Protocol.VoiceSilence:
                ch.SetSilence(message[1..]);
                break;
        }
    }

    public void OnVoiceIn(int handle, ReadOnlySpan<byte> payload)
    {
        lock (_gate)
        {
            if (_voiceLink?.Voice is not { } v || v.Handle != handle || payload.Length == 0)
            {
                return;
            }
            if (v.Step == VoiceStep.Checking)
            {
                v.Step = VoiceStep.Up;
                v.Generation++;
                Log.Info("hfp", $"{_voiceLink.Address:X12}: voice link up, codec {v.Current.Codec}, every {v.Slots} slots, {v.RxLength}/{v.TxLength} bytes");
                v.Owner.SendVoiceState(1, v.Current.Codec, v.Slots, v.RxLength, v.TxLength);
            }
            if (v.Step == VoiceStep.Up)
            {
                v.Owner.SendVoiceData(payload);
            }
        }
    }

    public byte[] TakeVoiceOut(int length)
    {
        AapChannel? owner;
        lock (_gate)
        {
            owner = _voiceLink?.Voice?.Owner;
        }
        return owner?.TakeDownlink(length) ?? new byte[length];
    }

    private static readonly TimeSpan[] GatewayRetryDelays =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(30)];
    private static readonly TimeSpan GatewayRecheckDelay = TimeSpan.FromSeconds(1);

    private void DeclineEndedLocked(Link link, HandsFreeDecline decline)
    {
        link.Decline = null;
        if (!GatewayWanted(link.Address))
        {
            return;
        }
        if (decline.Gateway is null)
        {
            _ = RecheckGatewayAsync(link.Address, GatewayRecheckDelay);
            return;
        }
        if (link.GatewayRetries >= GatewayRetryDelays.Length)
        {
            Log.Warn("hfp", $"{link.Address:X12}: HD voice: Hands-Free not set up after {GatewayRetryDelays.Length} tries");
            return;
        }
        TimeSpan delay = GatewayRetryDelays[link.GatewayRetries++];
        HoldGatewayLocked(link, delay);
        _ = RecheckGatewayAsync(link.Address, delay);
    }

    private static void HoldGatewayLocked(Link link, TimeSpan delay) =>
        link.GatewayNotBefore = Math.Max(link.GatewayNotBefore, Environment.TickCount64 + (long)delay.TotalMilliseconds);

    private void NoteWindowsRfcommLocked(Link link, ReadOnlySpan<byte> sig)
    {
        for (int at = 0; at + 4 <= sig.Length;)
        {
            byte code = sig[at];
            byte id = sig[at + 1];
            int length = BinaryPrimitives.ReadUInt16LittleEndian(sig[(at + 2)..]);
            ReadOnlySpan<byte> d = sig.Slice(at + 4, Math.Min(length, sig.Length - at - 4));
            switch (code)
            {
                case 0x02 when d.Length >= 4:
                    {
                        ushort cid = BinaryPrimitives.ReadUInt16LittleEndian(d[2..]);
                        foreach ((ushort remote, ushort local) in link.RfcommAnswered)
                        {
                            if (local == cid)
                            {
                                link.RfcommAnswered.Remove(remote);
                                break;
                            }
                        }
                        if (BinaryPrimitives.ReadUInt16LittleEndian(d) == RfcommPsm)
                        {
                            link.RfcommRequests[id] = cid;
                        }
                        else
                        {
                            link.RfcommRequests.Remove(id);
                        }
                        break;
                    }
                case 0x03 when d.Length >= 6 && BinaryPrimitives.ReadUInt16LittleEndian(d[4..]) != 1
                    && link.RfcommIncoming.Remove(BinaryPrimitives.ReadUInt16LittleEndian(d[2..])):
                    if (BinaryPrimitives.ReadUInt16LittleEndian(d[4..]) == 0)
                    {
                        AddWindowsRfcommLocked(link, BinaryPrimitives.ReadUInt16LittleEndian(d));
                    }
                    break;
                case 0x04 when d.Length >= 2 && link.RfcommAnswered.Remove(BinaryPrimitives.ReadUInt16LittleEndian(d), out ushort windows):
                    AddWindowsRfcommLocked(link, windows);
                    break;
                case 0x06 when d.Length >= 4:
                    RemoveWindowsRfcommLocked(link, BinaryPrimitives.ReadUInt16LittleEndian(d[2..]));
                    break;
                case 0x07 when d.Length >= 2:
                    RemoveWindowsRfcommLocked(link, BinaryPrimitives.ReadUInt16LittleEndian(d));
                    break;
            }
            at += 4 + length;
        }
    }

    private void NoteInboundRfcommLocked(Link link, byte code, byte id, ReadOnlySpan<byte> d)
    {
        switch (code)
        {
            case 0x03 when BinaryPrimitives.ReadUInt16LittleEndian(d) is var remote and not 0 && link.RfcommRequests.Remove(id, out ushort windows):
                link.RfcommAnswered[remote] = windows;
                break;
            case 0x02 when BinaryPrimitives.ReadUInt16LittleEndian(d) == RfcommPsm:
                link.RfcommIncoming.Add(BinaryPrimitives.ReadUInt16LittleEndian(d[2..]));
                break;
            case 0x06:
                RemoveWindowsRfcommLocked(link, BinaryPrimitives.ReadUInt16LittleEndian(d));
                break;
        }
    }

    private static void AddWindowsRfcommLocked(Link link, ushort cid)
    {
        link.WindowsRfcomm.Add(cid);
        Log.Info("hfp", $"{link.Address:X12}: Windows' RFCOMM channel 0x{cid:X4} open");
    }

    private void RemoveWindowsRfcommLocked(Link link, ushort cid)
    {
        if (!link.WindowsRfcomm.Remove(cid))
        {
            return;
        }
        Log.Info("hfp", $"{link.Address:X12}: Windows' RFCOMM channel 0x{cid:X4} closing");
        if (link.WindowsRfcomm.Count == 0 && GatewayWanted(link.Address))
        {
            HoldGatewayLocked(link, GatewayRecheckDelay);
            _ = RecheckGatewayAsync(link.Address, GatewayRecheckDelay);
        }
    }

    private async Task RecheckGatewayAsync(ulong address, TimeSpan delay)
    {
        await Task.Delay(delay).ConfigureAwait(false);
        lock (_gate)
        {
            CheckGatewayLocked(address);
        }
    }

    private void CheckGatewayLocked(ulong address)
    {
        if (FindLinkLocked(address) is not { AapDevice: true } link)
        {
            return;
        }
        bool wanted = GatewayWanted(address) && BluetoothRegistry.HandsFreeEnabled(_localAddress, address) == false;
        if (!wanted && link.Decline is { Gateway: not null } running)
        {
            Log.Info("hfp", $"{address:X12}: HD voice off: ending our Hands-Free session");
            StopVoiceLocked(link, "HD voice off");
            CloseDeclineLocked(link, running);
            return;
        }
        if (!wanted || link.Decline is not null || !link.Encrypted)
        {
            return;
        }
        if (link.WindowsRfcomm.Count > 0)
        {
            Log.Info("hfp", $"{address:X12}: HD voice: waiting for Windows' Hands-Free to close");
            return;
        }
        if (Environment.TickCount64 < link.GatewayNotBefore - 50)
        {
            return;
        }
        (_, byte channel) = BluetoothRegistry.ReadServices(address);
        if (channel == 0)
        {
            Log.Info("hfp", $"{address:X12}: HD voice: no cached Hands-Free channel");
            return;
        }
        var decline = new HandsFreeDecline(NextCidLocked(), channel) { Gateway = new HandsFreeAg() };
        link.Decline = decline;
        Log.Info("hfp", $"{address:X12}: HD voice: running Hands-Free on RFCOMM channel {channel}");
        ConnectDeclineLocked(link, decline);
    }

    private void OnGatewayDataLocked(Link link, HandsFreeDecline hf, HandsFreeAg ag, ReadOnlySpan<byte> info)
    {
        hf.Received++;
        foreach ((byte[] reply, AgEvent e, string command) in ag.Feed(info))
        {
            Log.Info("hfp", $"{link.Address:X12}: AT in: {command}");
            SendGatewayLocked(link, hf, reply);
            switch (e)
            {
                case AgEvent.Connected:
                    Log.Info("hfp", $"{link.Address:X12}: Hands-Free connected, codecs {string.Join(",", ag.Codecs)}");
                    if (link.VoiceWanted is { } waiting)
                    {
                        link.VoiceWanted = null;
                        StartVoiceLocked(waiting);
                    }
                    break;
                case AgEvent.CodecConfirmed when link.Voice is { Step: VoiceStep.Selecting } v && v.Current.Codec == ag.Codec:
                    SetupVoiceLocked(link, v);
                    break;
                case AgEvent.CodecRefused when link.Voice is { Step: VoiceStep.Selecting } v:
                    Log.Info("hfp", $"{link.Address:X12}: codec {v.Current.Codec} refused");
                    NextAttemptLocked(link, v, sameCodec: false);
                    break;
            }
        }
    }

    private void SendGatewayLocked(Link link, HandsFreeDecline hf, byte[] text)
    {
        for (int at = 0; at < text.Length; at += Rfcomm.MaxFrame)
        {
            ReadOnlySpan<byte> part = text.AsSpan(at, Math.Min(Rfcomm.MaxFrame, text.Length - at));
            byte credits = (byte)Math.Min(hf.Received, 255);
            hf.Received -= credits;
            if (--hf.RemoteCredits < 0)
            {
                Log.Warn("hfp", $"{link.Address:X12}: no RFCOMM credits left from the AirPods, sending anyway");
            }
            SendL2capLocked(link, hf.RemoteCid, credits > 0 ? Rfcomm.DataWithCredits(hf.Dlci, credits, part) : Rfcomm.Data(hf.Dlci, part));
        }
    }

    private void StartVoiceLocked(AapChannel ch)
    {
        Link link = ch.Link;
        if (link.Voice is { } running)
        {
            running.StopWanted = false;
            return;
        }
        if (link.Decline is not { Gateway: { } ag } || !ag.Connected)
        {
            link.VoiceWanted = ch;
            Log.Info("hfp", $"{link.Address:X12}: voice link wanted, Hands-Free not connected yet");
            return;
        }
        if (_voiceLink is not null || _scoLinks.Count > 0)
        {
            Log.Warn("hfp", $"{link.Address:X12}: voice link not started: another call audio link is up");
            ch.SendVoiceState(2, 0, 0, 0, 0);
            return;
        }
        var attempts = new List<VoiceAttempt>();
        foreach (VoiceAttempt a in VoiceAttempts)
        {
            if (a.Codec == 1 || ag.Codecs.Contains(a.Codec))
            {
                attempts.Add(a);
            }
        }
        var v = new VoiceLink(ch, attempts);
        link.Voice = v;
        _voiceLink = link;
        Log.Info("hfp", $"{link.Address:X12}: starting the voice link, trying codecs {string.Join(",", attempts.Select(a => a.Codec).Distinct())}");
        if (HoldA2dpLocked(link))
        {
            v.WaitingForA2dp = true;
            return;
        }
        TryAttemptLocked(link, v);
    }

    private void ContinueVoiceAfterSuspendLocked(Link link)
    {
        if (link.Voice is { WaitingForA2dp: true } v)
        {
            v.WaitingForA2dp = false;
            TryAttemptLocked(link, v);
        }
    }

    private void TryAttemptLocked(Link link, VoiceLink v)
    {
        if (v.StopWanted)
        {
            EndVoiceLocked(link, v, 0, "stopped");
            return;
        }
        if (v.Index >= v.Attempts.Count)
        {
            EndVoiceLocked(link, v, 2, "no codec worked");
            return;
        }
        HandsFreeDecline? hf = link.Decline;
        if (hf?.Gateway is not { } ag || hf.Step != DeclineStep.Open)
        {
            EndVoiceLocked(link, v, 2, "Hands-Free closed");
            return;
        }
        VoiceAttempt a = v.Current;
        if (ag.Codec == a.Codec && v.Index > 0 && v.Attempts[v.Index - 1].Codec == a.Codec)
        {
            SetupVoiceLocked(link, v);
            return;
        }
        v.Step = VoiceStep.Selecting;
        int generation = ++v.Generation;
        Log.Info("hfp", $"{link.Address:X12}: selecting codec {a.Codec}");
        SendGatewayLocked(link, hf, ag.SelectCodec(a.Codec));
        _ = VoiceTimeoutAsync(link, v, generation, CodecAnswerTimeout, "no codec answer");
    }

    private void SetupVoiceLocked(Link link, VoiceLink v)
    {
        VoiceAttempt a = v.Current;
        v.Step = VoiceStep.Setting;
        v.Generation++;
        var command = new byte[3 + 17];
        BinaryPrimitives.WriteUInt16LittleEndian(command, 0x0428);
        command[2] = 17;
        Span<byte> p = command.AsSpan(3);
        BinaryPrimitives.WriteUInt16LittleEndian(p, (ushort)link.Handle);
        BinaryPrimitives.WriteUInt32LittleEndian(p[2..], a.Bandwidth);
        BinaryPrimitives.WriteUInt32LittleEndian(p[6..], a.Bandwidth);
        BinaryPrimitives.WriteUInt16LittleEndian(p[10..], a.MaxLatency);
        BinaryPrimitives.WriteUInt16LittleEndian(p[12..], a.VoiceSetting);
        p[14] = a.Retransmission;
        BinaryPrimitives.WriteUInt16LittleEndian(p[15..], a.PacketTypes);
        Log.Info("hfp", $"{link.Address:X12}: voice link setup, codec {a.Codec}: {Convert.ToHexString(p)}");
        SendOwnCommandLocked(command);
    }

    private void SendOwnCommandLocked(byte[] command) => _sendCommand?.Invoke(command);

    private void NextAttemptLocked(Link link, VoiceLink v, bool sameCodec)
    {
        int codec = v.Current.Codec;
        v.Index++;
        if (!sameCodec)
        {
            while (v.Index < v.Attempts.Count && v.Attempts[v.Index].Codec == codec)
            {
                v.Index++;
            }
        }
        TryAttemptLocked(link, v);
    }

    private async Task VoiceTimeoutAsync(Link link, VoiceLink v, int generation, TimeSpan delay, string why)
    {
        await Task.Delay(delay).ConfigureAwait(false);
        lock (_gate)
        {
            if (link.Voice != v || v.Generation != generation)
            {
                return;
            }
            Log.Info("hfp", $"{link.Address:X12}: codec {v.Current.Codec}: {why}");
            if (v.Step == VoiceStep.Checking)
            {
                v.Retrying = true;
                DisconnectVoiceLocked(v);
                return;
            }
            NextAttemptLocked(link, v, sameCodec: false);
        }
    }

    private void DisconnectVoiceLocked(VoiceLink v)
    {
        v.Step = VoiceStep.Stopping;
        v.Generation++;
        var command = new byte[3 + 3];
        BinaryPrimitives.WriteUInt16LittleEndian(command, 0x0406);
        command[2] = 3;
        BinaryPrimitives.WriteUInt16LittleEndian(command.AsSpan(3), (ushort)v.Handle);
        command[5] = 0x13;
        SendOwnCommandLocked(command);
    }

    private void StopVoiceLocked(Link link, string why)
    {
        link.VoiceWanted = null;
        if (link.Voice is not { } v)
        {
            return;
        }
        Log.Info("hfp", $"{link.Address:X12}: stopping the voice link ({why})");
        switch (v.Step)
        {
            case VoiceStep.Checking or VoiceStep.Up:
                v.Retrying = false;
                DisconnectVoiceLocked(v);
                break;
            case VoiceStep.Setting:
                v.StopWanted = true;
                break;
            case VoiceStep.Stopping:
                v.Retrying = false;
                break;
            case VoiceStep.Selecting:
                EndVoiceLocked(link, v, 0, why);
                break;
        }
    }

    private void EndVoiceLocked(Link link, VoiceLink v, byte state, string why)
    {
        if (link.Voice != v)
        {
            return;
        }
        link.Voice = null;
        if (_voiceLink == link)
        {
            _voiceLink = null;
        }
        if (_links.TryGetValue(link.Handle, out Link? current) && current == link)
        {
            ReleaseA2dpLocked(link);
        }
        else
        {
            link.A2dpHeld = false;
        }
        Log.Info("hfp", $"{link.Address:X12}: voice link {(state == 2 ? "failed" : "down")} ({why})");
        v.Owner.SendVoiceState(state, v.Index < v.Attempts.Count ? v.Current.Codec : 0, 0, 0, 0);
    }

    private byte[]? OnVoiceEventLocked(byte[] e)
    {
        int answered = e[0] == 0x0F && e.Length >= 6 ? BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(4))
            : e[0] == 0x0E && e.Length >= 6 ? BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(3)) : -1;
        int own = Volatile.Read(ref _ownOpcode);
        if (own != 0 && answered == own)
        {
            Volatile.Write(ref _ownOpcode, 0);
            OnOwnStatusLocked(own, e[0] == 0x0F ? e[2] : e[5]);
            return null;
        }
        if (_voiceLink is not { Voice: { } voice } owner)
        {
            return e;
        }
        if (e[0] == 0x2C && e.Length >= 19 && voice.Step == VoiceStep.Setting && ReadAddress(e.AsSpan(5)) == owner.Address)
        {
            if (e[2] != 0)
            {
                Log.Info("hfp", $"{owner.Address:X12}: codec {voice.Current.Codec}: setup failed, status 0x{e[2]:X2}");
                NextAttemptLocked(owner, voice, sameCodec: true);
                return null;
            }
            voice.Handle = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(3)) & 0x0FFF;
            voice.Slots = e[12];
            voice.RxLength = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(14));
            voice.TxLength = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(16));
            voice.Step = VoiceStep.Checking;
            int generation = ++voice.Generation;
            Log.Info("hfp", $"{owner.Address:X12}: codec {voice.Current.Codec}: eSCO 0x{voice.Handle:X3}, every {voice.Slots} slots, {voice.RxLength}/{voice.TxLength} bytes, air mode {e[18]}");
            VoiceLinkChanged?.Invoke(new VoiceLinkInfo(voice.Handle, voice.TxLength, voice.Current.VoiceSetting == 0x0003));
            if (voice.StopWanted)
            {
                DisconnectVoiceLocked(voice);
            }
            else
            {
                _ = VoiceTimeoutAsync(owner, voice, generation, FirstVoiceDataTimeout, "no voice data");
            }
            return null;
        }
        if (e[0] == 0x05 && e.Length >= 6 && e[2] == 0 && (BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(3)) & 0x0FFF) == voice.Handle)
        {
            VoiceLinkChanged?.Invoke(null);
            voice.Handle = -1;
            if (voice.Retrying && !voice.StopWanted)
            {
                voice.Retrying = false;
                NextAttemptLocked(owner, voice, sameCodec: true);
            }
            else
            {
                EndVoiceLocked(owner, voice, 0, $"link closed, reason 0x{e[5]:X2}");
            }
            return null;
        }
        return e;
    }

    public void OwnCommandFailed(ushort opcode)
    {
        lock (_gate)
        {
            Volatile.Write(ref _ownOpcode, 0);
            OnOwnStatusLocked(opcode, 0x1F);
        }
    }

    private void OnOwnStatusLocked(int opcode, byte status)
    {
        if (_voiceLink is not { Voice: { } v } link || status == 0)
        {
            return;
        }
        if (opcode == 0x0428 && v.Step == VoiceStep.Setting)
        {
            Log.Info("hfp", $"{link.Address:X12}: codec {v.Current.Codec}: setup refused at once, status 0x{status:X2}");
            NextAttemptLocked(link, v, sameCodec: true);
        }
        else if (opcode == 0x0406 && v.Step == VoiceStep.Stopping)
        {
            VoiceLinkChanged?.Invoke(null);
            EndVoiceLocked(link, v, 0, $"disconnect refused, status 0x{status:X2}");
        }
    }

    private void EndVoiceOnLinkLossLocked(Link link)
    {
        link.VoiceWanted = null;
        if (link.Voice is { } v)
        {
            if (v.Handle >= 0)
            {
                VoiceLinkChanged?.Invoke(null);
            }
            EndVoiceLocked(link, v, 0, "ACL link lost");
        }
    }
}
