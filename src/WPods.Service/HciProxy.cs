using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace WPods.Service;

internal sealed partial class HciProxy
{
    private const ushort AapPsm = 0x1001;
    private const ushort FirstCid = 0x7F40;
    private const ushort OurMtu = Protocol.MaxAapPacket;
    private const int MaxOursOutstanding = 1;
    private const int StalledBuffersMs = 500;

    private static readonly Lock RepeatsLock = new();
    private static readonly Dictionary<string, int> Repeats = [];
    private static long _repeatsSince = Environment.TickCount64;
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);
    private const ushort RfcommPsm = 0x0003;
    private static readonly TimeSpan DeclineTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SilentTimeout = TimeSpan.FromSeconds(1);
    private static readonly byte[] AtError = "\r\nERROR\r\n"u8.ToArray();

    private readonly object _gate = new();
    private readonly Dictionary<int, Link> _links = [];
    private Action<Urb>? _send;
    private int _aclBuffers;
    private int _aclMaxLength = 1021;
    private bool _leShared;
    private int _outstanding;
    private ushort _nextCid = FirstCid;

    private readonly byte[] _event = new byte[257];
    private int _eventHave;
    private readonly ByteQueue _eventsOut = new();
    // Long enough for a whole request for the Hands-Free record.
    private readonly byte[] _aclHead = new byte[26];
    private int _aclHeadHave;
    private Route _aclRoute;
    private int _aclRemaining;
    private int _aclHandle;
    private byte[] _aclOurs = [];
    private int _aclOursHave;
    private readonly ByteQueue _aclOut = new();
    private bool _aclFramed;
    private long _commandSentAt;
    private byte[]? _localVersion;
    private ulong _localAddress;

    public event Action<string>? ControllerTrouble;

    private readonly Dictionary<int, ulong> _scoLinks = [];

    private const long MicSettleMs = 500;
    private const long MicStopRetryMs = 300;
    private const long MaxCallAudioHoldMs = 2000;
    private static readonly byte[] StopMicrophone = [0x04, 0x00, 0x04, 0x00, 0x58, 0x00, 0x00, 0x00, 0x02, 0x00, 0x03, 0x01];
    private Link? _heldCallAudio;
    private long _heldSince;

    public event Action? CallAudioEnded;

    public event Action? CallAudioStarted;

    public event Action<ulong>? AclChanged;

    public bool AclUp(ulong address)
    {
        lock (_gate)
        {
            return FindLinkLocked(address) is not null;
        }
    }

    public bool CallAudioActive
    {
        get
        {
            lock (_gate)
            {
                return _scoLinks.Count > 0;
            }
        }
    }

    public ushort? Manufacturer
    {
        get
        {
            lock (_gate)
            {
                return _localVersion is { } v ? BinaryPrimitives.ReadUInt16LittleEndian(v.AsSpan(4)) : null;
            }
        }
    }

    public long UnansweredMs
    {
        get
        {
            long sent = Volatile.Read(ref _commandSentAt);
            return sent == 0 ? 0 : Environment.TickCount64 - sent;
        }
    }

    public void SetSender(Action<Urb>? send)
    {
        lock (_gate)
        {
            _send = send;
            _localVersion = null;
            ResetLocked(send is null ? "radio detached" : "radio attached", dropQueued: true);
        }
        Volatile.Write(ref _commandSentAt, 0);
    }

    private const uint AirPodsPollLatencyUs = 3750;

    public void RewriteCommand(Span<byte> command)
    {
        if (command.Length < 3 + 20 || BinaryPrimitives.ReadUInt16LittleEndian(command) != 0x0807)
        {
            return;
        }
        lock (_gate)
        {
            int handle = BinaryPrimitives.ReadUInt16LittleEndian(command[3..]) & 0x0FFF;
            if (!_links.TryGetValue(handle, out Link? link) || !link.AapDevice)
            {
                return;
            }
            uint asked = BinaryPrimitives.ReadUInt32LittleEndian(command[15..]);
            BinaryPrimitives.WriteUInt32LittleEndian(command[15..], AirPodsPollLatencyUs);
            Log.Info("hci", $"{link.Address:X12}: QoS_Setup latency {asked} -> {AirPodsPollLatencyUs} us");
        }
    }

    public bool OnCommand(ReadOnlySpan<byte> command)
    {
        if (command.Length < 3)
        {
            return false;
        }
        bool held = false;
        ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(command);
        if (opcode >> 10 != 0x3F)
        {
            Volatile.Write(ref _commandSentAt, Environment.TickCount64);
        }
        if (FirstOfKind($"command 0x{opcode:X4}"))
        {
            Log.Info("hci", $"command 0x{opcode:X4} {(CarriesKey(opcode) ? "(parameters not logged: they carry a key)" : Convert.ToHexString(command[3..Math.Min(command.Length, 35)]))}");
        }
        if (opcode is 0x0428 or 0x043D && command.Length >= 5)
        {
            lock (_gate)
            {
                if (_links.TryGetValue(BinaryPrimitives.ReadUInt16LittleEndian(command[3..]) & 0x0FFF, out Link? link))
                {
                    SetCallAudioLocked(link, true, "Windows sets up call audio");
                    held = HoldForMicLocked(link);
                }
            }
        }
        else if (opcode is 0x0429 or 0x043E && command.Length >= 9)
        {
            lock (_gate)
            {
                if (FindLinkLocked(ReadAddress(command[3..])) is { } link)
                {
                    SetCallAudioLocked(link, true, "Windows accepts call audio");
                }
            }
        }
        else if (opcode == 0x042A && command.Length >= 9)
        {
            lock (_gate)
            {
                ulong address = ReadAddress(command[3..]);
                if (FindLinkLocked(address) is { } link)
                {
                    SetCallAudioLocked(link, HasScoLocked(address), "Windows rejects call audio");
                }
            }
        }
        if (opcode == 0x0C03)
        {
            lock (_gate)
            {
                ResetLocked("HCI_Reset");
                _aclBuffers = 0;
            }
        }
        else if (opcode == 0x0C31 && command.Length >= 4 && (command[3] & 1) != 0)
        {
            Log.Warn("hci", "Windows enabled controller-to-host ACL flow control: AAP traffic may stall");
        }
        return held;
    }

    public void FeedEvents(ReadOnlySpan<byte> data, bool complete)
    {
        lock (_gate)
        {
            FeedEventsLocked(data);
            if (complete && _eventHave > 0)
            {
                Log.Warn("hci", $"incomplete event dropped ({_eventHave} bytes of 0x{_event[0]:X2})");
                _eventHave = 0;
            }
        }
    }

    private void FeedEventsLocked(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            int need = _eventHave < 2 ? 2 : 2 + _event[1];
            int n = Math.Min(need - _eventHave, data.Length);
            data[..n].CopyTo(_event.AsSpan(_eventHave));
            _eventHave += n;
            data = data[n..];
            if (_eventHave == 2 + _event[1])
            {
                if (OnEventLocked(_event[.._eventHave]) is { } keep)
                {
                    // One event per transfer: Windows drops a second one, and with it a send credit.
                    _eventsOut.Add(keep);
                    _eventsOut.End();
                }
                _eventHave = 0;
            }
        }
    }

    public void FeedAcl(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            if (!_aclFramed)
            {
                _aclOut.Add(data.ToArray());
                _aclOut.End();
                Volatile.Write(ref _commandSentAt, 0);
                return;
            }
            while (data.Length > 0)
            {
                if (_aclRoute == Route.Undecided)
                {
                    int need = AclHeaderNeeded();
                    if (_aclHeadHave < need)
                    {
                        int n = Math.Min(need - _aclHeadHave, data.Length);
                        data[..n].CopyTo(_aclHead.AsSpan(_aclHeadHave));
                        _aclHeadHave += n;
                        data = data[n..];
                        if (_aclHeadHave < AclHeaderNeeded())
                        {
                            continue;
                        }
                    }
                    DecideAclLocked();
                }
                else
                {
                    int n = Math.Min(_aclRemaining, data.Length);
                    if (_aclRoute == Route.Windows)
                    {
                        _aclOut.Add(data[..n].ToArray());
                    }
                    else
                    {
                        data[..n].CopyTo(_aclOurs.AsSpan(_aclOursHave));
                        _aclOursHave += n;
                    }
                    _aclRemaining -= n;
                    data = data[n..];
                }
                if (_aclRoute != Route.Undecided && _aclRemaining == 0)
                {
                    FinishAclLocked();
                }
            }
        }
    }

    public int Take(bool events, Span<byte> dest, out bool ended)
    {
        lock (_gate)
        {
            return (events ? _eventsOut : _aclOut).Take(dest, out ended);
        }
    }

    public void PutBack(bool events, byte[] data, bool ended)
    {
        lock (_gate)
        {
            (events ? _eventsOut : _aclOut).PutBack(data, ended);
        }
    }

    private int AclHeaderNeeded()
    {
        if (_aclHeadHave < 4)
        {
            return 4;
        }
        int total = 4 + BinaryPrimitives.ReadUInt16LittleEndian(_aclHead.AsSpan(2));
        int pb = (_aclHead[1] >> 4) & 3;
        return Math.Min(total, pb != 1 ? _aclHead.Length : 4);
    }

    private void DecideAclLocked()
    {
        ReadOnlySpan<byte> head = _aclHead.AsSpan(0, _aclHeadHave);
        int handle = BinaryPrimitives.ReadUInt16LittleEndian(head) & 0x0FFF;
        int pb = (head[1] >> 4) & 3;
        int total = 4 + BinaryPrimitives.ReadUInt16LittleEndian(head[2..]);
        bool ours = false;
        if (_links.TryGetValue(handle, out Link? link))
        {
            if (pb != 1)
            {
                link.InboundOurs = false;
                if (head.Length >= 8)
                {
                    ushort cid = BinaryPrimitives.ReadUInt16LittleEndian(head[6..]);
                    int declared = BinaryPrimitives.ReadUInt16LittleEndian(head[4..]);
                    ReadOnlySpan<byte> start = head[8..Math.Min(head.Length, 8 + declared)];
                    bool whole = start.Length == declared;
                    link.InboundOurs = (link.Aap is { } ch && cid == ch.LocalCid) || (link.Decline is { } decline && cid == decline.LocalCid)
                        || (cid == 0x0001 && SignalingIsOursLocked(link, head[8..]))
                        || (cid == 0x0001 && (link.Aap is not null || link.Decline is not null || link.Ids.Count > 0) && HasSeveralCommands(head))
                        || (whole && (IsOwnAvdtpAnswer(link, cid, start) || IsSuspendForOther(link, cid, start)));
                    if (cid == 0x0001 && !link.InboundOurs)
                    {
                        NoteInboundSignalingLocked(link, head[8..]);
                    }
                    if (AppleIdentity && (link.AapDevice || link.Aap is not null))
                    {
                        if (whole && HandsFreeRecord.AnswerTo(start) is { } record)
                        {
                            link.HandsFreeAnswer = record;
                        }
                        else if (link.HandsFreeAnswer is { } waiting && HandsFreeRecord.IsRequest(start) && start[1..3].SequenceEqual(waiting.AsSpan(1, 2)))
                        {
                            // Another question with the same number, from a new channel.
                            link.HandsFreeAnswer = null;
                        }
                    }
                    if (link.Avdtp is { } stream && cid == stream.SignalLocal)
                    {
                        LogAvdtp(link, "AirPods", start);
                    }
                    if (cid == 0x0001 && !link.InboundOurs && link.Ids.Count > 0 && head.Length >= 10)
                    {
                        Log.Info("aap", $"{link.Address:X12}: signaling 0x{head[8]:X2} id 0x{head[9]:X2} for Windows while ours wait ({link.Ids.Count})");
                    }
                }
            }
            ours = link.InboundOurs;
        }
        _aclHandle = handle;
        _aclRemaining = total - _aclHeadHave;
        if (ours)
        {
            _aclRoute = Route.Ours;
            _aclOurs = new byte[total];
            head.CopyTo(_aclOurs);
            _aclOursHave = head.Length;
        }
        else
        {
            _aclRoute = Route.Windows;
            _aclOut.Add(head.ToArray());
        }
        _aclHeadHave = 0;
    }

    private void FinishAclLocked()
    {
        if (_aclRoute == Route.Ours && _links.TryGetValue(_aclHandle, out Link? link))
        {
            ReadOnlySpan<byte> payload = _aclOurs.AsSpan(4, _aclOursHave - 4);
            if (((_aclOurs[1] >> 4) & 3) != 1)
            {
                StartPduLocked(link, payload);
            }
            else
            {
                ContinuePduLocked(link, payload);
            }
        }
        else if (_aclRoute == Route.Windows)
        {
            _aclOut.End();
        }
        _aclRoute = Route.Undecided;
        _aclOurs = [];
        _aclOursHave = 0;
    }

    private enum Route
    {
        Undecided,
        Windows,
        Ours,
    }

    private sealed class ByteQueue
    {
        private readonly Queue<byte[]> _chunks = new();
        private int _offset;

        public void Add(byte[] chunk)
        {
            if (chunk.Length > 0)
            {
                _chunks.Enqueue(chunk);
            }
        }

        public void End() => _chunks.Enqueue([]);

        public void Clear()
        {
            _chunks.Clear();
            _offset = 0;
        }

        public void PutBack(byte[] data, bool ended)
        {
            var rest = new List<byte[]>();
            while (_chunks.TryDequeue(out byte[]? c))
            {
                rest.Add(rest.Count == 0 && _offset > 0 ? c[_offset..] : c);
            }
            _offset = 0;
            _chunks.Enqueue(data);
            if (ended)
            {
                _chunks.Enqueue([]);
            }
            foreach (byte[] c in rest)
            {
                _chunks.Enqueue(c);
            }
        }

        public int Take(Span<byte> dest, out bool ended)
        {
            int n = 0;
            ended = false;
            while (n < dest.Length && _chunks.TryPeek(out byte[]? c))
            {
                if (c.Length == 0)
                {
                    _chunks.Dequeue();
                    if (n > 0)
                    {
                        ended = true;
                        break;
                    }
                    continue;
                }
                int k = Math.Min(c.Length - _offset, dest.Length - n);
                c.AsSpan(_offset, k).CopyTo(dest[n..]);
                n += k;
                _offset += k;
                if (_offset == c.Length)
                {
                    _chunks.Dequeue();
                    _offset = 0;
                }
            }
            return n;
        }
    }

    public bool ReserveOut(byte[] packets, Func<bool> cancelled)
    {
        lock (_gate)
        {
            long waitStart = 0;
            long stalledAt = 0;
            while (true)
            {
                if (cancelled())
                {
                    return false;
                }
                int needed = CountedLocked(packets);
                if (_aclBuffers == 0 || needed == 0 || _outstanding + needed <= _aclBuffers)
                {
                    break;
                }
                if (waitStart == 0)
                {
                    waitStart = Environment.TickCount64;
                }
                else if (waitStart > 0 && Environment.TickCount64 - waitStart > StalledBuffersMs)
                {
                    waitStart = -1;
                    stalledAt = Environment.TickCount64;
                    Log.Warn("hci", $"ACL OUT (Windows') waiting for controller buffers over {StalledBuffersMs} ms: {_outstanding} of {_aclBuffers} outstanding ({OwnersText()})");
                }
                Monitor.Wait(_gate, 100);
            }
            if (stalledAt != 0)
            {
                Log.Info("hci", $"controller buffers free again after {Environment.TickCount64 - stalledAt + StalledBuffersMs} ms");
            }
            RecordLocked(packets, ours: false);
            return true;
        }
    }

    public bool TryReserveOwn(byte[][] fragments)
    {
        lock (_gate)
        {
            int needed = 0;
            foreach (byte[] f in fragments)
            {
                needed += CountedLocked(f);
            }
            if (_aclBuffers != 0 && needed != 0
                && (_outstanding + needed > _aclBuffers || OursOutstandingLocked() + needed > Math.Max(MaxOursOutstanding, needed)))
            {
                return false;
            }
            foreach (byte[] f in fragments)
            {
                RecordLocked(f, ours: true);
            }
            return true;
        }
    }

    private void RecordLocked(byte[] packets, bool ours)
    {
        ForEachPacket(packets, (handle, pb, payload) =>
        {
            if (!_links.TryGetValue(handle, out Link? link))
            {
                return;
            }
            if (Counted(link))
            {
                link.Owners.AddLast(ours);
                _outstanding++;
            }
            if (!ours)
            {
                if (pb != 1 && payload.Length >= 2)
                {
                    link.WindowsRemaining = Math.Max(0, 4 + BinaryPrimitives.ReadUInt16LittleEndian(payload) - payload.Length);
                }
                else if (pb == 1)
                {
                    link.WindowsRemaining = Math.Max(0, link.WindowsRemaining - payload.Length);
                }
            }
        });
    }

    private int OursOutstandingLocked()
    {
        int n = 0;
        foreach (Link link in _links.Values)
        {
            foreach (bool owner in link.Owners)
            {
                if (owner)
                {
                    n++;
                }
            }
        }
        return n;
    }

    public void UnreserveOut(byte[] packets)
    {
        lock (_gate)
        {
            ForEachPacket(packets, (handle, _, _) =>
            {
                if (_links.TryGetValue(handle, out Link? link) && Counted(link) && link.Owners.Count > 0)
                {
                    link.Owners.RemoveLast();
                    _outstanding--;
                }
            });
            Monitor.PulseAll(_gate);
        }
    }

    public bool MustDefer(int handle)
    {
        lock (_gate)
        {
            return _links.TryGetValue(handle, out Link? link) && link.WindowsRemaining > 0;
        }
    }

    public bool LinkExists(int handle)
    {
        lock (_gate)
        {
            return _links.ContainsKey(handle);
        }
    }

    public async Task<(int Error, AapChannel? Channel)> OpenAsync(ulong address, CancellationToken clientGone)
    {
        AapChannel ch;
        lock (_gate)
        {
            Link? link = null;
            foreach (Link l in _links.Values)
            {
                if (l.Address == address && !l.Le)
                {
                    link = l;
                }
            }
            if (link is null)
            {
                return (Protocol.ErrorNotConnected, null);
            }
            if (link.Aap is not null)
            {
                return (Protocol.ErrorBusy, null);
            }
            ch = new AapChannel(link, NextCidLocked());
            link.Aap = ch;
            if (link.Encrypted)
            {
                ConnectLocked(ch);
            }
            Log.Info("aap", $"{address:X12}: opening channel 0x{ch.LocalCid:X4}{(link.Encrypted ? "" : " after encryption")}");
        }
        int error;
        try
        {
            error = await ch.Opened.Task.WaitAsync(OpenTimeout, clientGone).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            error = Protocol.ErrorTimeout;
        }
        if (error != 0)
        {
            Log.Warn("aap", $"{address:X12}: channel not opened, error {error}");
            Close(ch);
            return (error, null);
        }
        Log.Info("aap", $"{address:X12}: channel open (local 0x{ch.LocalCid:X4}, remote 0x{ch.RemoteCid:X4})");
        return (0, ch);
    }

    public bool Send(AapChannel ch, ReadOnlySpan<byte> packet)
    {
        lock (_gate)
        {
            if (!ch.IsOpen || ch.Link.Aap != ch)
            {
                return false;
            }
            Link link = ch.Link;
            if (MicCommand(packet) is { } start)
            {
                if (start && link.CallAudio)
                {
                    Log.Info("aap", $"{link.Address:X12}: mic START dropped, call audio is starting or up");
                    return true;
                }
                link.MicStreaming = start;
                link.MicChangedAt = Environment.TickCount64;
            }
            SendL2capLocked(link, ch.RemoteCid, packet);
            NoteOwnershipRequestLocked(link, packet);
            return true;
        }
    }

    private static bool? MicCommand(ReadOnlySpan<byte> p) =>
        p.Length >= 9 && p[0] == 0x04 && p[2] == 0x04 && p[4] == 0x58 && p[5] == 0x00 && p[6] == 0x00
            ? p[8] switch { 0x09 => true, 0x02 => false, _ => null }
            : null;

    private bool HoldForMicLocked(Link link)
    {
        long now = Environment.TickCount64;
        if (link.MicStreaming || link.MicReported)
        {
            StopMicLocked(link, now);
        }
        if (!link.MicReported && (link.MicChangedAt == 0 || now - link.MicChangedAt >= MicSettleMs))
        {
            return false;
        }
        _heldCallAudio = link;
        _heldSince = now;
        Log.Info("hci", $"{link.Address:X12}: call audio setup held until the mic is off");
        return true;
    }

    public bool CallAudioHeld()
    {
        lock (_gate)
        {
            if (_heldCallAudio is not { } link)
            {
                return false;
            }
            long now = Environment.TickCount64;
            bool gone = !_links.TryGetValue(link.Handle, out Link? current) || current != link;
            if (!gone && now - _heldSince < MaxCallAudioHoldMs)
            {
                if (link.MicReported)
                {
                    if (now - link.MicStopSentAt >= MicStopRetryMs)
                    {
                        StopMicLocked(link, now);
                    }
                    return true;
                }
                if (now - link.MicChangedAt < MicSettleMs)
                {
                    return true;
                }
            }
            _heldCallAudio = null;
            Log.Info("hci", $"{link.Address:X12}: call audio setup released after {now - _heldSince} ms{(link.MicReported ? ", the AirPods still report the mic on" : "")}");
            return false;
        }
    }

    private void StopMicLocked(Link link, long now)
    {
        if (link.Aap is not { IsOpen: true } ch)
        {
            return;
        }
        Log.Info("aap", $"{link.Address:X12}: mic STOP before call audio setup{(link.MicReported ? " (the AirPods report the mic on)" : "")}");
        SendL2capLocked(link, ch.RemoteCid, StopMicrophone);
        link.MicStreaming = false;
        link.MicChangedAt = now;
        link.MicStopSentAt = now;
    }

    public void Close(AapChannel ch)
    {
        lock (_gate)
        {
            if (ch.Link.Voice?.Owner == ch || ch.Link.VoiceWanted == ch)
            {
                StopVoiceLocked(ch.Link, "the app closed its channel");
            }
            if (ch.Link.Aap != ch)
            {
                return;
            }
            if (ch.RemoteCid != 0 && _links.ContainsKey(ch.Link.Handle))
            {
                SignalLocked(ch.Link, null, 0x06, Cids(ch.RemoteCid, ch.LocalCid));
            }
            Log.Info("aap", $"{ch.Link.Address:X12}: channel 0x{ch.LocalCid:X4} closed by the app");
            DropLocked(ch);
            EndSharedLocked(ch.Link, "the AAP channel closed");
            ch.End(0);
        }
    }

    private bool Counted(Link link) => !link.Le || _leShared;

    private string OwnersText()
    {
        var parts = new List<string>();
        foreach (Link l in _links.Values)
        {
            if (l.Owners.Count > 0)
            {
                int ours = 0;
                foreach (bool o in l.Owners)
                {
                    ours += o ? 1 : 0;
                }
                parts.Add($"0x{l.Handle:X3}: {l.Owners.Count} ({ours} ours)");
            }
        }
        return string.Join(", ", parts);
    }

    private int CountedLocked(byte[] packets)
    {
        int n = 0;
        ForEachPacket(packets, (handle, _, _) =>
        {
            if (_links.TryGetValue(handle, out Link? link) && Counted(link))
            {
                n++;
            }
        });
        return n;
    }

    private delegate void PacketAction(int handle, int pb, ReadOnlySpan<byte> payload);

    private static void ForEachPacket(byte[] data, PacketAction action)
    {
        for (int at = 0; at + 4 <= data.Length;)
        {
            ushort header = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at));
            int length = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at + 2));
            int end = Math.Min(data.Length, at + 4 + length);
            action(header & 0x0FFF, (header >> 12) & 3, data.AsSpan(at + 4, end - at - 4));
            at += 4 + length;
        }
    }

    private byte[]? OnEventLocked(byte[] e)
    {
        LogEvent(e);
        if (OnVoiceEventLocked(e) is null)
        {
            return null;
        }
        if (e[0] is 0x0E or 0x0F)
        {
            Volatile.Write(ref _commandSentAt, 0);
        }
        switch (e[0])
        {
            case 0x0E when e.Length >= 6 && e[5] == 0:
                OnCommandCompleteLocked(e);
                break;
            case 0x10:
                Log.Warn("hci", $"controller hardware error 0x{(e.Length >= 3 ? e[2] : 0):X2}");
                RaiseTrouble("hardware error");
                break;
            case 0x0F when e.Length >= 6 && e[2] != 0 && BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(4)) is 0x0428 or 0x043D or 0x0429 or 0x043E:
                foreach (Link link in _links.Values)
                {
                    if (!HasScoLocked(link.Address))
                    {
                        SetCallAudioLocked(link, false, $"call audio setup refused, status 0x{e[2]:X2}");
                    }
                }
                break;
            case 0x04 when e.Length >= 12 && e[11] is 0x00 or 0x02:
                if (FindLinkLocked(ReadAddress(e.AsSpan(2))) is { } requester)
                {
                    SetCallAudioLocked(requester, true, "the device asks for call audio");
                }
                break;
            case 0x2C when e.Length >= 11:
                {
                    int handle = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(3)) & 0x0FFF;
                    ulong address = ReadAddress(e.AsSpan(5));
                    Link? acl = FindLinkLocked(address);
                    if (e[2] == 0)
                    {
                        _scoLinks[handle] = address;
                        Log.Info("hci", $"call audio link 0x{handle:X3} up");
                        CallAudioStarted?.Invoke();
                        if (acl is not null)
                        {
                            SetCallAudioLocked(acl, true, "call audio link up");
                        }
                    }
                    else if (acl is not null)
                    {
                        SetCallAudioLocked(acl, HasScoLocked(address), $"call audio setup failed, status 0x{e[2]:X2}");
                    }
                    break;
                }
            case 0x03 when e.Length >= 13 && e[2] == 0 && e[11] == 1:
                {
                    int handle = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(3)) & 0x0FFF;
                    ulong address = ReadAddress(e.AsSpan(5));
                    var link = new Link(handle, address, le: false);
                    _links[handle] = link;
                    Log.Info("hci", $"ACL link 0x{handle:X3} to {address:X12}");
                    PrepareDeclineLocked(link);
                    AclChanged?.Invoke(address);
                    break;
                }
            case 0x3E when e.Length >= 6 && e[2] is 0x01 or 0x0A or 0x29 && e[3] == 0:
                {
                    int handle = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(4)) & 0x0FFF;
                    _links[handle] = new Link(handle, 0, le: true);
                    break;
                }
            case 0x05 when e.Length >= 6 && e[2] == 0:
                {
                    int handle = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(3)) & 0x0FFF;
                    if (_scoLinks.Remove(handle, out ulong scoAddress))
                    {
                        Log.Info("hci", $"call audio link 0x{handle:X3} closed, reason 0x{e[5]:X2}");
                        if (FindLinkLocked(scoAddress) is { } acl && !HasScoLocked(scoAddress))
                        {
                            SetCallAudioLocked(acl, false, "call audio link closed");
                        }
                        if (_scoLinks.Count == 0)
                        {
                            CallAudioEnded?.Invoke();
                        }
                    }
                    else if (_links.Remove(handle, out Link? link))
                    {
                        _outstanding -= link.Owners.Count;
                        Monitor.PulseAll(_gate);
                        if (!link.Le)
                        {
                            Log.Info("hci", $"ACL link 0x{handle:X3} to {link.Address:X12} closed, reason 0x{e[5]:X2}");
                            AclChanged?.Invoke(link.Address);
                        }
                        EndVoiceOnLinkLossLocked(link);
                        EndChannelLocked(link, Protocol.ErrorNotConnected);
                    }
                    break;
                }
            case 0x08 or 0x59 when e.Length >= 6 && e[2] == 0:
                {
                    int handle = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(3)) & 0x0FFF;
                    if (_links.TryGetValue(handle, out Link? link))
                    {
                        bool was = link.Encrypted;
                        link.Encrypted = e[5] != 0;
                        if (!was && link.Encrypted && link.Aap is { RequestSent: false } ch)
                        {
                            ConnectLocked(ch);
                        }
                        if (!was && link.Encrypted && link.Decline is { Step: DeclineStep.Waiting } decline)
                        {
                            ConnectDeclineLocked(link, decline);
                        }
                    }
                    break;
                }
            case 0x13 when e.Length >= 3 && e.Length >= 3 + (4 * e[2]):
                return OnCompletedPacketsLocked(e);
        }
        return e;
    }

    private void OnCommandCompleteLocked(byte[] e)
    {
        ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(3));
        if (opcode == 0x0C03)
        {
            _aclFramed = true;
        }
        else if (opcode == 0x1005 && e.Length >= 11)
        {
            _aclMaxLength = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(6));
            _aclBuffers = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(9));
            Log.Info("hci", $"controller ACL buffers: {_aclBuffers} x {_aclMaxLength} bytes");
        }
        else if (opcode == 0x1009 && e.Length >= 12)
        {
            _localAddress = ReadAddress(e.AsSpan(6));
        }
        else if (opcode is 0x2002 or 0x2060 && e.Length >= 9)
        {
            _leShared = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(6)) == 0 || e[8] == 0;
            Log.Info("hci", $"controller LE buffers {(_leShared ? "shared with ACL" : "separate")}");
        }
        else if (opcode == 0x1001 && e.Length >= 14)
        {
            byte[] version = e[6..14];
            if (_localVersion is { } before && !before.AsSpan().SequenceEqual(version))
            {
                Log.Warn("hci", $"controller version changed {Convert.ToHexString(before)} -> {Convert.ToHexString(version)}");
                RaiseTrouble("firmware changed");
            }
            else if (_localVersion is null)
            {
                Log.Info("hci", $"controller version {Convert.ToHexString(version)}");
            }
            _localVersion = version;
        }
    }

    private void RaiseTrouble(string reason)
    {
        if (ControllerTrouble is { } handler)
        {
            ThreadPool.QueueUserWorkItem(_ => handler(reason));
        }
    }

    private byte[]? OnCompletedPacketsLocked(byte[] e)
    {
        int n = e[2];
        bool any = false;
        for (int i = 0; i < n; i++)
        {
            int o = 3 + (i * 4);
            int handle = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(o)) & 0x0FFF;
            int count = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(o + 2));
            if (_links.TryGetValue(handle, out Link? link) && Counted(link))
            {
                int ours = 0;
                for (int k = 0; k < count && link.Owners.First is { } first; k++)
                {
                    if (first.Value)
                    {
                        ours++;
                    }
                    link.Owners.RemoveFirst();
                    _outstanding--;
                }
                count -= ours;
                BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(o + 2), (ushort)count);
            }
            if (count > 0)
            {
                any = true;
            }
        }
        Monitor.PulseAll(_gate);
        return any ? e : null;
    }

    private void ResetLocked(string why, bool dropQueued = false)
    {
        _scoLinks.Clear();
        foreach (Link link in _links.Values)
        {
            EndChannelLocked(link, Protocol.ErrorNotConnected);
            if (!link.Le)
            {
                AclChanged?.Invoke(link.Address);
            }
        }
        if (_links.Count > 0)
        {
            Log.Info("hci", $"link state reset: {why}");
        }
        _links.Clear();
        if (_voiceLink is { } voiceLink)
        {
            EndVoiceOnLinkLossLocked(voiceLink);
        }
        Volatile.Write(ref _ownOpcode, 0);
        _outstanding = 0;
        _aclHeadHave = 0;
        _aclRoute = Route.Undecided;
        _aclOurs = [];
        _aclOursHave = 0;
        _aclFramed = false;
        if (dropQueued)
        {
            _eventHave = 0;
            _eventsOut.Clear();
            _aclOut.Clear();
        }
        Monitor.PulseAll(_gate);
    }

    private ushort NextCidLocked()
    {
        ushort cid = _nextCid;
        _nextCid = _nextCid == 0x7FFF ? FirstCid : (ushort)(_nextCid + 1);
        return cid;
    }

    private void ConnectLocked(AapChannel ch)
    {
        ch.RequestSent = true;
        SignalLocked(ch.Link, ch, 0x02, Cids(AapPsm, ch.LocalCid));
    }

    private static byte[] Cids(ushort a, ushort b) => [(byte)a, (byte)(a >> 8), (byte)b, (byte)(b >> 8)];

    private void SignalLocked(Link link, AapChannel? ch, byte code, ReadOnlySpan<byte> data, ushort localCid = 0)
    {
        byte id = link.NextId;
        link.NextId = link.NextId == 0xFF ? (byte)0xC0 : (byte)(link.NextId + 1);
        ushort cid = code == 0x06 ? BinaryPrimitives.ReadUInt16LittleEndian(data[2..]) : ch?.LocalCid ?? localCid;
        link.Ids[id] = new Request(ch, code, cid);
        Log.Info("aap", $"{link.Address:X12}: sending signaling 0x{code:X2} id 0x{id:X2} {Convert.ToHexString(data)}");
        SendCommandLocked(link, code, id, data);
    }

    private void SendCommandLocked(Link link, byte code, byte id, ReadOnlySpan<byte> data)
    {
        var cmd = new byte[4 + data.Length];
        cmd[0] = code;
        cmd[1] = id;
        BinaryPrimitives.WriteUInt16LittleEndian(cmd.AsSpan(2), (ushort)data.Length);
        data.CopyTo(cmd.AsSpan(4));
        SendL2capLocked(link, 0x0001, cmd);
    }

    private void SendL2capLocked(Link link, ushort cid, ReadOnlySpan<byte> payload)
    {
        if (_send is not { } send)
        {
            return;
        }
        var l2 = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(l2, (ushort)payload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(l2.AsSpan(2), cid);
        payload.CopyTo(l2.AsSpan(4));
        var fragments = new List<byte[]>();
        for (int off = 0; off < l2.Length; off += _aclMaxLength)
        {
            int n = Math.Min(_aclMaxLength, l2.Length - off);
            var acl = new byte[4 + n];
            int pb = off == 0 ? 0b00 : 0b01;
            BinaryPrimitives.WriteUInt16LittleEndian(acl, (ushort)(link.Handle | (pb << 12)));
            BinaryPrimitives.WriteUInt16LittleEndian(acl.AsSpan(2), (ushort)n);
            Array.Copy(l2, off, acl, 4, n);
            fragments.Add(acl);
        }
        send(new Urb { Internal = true, Fragments = [.. fragments], Seq = (uint)link.Handle });
    }

    private static bool HasSeveralCommands(ReadOnlySpan<byte> head) =>
        head.Length >= 12 && BinaryPrimitives.ReadUInt16LittleEndian(head[4..]) > 4 + BinaryPrimitives.ReadUInt16LittleEndian(head[10..]);

    private bool SignalingIsOursLocked(Link link, ReadOnlySpan<byte> sig)
    {
        if (sig.Length < 4)
        {
            return false;
        }
        byte code = sig[0];
        byte id = sig[1];
        if (code == 0x09 || (code == 0x01 && id == link.EchoId))
        {
            return link.EchoId >= 0 && id >= 0xC0;
        }
        if (code is 0x01 or 0x03 or 0x05 or 0x07)
        {
            if (!link.Ids.TryGetValue(id, out Request request))
            {
                return false;
            }
            if (code == 0x01)
            {
                return true;
            }
            int at = code == 0x05 ? 4 : 6;
            return code == request.Code + 1 && sig.Length >= at + 2 && BinaryPrimitives.ReadUInt16LittleEndian(sig[at..]) == request.Cid;
        }
        if (code == 0x02)
        {
            return sig.Length >= 8 && BinaryPrimitives.ReadUInt16LittleEndian(sig[4..]) == RfcommPsm && RefusesRfcommLocked(link);
        }
        if (code is not (0x04 or 0x06) || sig.Length < 6)
        {
            return false;
        }
        ushort dcid = BinaryPrimitives.ReadUInt16LittleEndian(sig[4..]);
        return (link.Aap is { } ch && dcid == ch.LocalCid) || (link.Decline is { } decline && dcid == decline.LocalCid);
    }

    private bool RefusesRfcommLocked(Link link) =>
        link.AapDevice && BluetoothRegistry.HandsFreeEnabled(_localAddress, link.Address) == false;

    private void StartPduLocked(Link link, ReadOnlySpan<byte> l2)
    {
        int total = BinaryPrimitives.ReadUInt16LittleEndian(l2);
        if (link.RxPdu is { } unfinished)
        {
            Log.Info("acl", $"incomplete PDU dropped: {link.RxHave} of {unfinished.Length} bytes");
        }
        link.RxPdu = new byte[4 + total];
        int n = Math.Min(l2.Length, link.RxPdu.Length);
        l2[..n].CopyTo(link.RxPdu);
        link.RxHave = n;
        if (link.RxHave >= link.RxPdu.Length)
        {
            DeliverPduLocked(link);
        }
    }

    private void ContinuePduLocked(Link link, ReadOnlySpan<byte> fragment)
    {
        if (link.RxPdu is not { } pdu)
        {
            return;
        }
        int n = Math.Min(fragment.Length, pdu.Length - link.RxHave);
        fragment[..n].CopyTo(pdu.AsSpan(link.RxHave));
        link.RxHave += n;
        if (link.RxHave >= pdu.Length)
        {
            DeliverPduLocked(link);
        }
    }

    private void DeliverPduLocked(Link link)
    {
        byte[] pdu = link.RxPdu!;
        link.RxPdu = null;
        ushort cid = BinaryPrimitives.ReadUInt16LittleEndian(pdu.AsSpan(2));
        if (cid == 0x0001)
        {
            var windows = new List<byte>();
            for (int at = 4; at + 4 <= pdu.Length;)
            {
                int end = Math.Min(pdu.Length, at + 4 + BinaryPrimitives.ReadUInt16LittleEndian(pdu.AsSpan(at + 2)));
                ReadOnlySpan<byte> command = pdu.AsSpan(at, end - at);
                if (SignalingIsOursLocked(link, command))
                {
                    OnSignalingLocked(link, command);
                }
                else
                {
                    NoteInboundSignalingLocked(link, command);
                    windows.AddRange(command);
                }
                at = end;
            }
            if (windows.Count > 0)
            {
                var frame = new byte[8 + windows.Count];
                BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)(link.Handle | (0b10 << 12)));
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), (ushort)(4 + windows.Count));
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), (ushort)windows.Count);
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6), 0x0001);
                windows.CopyTo(frame, 8);
                _aclOut.Add(frame);
                _aclOut.End();
            }
        }
        else if (link.Aap is { IsOpen: true } ch && cid == ch.LocalCid)
        {
            if (pdu.Length == 17 && pdu[4] == 0x04 && pdu[6] == 0x04 && pdu[8] == 0x0E && pdu[9] == 0x00)
            {
                bool mic = (pdu[16] & 0x20) != 0;
                if (mic != link.MicReported)
                {
                    link.MicReported = mic;
                    if (!mic)
                    {
                        link.MicChangedAt = Environment.TickCount64;
                        RestartA2dpAfterMicLocked(link);
                    }
                }
            }
            ch.Deliver(pdu[4..]);
            OnSharedMessageLocked(link, pdu.AsSpan(4));
        }
        else if (link.Decline is { } decline && cid == decline.LocalCid)
        {
            OnDeclineFrameLocked(link, decline, pdu.AsSpan(4));
        }
        else if (link.Avdtp is { } avdtp && cid == avdtp.SignalLocal)
        {
            if (IsSuspendForOther(link, cid, pdu.AsSpan(4)))
            {
                OnSuspendForOtherLocked(link, pdu.AsSpan(4));
            }
            else if (IsOwnAvdtpAnswer(link, cid, pdu.AsSpan(4)))
            {
                OnOwnAvdtpAnswerLocked(link, pdu.AsSpan(4));
            }
            else
            {
                var frame = new byte[4 + pdu.Length];
                BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)(link.Handle | (0b10 << 12)));
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), checked((ushort)pdu.Length));
                pdu.CopyTo(frame, 4);
                _aclOut.Add(frame);
                _aclOut.End();
            }
        }
        else
        {
            Log.Info("aap", $"dropped PDU cid 0x{cid:X4} ({pdu.Length - 4} bytes): no open channel");
        }
    }

    private void OnSignalingLocked(Link link, ReadOnlySpan<byte> sig)
    {
        byte code = sig[0];
        byte id = sig[1];
        ReadOnlySpan<byte> d = sig[4..];
        AapChannel? ch = link.Aap;
        if (code == 0x09 || (code == 0x01 && id == link.EchoId))
        {
            return;
        }
        Log.Info("aap", $"{link.Address:X12}: signaling 0x{code:X2} id 0x{id:X2} {Convert.ToHexString(d[..Math.Min(d.Length, 12)])}");
        switch (code)
        {
            case 0x03 when d.Length >= 8:
                {
                    ushort result = BinaryPrimitives.ReadUInt16LittleEndian(d[4..]);
                    if (result == 1)
                    {
                        return;
                    }
                    if (!link.Ids.Remove(id, out Request request))
                    {
                        return;
                    }
                    if (IsDeclineRequest(link, request, out HandsFreeDecline? decline))
                    {
                        OnDeclineConnectedLocked(link, decline, result, BinaryPrimitives.ReadUInt16LittleEndian(d));
                        return;
                    }
                    if (request.Channel is not { } requester)
                    {
                        if (request.Code == 0x02 && result == 0)
                        {
                            SignalLocked(link, null, 0x06, Cids(BinaryPrimitives.ReadUInt16LittleEndian(d), request.Cid));
                        }
                        return;
                    }
                    if (requester != ch)
                    {
                        if (result == 0)
                        {
                            SignalLocked(link, null, 0x06, Cids(BinaryPrimitives.ReadUInt16LittleEndian(d), requester.LocalCid));
                        }
                        return;
                    }
                    if (result != 0)
                    {
                        Log.Warn("aap", $"{link.Address:X12}: connection refused, result {result}");
                        DropLocked(ch);
                        EndSharedLocked(ch.Link, "the AAP channel closed");
                        ch.End(Protocol.ErrorRefused);
                        return;
                    }
                    ch.RemoteCid = BinaryPrimitives.ReadUInt16LittleEndian(d);
                    byte[] config = [(byte)ch.RemoteCid, (byte)(ch.RemoteCid >> 8), 0, 0, 0x01, 2, unchecked((byte)OurMtu), OurMtu >> 8];
                    SignalLocked(link, ch, 0x04, config);
                    break;
                }
            case 0x04 when link.Decline is { } decline && BinaryPrimitives.ReadUInt16LittleEndian(d) == decline.LocalCid:
                SendCommandLocked(link, 0x05, id, [(byte)decline.RemoteCid, (byte)(decline.RemoteCid >> 8), 0, 0, 0, 0]);
                decline.RemoteConfigured = true;
                CheckDeclineOpenLocked(link, decline);
                break;
            case 0x04 when ch is not null:
                SendCommandLocked(link, 0x05, id, [(byte)ch.RemoteCid, (byte)(ch.RemoteCid >> 8), 0, 0, 0, 0]);
                ch.RemoteConfigured = true;
                CheckOpenLocked(ch);
                break;
            case 0x05 when d.Length >= 6:
                {
                    ushort result = BinaryPrimitives.ReadUInt16LittleEndian(d[4..]);
                    if (result == 4 /* pending */)
                    {
                        return;
                    }
                    if (!link.Ids.Remove(id, out Request request))
                    {
                        return;
                    }
                    if (IsDeclineRequest(link, request, out HandsFreeDecline? decline))
                    {
                        if (result != 0)
                        {
                            Log.Warn("hfp", $"{link.Address:X12}: Hands-Free decline: configuration refused, result {result}");
                            CloseDeclineLocked(link, decline);
                            return;
                        }
                        decline.LocalConfigured = true;
                        CheckDeclineOpenLocked(link, decline);
                        return;
                    }
                    if (ch is null || request.Channel != ch)
                    {
                        return;
                    }
                    if (result != 0)
                    {
                        Log.Warn("aap", $"{link.Address:X12}: configuration refused, result {result}");
                        SignalLocked(link, null, 0x06, Cids(ch.RemoteCid, ch.LocalCid));
                        DropLocked(ch);
                        EndSharedLocked(ch.Link, "the AAP channel closed");
                        ch.End(Protocol.ErrorRefused);
                        return;
                    }
                    ch.LocalConfigured = true;
                    CheckOpenLocked(ch);
                    break;
                }
            case 0x06 when link.Decline is { } decline && BinaryPrimitives.ReadUInt16LittleEndian(d) == decline.LocalCid:
                SendCommandLocked(link, 0x07, id, Cids(decline.LocalCid, decline.RemoteCid));
                Log.Info("hfp", $"{link.Address:X12}: Hands-Free decline: channel closed by the AirPods");
                StopVoiceLocked(link, "Hands-Free closed by the AirPods");
                DeclineEndedLocked(link, decline);
                break;
            case 0x06 when ch is not null:
                SendCommandLocked(link, 0x07, id, Cids(ch.LocalCid, ch.RemoteCid));
                Log.Info("aap", $"{link.Address:X12}: channel closed by the AirPods");
                DropLocked(ch);
                EndSharedLocked(ch.Link, "the AAP channel closed");
                ch.End(0);
                break;
            case 0x07:
                if (link.Ids.Remove(id, out Request closed) && link.Decline is { Step: DeclineStep.Closing } closing && closed.Cid == closing.LocalCid)
                {
                    DeclineEndedLocked(link, closing);
                }
                break;
            case 0x01:
                {
                    if (!link.Ids.Remove(id, out Request rejected))
                    {
                        break;
                    }
                    if (ch is not null && rejected.Channel == ch && !ch.IsOpen)
                    {
                        Log.Warn("aap", $"{link.Address:X12}: command rejected");
                        DropLocked(ch);
                        EndSharedLocked(ch.Link, "the AAP channel closed");
                        ch.End(Protocol.ErrorRefused);
                    }
                    else if (IsDeclineRequest(link, rejected, out HandsFreeDecline? decline))
                    {
                        Log.Warn("hfp", $"{link.Address:X12}: Hands-Free decline: command rejected");
                        DeclineEndedLocked(link, decline);
                    }
                    break;
                }
            case 0x02 when d.Length >= 4:
                Log.Info("hfp", $"{link.Address:X12}: Hands-Free is off in Windows: the AirPods' RFCOMM channel refused");
                SendCommandLocked(link, 0x03, id, [0, 0, d[2], d[3], 0x02, 0x00, 0, 0]);
                break;
        }
    }

    private static void CheckOpenLocked(AapChannel ch)
    {
        if (ch.RemoteConfigured && ch.LocalConfigured && !ch.IsOpen)
        {
            ch.IsOpen = true;
            ch.Opened.TrySetResult(0);
            if (ch.Link.CallAudio)
            {
                ch.SendCallAudio(true);
            }
        }
    }

    private static void DropLocked(AapChannel ch)
    {
        if (ch.Link.Aap == ch)
        {
            ch.Link.Aap = null;
            ch.Link.MicStreaming = false;
            ch.Link.MicReported = false;
        }
        ch.IsOpen = false;
    }

    private void PrepareDeclineLocked(Link link)
    {
        (bool aap, byte channel) = BluetoothRegistry.ReadServices(link.Address);
        link.AapDevice = aap;
        if (!aap || BluetoothRegistry.HandsFreeEnabled(_localAddress, link.Address) != false)
        {
            return;
        }
        if (channel == 0)
        {
            Log.Info("hfp", $"{link.Address:X12}: Hands-Free is off in Windows, but no cached Hands-Free channel: not declined");
            return;
        }
        bool gateway = GatewayWanted(link.Address);
        link.Decline = new HandsFreeDecline(NextCidLocked(), channel) { Gateway = gateway ? new HandsFreeAg() : null };
        Log.Info("hfp", gateway
            ? $"{link.Address:X12}: {(HdVoiceOn(link.Address) ? "HD voice" : "shared with another device")}: running Hands-Free on RFCOMM channel {channel} once encrypted"
            : $"{link.Address:X12}: Hands-Free is off in Windows: declining it on RFCOMM channel {channel} once encrypted");
    }

    private void ConnectDeclineLocked(Link link, HandsFreeDecline decline)
    {
        decline.Step = DeclineStep.Connecting;
        SignalLocked(link, null, 0x02, Cids(RfcommPsm, decline.LocalCid), decline.LocalCid);
        _ = CutDeclineShortAsync(link, decline, DeclineTimeout);
    }

    private static bool IsDeclineRequest(Link link, Request request, [NotNullWhen(true)] out HandsFreeDecline? decline)
    {
        decline = link.Decline;
        return request.Channel is null && decline is not null && request.Cid == decline.LocalCid;
    }

    private void OnDeclineConnectedLocked(Link link, HandsFreeDecline decline, ushort result, ushort remoteCid)
    {
        if (result != 0)
        {
            Log.Info("hfp", $"{link.Address:X12}: Hands-Free decline: the AirPods refused the RFCOMM channel, result {result}");
            DeclineEndedLocked(link, decline);
            return;
        }
        decline.RemoteCid = remoteCid;
        SignalLocked(link, null, 0x04, [(byte)remoteCid, (byte)(remoteCid >> 8), 0, 0], decline.LocalCid);
    }

    private void CheckDeclineOpenLocked(Link link, HandsFreeDecline decline)
    {
        if (decline.RemoteConfigured && decline.LocalConfigured && decline.Step == DeclineStep.Connecting)
        {
            decline.Step = DeclineStep.Mux;
            SendL2capLocked(link, decline.RemoteCid, Rfcomm.Command(0, Rfcomm.Sabm));
        }
    }

    private void OnDeclineFrameLocked(Link link, HandsFreeDecline decline, ReadOnlySpan<byte> frame)
    {
        if (!Rfcomm.TryParse(frame, out byte dlci, out byte control, out ReadOnlySpan<byte> info))
        {
            return;
        }
        if (decline.Gateway is null || dlci != decline.Dlci || control != Rfcomm.Uih)
        {
            Log.Info("hfp", $"{link.Address:X12}: RFCOMM in: DLC {dlci}, control 0x{control:X2}, {info.Length} bytes, step {decline.Step}");
        }
        if (dlci == decline.Dlci)
        {
            decline.RemoteCredits += Rfcomm.Credits(frame);
        }
        switch (control)
        {
            case Rfcomm.Ua when dlci == 0 && decline.Step == DeclineStep.Mux:
                decline.Step = DeclineStep.Pn;
                SendL2capLocked(link, decline.RemoteCid, Rfcomm.ParameterNegotiation(decline.Dlci));
                break;
            case Rfcomm.Uih when dlci == 0 && decline.Step == DeclineStep.Pn && info.Length >= 1 && info[0] >> 2 == Rfcomm.PnType && (info[0] & 0x02) == 0:
                decline.RemoteCredits = info.Length >= 10 ? info[9] : 0;
                decline.Step = DeclineStep.Dlc;
                SendL2capLocked(link, decline.RemoteCid, Rfcomm.Command(decline.Dlci, Rfcomm.Sabm));
                break;
            case Rfcomm.Ua when dlci == decline.Dlci && decline.Step == DeclineStep.Dlc:
                decline.Step = DeclineStep.Open;
                SendL2capLocked(link, decline.RemoteCid, Rfcomm.ModemStatus(decline.Dlci));
                if (decline.Gateway is null)
                {
                    _ = CutDeclineShortAsync(link, decline, SilentTimeout);
                }
                break;
            case Rfcomm.Uih when dlci == decline.Dlci && decline.Step == DeclineStep.Open && info.Length > 0 && decline.Gateway is { } gateway:
                OnGatewayDataLocked(link, decline, gateway, info);
                break;
            case Rfcomm.Ua or Rfcomm.Dm when dlci == decline.Dlci && decline.Step is DeclineStep.Dlc or DeclineStep.ClosingDlc:
                decline.Step = DeclineStep.ClosingMux;
                SendL2capLocked(link, decline.RemoteCid, Rfcomm.Command(0, Rfcomm.Disc));
                break;
            case Rfcomm.Ua or Rfcomm.Dm when dlci == 0 && decline.Step is DeclineStep.Mux or DeclineStep.ClosingMux:
                CloseDeclineLocked(link, decline);
                break;
            case Rfcomm.Disc:
                SendL2capLocked(link, decline.RemoteCid, Rfcomm.Response(dlci, Rfcomm.Ua));
                if (dlci == 0)
                {
                    CloseDeclineLocked(link, decline);
                }
                else if (dlci == decline.Dlci && decline.Step == DeclineStep.Open)
                {
                    decline.Step = DeclineStep.ClosingMux;
                    SendL2capLocked(link, decline.RemoteCid, Rfcomm.Command(0, Rfcomm.Disc));
                }
                break;
            case Rfcomm.Uih when dlci == 0 && info.Length >= 1 && (info[0] & 0x02) != 0:
                {
                    byte[] answer = info.ToArray();
                    answer[0] &= 0xFD;
                    SendL2capLocked(link, decline.RemoteCid, Rfcomm.Data(0, answer));
                    break;
                }
            case Rfcomm.Uih when dlci == decline.Dlci && decline.Step == DeclineStep.Open && info.Length > 0:
                Log.Info("hfp", $"{link.Address:X12}: Hands-Free decline: first command ({info.Length} bytes) answered ERROR, closing");
                SendL2capLocked(link, decline.RemoteCid, Rfcomm.Data(decline.Dlci, AtError));
                decline.Step = DeclineStep.ClosingDlc;
                SendL2capLocked(link, decline.RemoteCid, Rfcomm.Command(decline.Dlci, Rfcomm.Disc));
                break;
        }
    }

    private void CloseDeclineLocked(Link link, HandsFreeDecline decline)
    {
        if (decline.Step == DeclineStep.Closing)
        {
            return;
        }
        StopVoiceLocked(link, "Hands-Free closing");
        Log.Info("hfp", $"{link.Address:X12}: Hands-Free decline: closing the RFCOMM channel");
        decline.Step = DeclineStep.Closing;
        if (decline.RemoteCid == 0)
        {
            DeclineEndedLocked(link, decline);
            return;
        }
        SignalLocked(link, null, 0x06, Cids(decline.RemoteCid, decline.LocalCid));
    }

    private async Task CutDeclineShortAsync(Link link, HandsFreeDecline decline, TimeSpan delay)
    {
        await Task.Delay(delay).ConfigureAwait(false);
        lock (_gate)
        {
            if (link.Decline == decline && decline.Step != DeclineStep.Closing && !(decline.Gateway is not null && decline.Step == DeclineStep.Open)
                && _links.TryGetValue(link.Handle, out Link? current) && current == link)
            {
                Log.Warn("hfp", $"{link.Address:X12}: Hands-Free decline not done after {delay.TotalMilliseconds:0} ms (step {decline.Step}): closing it");
                CloseDeclineLocked(link, decline);
            }
        }
    }

    private static void SetCallAudioLocked(Link link, bool on, string why)
    {
        if (link.CallAudio == on)
        {
            return;
        }
        link.CallAudio = on;
        Log.Info("hci", $"{link.Address:X12}: call audio {(on ? "starting" : "ended")} ({why})");
        if (link.Aap is { IsOpen: true } ch)
        {
            ch.SendCallAudio(on);
        }
    }

    private Link? FindLinkLocked(ulong address)
    {
        foreach (Link link in _links.Values)
        {
            if (!link.Le && link.Address == address)
            {
                return link;
            }
        }
        return null;
    }

    private bool HasScoLocked(ulong address)
    {
        foreach (ulong a in _scoLinks.Values)
        {
            if (a == address)
            {
                return true;
            }
        }
        return false;
    }

    private static bool CarriesKey(ushort opcode) =>
        opcode is 0x040B or 0x040D or 0x0430 or 0x0445 or 0x2017 or 0x2019 or 0x201A or 0x2027;

    private static void LogEvent(byte[] e)
    {
        if (e[0] == 0x13 || (e[0] == 0x3E && e.Length >= 3 && e[2] is 0x02 or 0x0B or 0x0D))
        {
            return;
        }
        bool secret = e[0] is 0x15 or 0x18 || (e[0] == 0x3E && e.Length >= 3 && e[2] == 0x09);
        if (e[0] == 0x0E && e.Length >= 6)
        {
            ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(3));
            if (e[5] != 0 || FirstOfKind($"command complete 0x{opcode:X4}"))
            {
                Log.Info("hci", $"command complete 0x{opcode:X4} status {e[5]} {(AnswerCarriesSecret(opcode) ? "(return parameters not logged)" : Convert.ToHexString(e.AsSpan(6, Math.Min(e.Length - 6, 32))))}");
            }
        }
        else if (e[0] == 0x0F && e.Length >= 6)
        {
            ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(4));
            if (e[2] != 0 || FirstOfKind($"command status 0x{opcode:X4}"))
            {
                Log.Info("hci", $"command status 0x{opcode:X4} status {e[2]}");
            }
        }
        else
        {
            string code = $"event 0x{e[0]:X2}{(e[0] == 0x3E && e.Length >= 3 ? $"/{e[2]:X2}" : "")}";
            if (e[0] is 0x03 or 0x05 or 0x08 or 0x10 or 0x12 or 0x2C or 0x30 || FirstOfKind(code))
            {
                Log.Info("hci", $"{code} {(secret ? "(parameters not logged: they carry a key)" : Convert.ToHexString(e.AsSpan(2, Math.Min(e.Length - 2, 32))))}");
            }
        }
    }

    private static bool FirstOfKind(string kind)
    {
        lock (RepeatsLock)
        {
            long elapsed = Environment.TickCount64 - _repeatsSince;
            if (elapsed >= 60_000)
            {
                foreach (string key in Repeats.Keys.ToList())
                {
                    if (Repeats[key] > 0)
                    {
                        Log.Info("hci", $"{key} x{Repeats[key]} in the last {elapsed / 1000} s");
                        Repeats[key] = 0;
                    }
                }
                _repeatsSince += elapsed;
            }
            if (!Repeats.TryGetValue(kind, out int count))
            {
                Repeats[kind] = 0;
                return true;
            }
            Repeats[kind] = count + 1;
            return false;
        }
    }

    private static bool AnswerCarriesSecret(ushort opcode) => opcode is 0x0C57 or 0x0C7D or 0x2017 or 0x2018;

    private static ulong ReadAddress(ReadOnlySpan<byte> b)
    {
        ulong address = 0;
        for (int i = 0; i < 6; i++)
        {
            address |= (ulong)b[i] << (8 * i);
        }
        return address;
    }

    private static void EndChannelLocked(Link link, int error)
    {
        if (link.Aap is { } ch)
        {
            DropLocked(ch);
            ch.End(error);
        }
    }

    internal sealed class Link(int handle, ulong address, bool le)
    {
        public int Handle { get; } = handle;
        public ulong Address { get; } = address;
        public bool Le { get; } = le;
        public bool Encrypted;
        public bool CallAudio;
        public bool MicStreaming;
        public bool MicReported;
        public long MicChangedAt;
        public long MicStopSentAt;
        public readonly LinkedList<bool> Owners = new();
        public int WindowsRemaining;
        public bool InboundOurs;
        public byte[]? RxPdu;
        public int RxHave;
        public AapChannel? Aap;
        public bool AapDevice;
        public HandsFreeDecline? Decline;
        public VoiceLink? Voice;
        public AapChannel? VoiceWanted;
        public int GatewayRetries;
        public long GatewayNotBefore;
        public readonly HashSet<ushort> WindowsRfcomm = [];
        public readonly Dictionary<byte, ushort> RfcommRequests = [];
        public readonly Dictionary<ushort, ushort> RfcommAnswered = [];
        public readonly HashSet<ushort> RfcommIncoming = [];
        public HciProxy.AvdtpState? Avdtp;
        public readonly Dictionary<byte, ushort> AvdtpRequests = [];
        public readonly HashSet<ushort> AvdtpIncoming = [];
        public bool A2dpHeld;
        public bool A2dpRestart;
        public bool Shared;
        public bool HeldForOther;
        public int HoldId;
        public bool OtherPlays;
        public bool PlaysHere;
        public int EchoId = -1;
        public long EchoNotBefore;
        public bool EchoPlanned;
        public bool DroppingPdu;
        public byte[]? HandsFreeAnswer;
        public byte NextId = 0xC0;
        public readonly Dictionary<byte, Request> Ids = [];
    }

    internal readonly record struct Request(AapChannel? Channel, byte Code, ushort Cid);

    internal sealed class HandsFreeDecline(ushort localCid, byte channel)
    {
        public ushort LocalCid { get; } = localCid;
        public byte Dlci { get; } = (byte)(channel << 1);
        public ushort RemoteCid;
        public bool RemoteConfigured;
        public bool LocalConfigured;
        public DeclineStep Step;
        public HandsFreeAg? Gateway;
        public int RemoteCredits;
        public int Received;
    }

    internal enum DeclineStep
    {
        Waiting,
        Connecting,
        Mux,
        Pn,
        Dlc,
        Open,
        ClosingDlc,
        ClosingMux,
        Closing,
    }
}

internal sealed class AapChannel
{
    private readonly BlockingCollection<byte[]> _messages = [];

    public AapChannel(HciProxy.Link link, ushort localCid)
    {
        Link = link;
        LocalCid = localCid;
    }

    public HciProxy.Link Link { get; }
    public ushort LocalCid { get; }
    public ushort RemoteCid { get; set; }
    public bool RequestSent { get; set; }
    public bool RemoteConfigured { get; set; }
    public bool LocalConfigured { get; set; }
    public bool IsOpen { get; set; }
    public TaskCompletionSource<int> Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public BlockingCollection<byte[]> Messages => _messages;

    private const int MaxQueuedAudio = 4;
    private int _queuedAudio;
    private long _droppedAudio;

    public void Deliver(byte[] packet)
    {
        bool audio = IsAudio(packet);
        if (audio && Interlocked.Increment(ref _queuedAudio) > MaxQueuedAudio)
        {
            Interlocked.Decrement(ref _queuedAudio);
            long dropped = Interlocked.Increment(ref _droppedAudio);
            if (dropped == 1 || dropped % 100 == 0)
            {
                Log.Warn("aap", $"the app reads the mic slower than real time: {dropped} audio packets dropped so far");
            }
            return;
        }
        var m = new byte[1 + packet.Length];
        m[0] = Protocol.AapData;
        packet.CopyTo(m, 1);
        Post(m);
    }

    public void SendCallAudio(bool on) => Post([Protocol.AapCallAudio, on ? (byte)1 : (byte)0]);

    private const int MaxQueuedVoice = 16;
    private int _queuedVoice;
    private long _droppedVoice;
    private const int DownlinkPackets = 8;
    private const int CvsdMaxDownlink = 60 * 16;
    private int _maxDownlink = DownlinkPackets * 60;
    private readonly Lock _downlinkLock = new();
    private readonly List<byte> _downlink = [];
    private byte[]? _silence;
    private long _silentFills;
    private long _overflowBytes;
    private int _codec;
    private byte _sequence;
    private int _h2;
    private static readonly byte[] H2Sequence = [0x08, 0x38, 0xC8, 0xF8];

    public void SendVoiceState(byte state, int codec, int slots, int rxLength, int txLength)
    {
        var m = new byte[1 + 1 + 2 + 1 + 2 + 2];
        m[0] = Protocol.VoiceState;
        m[1] = state;
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(2), (ushort)codec);
        m[4] = (byte)slots;
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(5), (ushort)rxLength);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(7), (ushort)txLength);
        lock (_downlinkLock)
        {
            _codec = state == 1 ? codec : 0;
            _maxDownlink = codec == 1 ? CvsdMaxDownlink : DownlinkPackets * Math.Max(txLength, 60);
            if (state != 1)
            {
                _downlink.Clear();
                _silence = null;
                Log.Info("hfp", $"downlink: {_silentFills} packets filled with silence, {_overflowBytes} bytes dropped (queue full)");
                _silentFills = 0;
                _overflowBytes = 0;
            }
        }
        Post(m);
    }

    public void SendVoiceData(ReadOnlySpan<byte> payload)
    {
        if (Interlocked.Increment(ref _queuedVoice) > MaxQueuedVoice)
        {
            Interlocked.Decrement(ref _queuedVoice);
            long dropped = Interlocked.Increment(ref _droppedVoice);
            if (dropped == 1 || dropped % 100 == 0)
            {
                Log.Warn("hfp", $"the app reads the voice link slower than real time: {dropped} messages dropped so far");
            }
            return;
        }
        var m = new byte[1 + payload.Length];
        m[0] = Protocol.VoiceData;
        payload.CopyTo(m.AsSpan(1));
        Post(m);
    }

    public void AddDownlink(ReadOnlySpan<byte> data)
    {
        byte[] units = data.ToArray();
        lock (_downlinkLock)
        {
            if (_codec == 0)
            {
                return;
            }
            Stamp(units);
            _downlink.AddRange(units);
            if (_downlink.Count > _maxDownlink)
            {
                int unit = Math.Max(_silence?.Length ?? 1, 1);
                int excess = _downlink.Count - _maxDownlink;
                int drop = Math.Min(_downlink.Count, (excess + unit - 1) / unit * unit);
                _downlink.RemoveRange(0, drop);
                _overflowBytes += drop;
            }
        }
    }

    public void SetSilence(ReadOnlySpan<byte> unit)
    {
        lock (_downlinkLock)
        {
            _silence = unit.Length > 0 ? unit.ToArray() : null;
        }
    }

    public byte[] TakeDownlink(int length)
    {
        lock (_downlinkLock)
        {
            if (_downlink.Count < length && _silence is not null)
            {
                _silentFills++;
            }
            while (_downlink.Count < length && _silence is { } silence)
            {
                byte[] unit = (byte[])silence.Clone();
                Stamp(unit);
                _downlink.AddRange(unit);
            }
            var packet = new byte[length];
            int n = Math.Min(length, _downlink.Count);
            _downlink.CopyTo(0, packet, 0, n);
            _downlink.RemoveRange(0, n);
            return packet;
        }
    }

    private void Stamp(byte[] units)
    {
        if (_codec == 2)
        {
            for (int at = 0; at + 1 < units.Length; at += 60)
            {
                units[at + 1] = H2Sequence[_h2];
                _h2 = (_h2 + 1) % H2Sequence.Length;
            }
            return;
        }
        if (_codec == 1)
        {
            return;
        }
        int unit = 0;
        while (unit + 2 <= units.Length && units[unit + 1] > 0 && unit + 2 + units[unit + 1] <= units.Length)
        {
            units[unit] = _sequence++;
            unit += 2 + units[unit + 1];
        }
    }

    private void Post(byte[] message)
    {
        try
        {
            _messages.Add(message);
        }
        catch (InvalidOperationException)
        {
        }
    }

    public void Sent(byte[] message)
    {
        if (message.Length > 1 && message[0] == Protocol.AapData && IsAudio(message.AsSpan(1)))
        {
            Interlocked.Decrement(ref _queuedAudio);
        }
        else if (message.Length > 0 && message[0] == Protocol.VoiceData)
        {
            Interlocked.Decrement(ref _queuedVoice);
        }
    }

    private static bool IsAudio(ReadOnlySpan<byte> p) =>
        p.Length >= 8 && p[0] == 0x04 && p[2] == 0x04 && p[4] == 0x58 && p[5] == 0x00 && p[6] == 0x01;

    public void End(int error)
    {
        if (Opened.TrySetResult(error == 0 ? Protocol.ErrorNotConnected : error))
        {
            _messages.CompleteAdding();
            return;
        }
        var m = new byte[5];
        m[0] = Protocol.AapEnded;
        BinaryPrimitives.WriteInt32LittleEndian(m.AsSpan(1), error);
        Post(m);
        _messages.CompleteAdding();
    }
}
