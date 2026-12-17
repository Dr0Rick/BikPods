using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using WPods.Core;

namespace WPods.Nearby;

public enum OfferState
{
    Offer,
    Connecting,
    Connected,
    Failed,
    Battery,
}

public sealed record NearbyOffer(ulong Address, string Name, AirPodsModel Model, PodBatteries Batteries, OfferState State);

public sealed class NearbyService : IDisposable
{
    private const long GoneMs = 45_000;
    private const long BudsOutMs = 15_000;
    private const short LostRssi = -127;
    private const long MissLogIntervalMs = 10_000;
    private const int MaxResolvedAddresses = 256;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    private readonly ConnectionManager _connections;
    private readonly Lock _lock = new();
    private readonly Lock _scanLock = new();
    private readonly Lock _refreshLock = new();
    private readonly Dictionary<ulong, Pair> _pairs = [];
    private readonly Dictionary<ulong, Pair?> _resolved = [];
    private readonly System.Threading.Timer _expiry;
    private GCHandle _self;
    private nint _radioNotify;
    private bool _expiryArmed;
    private readonly System.Threading.Timer _lidTimer;
    private long _lidDue = long.MaxValue;
    private bool _disposed;
    private int _generation;
    private NearbyOffer[] _offers = [];
    private int _misses;
    private long _missWindowStart;
    private int _drops;
    private long _dropWindowStart;

    public NearbyService(ConnectionManager connections)
    {
        _connections = connections;
        _expiry = new System.Threading.Timer(static state => ((NearbyService)state!).OnExpiry(), this, Timeout.Infinite, Timeout.Infinite);
        _lidTimer = new System.Threading.Timer(static state => ((NearbyService)state!).OnLidTimer(), this, Timeout.Infinite, Timeout.Infinite);
    }

    public IReadOnlyList<NearbyOffer> Offers => Volatile.Read(ref _offers);

    public event Action? OffersChanged;

    public event Action? NearbyChanged;

    public event Action<ulong>? CaseOpened;

    public bool IsNearby(ulong address)
    {
        lock (_lock)
        {
            return _pairs.TryGetValue(address, out Pair? pair) && pair.Nearby;
        }
    }

    public (bool InEar, bool InCall) Elsewhere(ulong address)
    {
        lock (_lock)
        {
            return _pairs.TryGetValue(address, out Pair? pair) && pair.Nearby ? (pair.InEar, pair.Activity is 6 or 7) : default;
        }
    }

    public unsafe void Start()
    {
        Log.Info("nearby", "start");
        _self = GCHandle.Alloc(this);
        _connections.LinkChanged += OnLinkChanged;
        _connections.DevicesChanged += Refresh;
        Refresh();
        _radioNotify = Native.RegisterInterfaceNotification(Native.RadioInterface, GCHandle.ToIntPtr(_self), &OnRadioNotify);
        RestartScan();
    }

    public async Task ConnectAsync(ulong address)
    {
        var link = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Pair? pair;
        lock (_lock)
        {
            if (!_pairs.TryGetValue(address, out pair) || pair.Offer is not { State: OfferState.Offer or OfferState.Failed } offer)
            {
                Log.Info("nearby", $"connect {Mac.Format(address)}: ignored, offer state={pair?.Offer?.State.ToString() ?? "none"}");
                return;
            }
            pair.Link = link;
            if (pair.LinkUp)
            {
                link.TrySetResult();
            }
            pair.Offer = offer with { State = OfferState.Connecting };
            Log.Info("nearby", $"connect {Mac.Format(address)}: offer {offer.State} -> Connecting, linkUp={pair.LinkUp}");
            Publish();
        }
        OffersChanged?.Invoke();
        OfferState result = OfferState.Failed;
        long deadline = Environment.TickCount64 + (long)ConnectTimeout.TotalMilliseconds;
        try
        {
            int hr = await Task.Run(() => NearbyNative.wpn_bt_connect_audio(address)).ConfigureAwait(false);
            Log.Info("nearby", $"connect {Mac.Format(address)}: connect audio hr=0x{hr:X8}");
            await link.Task.WaitAsync(Remaining(deadline)).ConfigureAwait(false);
            Log.Info("nearby", $"connect {Mac.Format(address)}: link up, attaching");
            bool attached = await _connections.ConnectAsync(address).ConfigureAwait(false)
                || await WaitForAttachAsync(address, deadline).ConfigureAwait(false);
            Log.Info("nearby", $"connect {Mac.Format(address)}: attached={attached}");
            if (attached)
            {
                result = OfferState.Connected;
            }
        }
        catch (TimeoutException)
        {
            Log.Info("nearby", $"connect {Mac.Format(address)}: no link within 10 s");
        }
        catch (TaskCanceledException)
        {
            Log.Info("nearby", $"connect {Mac.Format(address)}: link wait cancelled");
        }
        catch (Exception e)
        {
            Log.Error("nearby", $"connect {Mac.Format(address)} failed", e);
        }
        bool changed;
        lock (_lock)
        {
            changed = pair.Link == link && pair.Offer is not null;
            if (changed)
            {
                pair.Link = null;
                pair.Offer = pair.Offer! with { State = result };
                Publish();
            }
            Log.Info("nearby", $"connect {Mac.Format(address)}: result {result}{(changed ? "" : " (offer already changed, not applied)")}");
        }
        if (changed)
        {
            OffersChanged?.Invoke();
        }
    }

    private static TimeSpan Remaining(long deadline) => TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64));

    private async Task<bool> WaitForAttachAsync(ulong address, long deadline)
    {
        var attached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnAttached(AapSession session)
        {
            if (session.Address == address)
            {
                attached.TrySetResult();
            }
        }
        _connections.Attached += OnAttached;
        try
        {
            if (_connections.Session?.Address != address)
            {
                await attached.Task.WaitAsync(Remaining(deadline)).ConfigureAwait(false);
            }
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            _connections.Attached -= OnAttached;
        }
    }

    public void CancelConnect()
    {
        bool changed = false;
        lock (_lock)
        {
            foreach (Pair pair in _pairs.Values)
            {
                if (pair.Link is not null && pair.Offer is { } offer)
                {
                    pair.CancelConnect();
                    pair.Offer = offer with { State = OfferState.Offer };
                    changed = true;
                    Log.Info("nearby", $"connect {Mac.Format(pair.Address)} cancelled: offer {offer.State} -> Offer");
                }
            }
            if (changed)
            {
                Publish();
            }
        }
        if (changed)
        {
            OffersChanged?.Invoke();
        }
    }

    public void Dismiss(ulong address)
    {
        bool changed;
        lock (_lock)
        {
            changed = _pairs.TryGetValue(address, out Pair? pair) && pair.Offer is not null;
            if (changed)
            {
                Log.Info("nearby", $"offer {Mac.Format(address)} dismissed (was {pair!.Offer!.State})");
                pair.CancelConnect();
                pair.Offer = null;
                Publish();
            }
        }
        if (changed)
        {
            OffersChanged?.Invoke();
        }
    }

    public void Dispose()
    {
        Log.Info("nearby", "dispose");
        _connections.LinkChanged -= OnLinkChanged;
        _connections.DevicesChanged -= Refresh;
        if (_radioNotify != 0)
        {
            Native.CM_Unregister_Notification(_radioNotify);
        }
        lock (_scanLock)
        {
            _disposed = true;
            NearbyNative.wpn_ble_stop();
        }
        lock (_lock)
        {
            _expiry.Dispose();
            _lidTimer.Dispose();
            foreach (Pair pair in _pairs.Values)
            {
                pair.CancelConnect();
                pair.Dispose();
            }
            _pairs.Clear();
            _resolved.Clear();
        }
        if (_self.IsAllocated)
        {
            _self.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void OnAdvert(nint context, ulong address, byte addressType, short rssi, byte* data, uint length)
    {
        try
        {
            if (rssi != LostRssi && GCHandle.FromIntPtr(context).Target is NearbyService self)
            {
                self.HandleAdvert(address, addressType, new ReadOnlySpan<byte>(data, (int)length));
            }
        }
        catch (Exception e)
        {
            Log.Error("nearby", "advert handler failed", e);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe uint OnRadioNotify(nint notify, nint context, int action, byte* data, uint size)
    {
        if (action == Native.CmNotifyActionInterfaceArrival && GCHandle.FromIntPtr(context).Target is NearbyService self)
        {
            ThreadPool.QueueUserWorkItem(static s => s.RestartScan(), self, preferLocal: false);
        }
        return 0;
    }

    private unsafe void RestartScan()
    {
        lock (_scanLock)
        {
            if (_disposed)
            {
                return;
            }
            NearbyNative.wpn_ble_stop();
            int hr = NearbyNative.wpn_ble_start(&OnAdvert, GCHandle.ToIntPtr(_self));
            Log.Info("nearby", $"BLE watcher restarted, hr=0x{hr:X8}");
        }
    }

    private void HandleAdvert(ulong address, byte addressType, ReadOnlySpan<byte> data)
    {
        if (!Proximity.IsValid(address, addressType, data))
        {
            return;
        }
        bool changed;
        bool nearbyChanged;
        ulong caseOpened = 0;
        lock (_lock)
        {
            if (!_resolved.TryGetValue(address, out Pair? pair))
            {
                pair = Resolve(address);
                if (_resolved.Count >= MaxResolvedAddresses)
                {
                    _resolved.Clear();
                }
                _resolved.Add(address, pair);
            }
            if (pair is null)
            {
                CountAndLog(ref _misses, ref _missWindowStart, "matched no paired AirPods");
                return;
            }
            AirPodsModel model = pair.Offer?.Model ?? Models.FromProximityId(Proximity.ModelId(data)) ?? Models.FromModelNumber(pair.ModelNumber) ?? Models.Unknown;
            if (Proximity.ReadBatteries(data, pair.EncCipher, model.SingleBattery, pair.Present ? pair.Batteries : default) is not { } batteries)
            {
                CountAndLog(ref _drops, ref _dropWindowStart, "dropped (encrypted levels do not confirm the clear ones)");
                return;
            }
            pair.Batteries = batteries;
            bool wasNearby = pair.Nearby;
            bool wasOpen = pair.LidOpen;
            bool wasBudInCase = pair.BudInCase;
            changed = Update(pair, data, model, batteries);
            nearbyChanged = pair.Nearby != wasNearby;
            if (((!wasOpen && pair.LidOpen) || (wasBudInCase && !pair.BudInCase)) && Models.FromModelNumber(pair.ModelNumber)?.SingleBattery != true)
            {
                caseOpened = pair.Address;
            }
            if (changed)
            {
                Publish();
            }
        }
        Raise(changed, nearbyChanged);
        if (caseOpened != 0)
        {
            CaseOpened?.Invoke(caseOpened);
        }
    }

    private static void CountAndLog(ref int count, ref long windowStart, string what)
    {
        long now = Environment.TickCount64;
        if (count++ == 0)
        {
            windowStart = now;
        }
        if (now - windowStart >= MissLogIntervalMs)
        {
            Log.Info("nearby", $"{count} proximity adverts {what} in the last {now - windowStart} ms");
            count = 0;
        }
    }

    private Pair? Resolve(ulong address)
    {
        foreach (Pair pair in _pairs.Values)
        {
            if (Proximity.Resolves(pair.IrkCipher, address))
            {
                return pair;
            }
        }
        return null;
    }

    private bool Update(Pair pair, ReadOnlySpan<byte> data, AirPodsModel model, PodBatteries batteries)
    {
        pair.LastSeen = Environment.TickCount64;
        bool arrived = !pair.Present;
        if (arrived)
        {
            Log.Info("nearby", $"{Mac.Format(pair.Address)} arrived (adverts seen), linkUp={pair.LinkUp}");
            pair.Present = true;
            if (!_expiryArmed)
            {
                _expiryArmed = true;
                _expiry.Change(GoneMs, Timeout.Infinite);
            }
        }
        bool wasOpen = pair.LidOpen;
        bool budInCase = Proximity.IsBudInCase(data);
        bool caseOpened = pair.Lid.Report(data[5], data[8], pair.LastSeen);
        if (pair.Lid.ClosesAt != 0 && pair.Lid.ClosesAt < _lidDue)
        {
            _lidDue = pair.Lid.ClosesAt;
            _lidTimer.Change(Math.Max(1, pair.Lid.ClosesAt - pair.LastSeen), Timeout.Infinite);
        }
        if (arrived || wasOpen != pair.LidOpen || budInCase != pair.BudInCase)
        {
            Log.Info("nearby", $"{Mac.Format(pair.Address)} lid {(pair.LidOpen ? "open" : "closed")}, bud in case={budInCase}, linkUp={pair.LinkUp}, advert {data[5]:X2} {data[8]:X2}");
        }
        pair.BudInCase = budInCase;
        bool inEar = Proximity.IsInEar(data);
        byte activity = Proximity.Activity(data);
        if (inEar != pair.InEar || activity != pair.Activity)
        {
            Log.Info("nearby", $"{Mac.Format(pair.Address)} in ear={inEar}, activity={activity}, linkUp={pair.LinkUp}");
        }
        pair.InEar = inEar;
        pair.Activity = activity;
        pair.BothInCase = Proximity.AreBothInCase(data);
        pair.InClosedCase = !pair.LidOpen && pair.BothInCase;
        if (budInCase)
        {
            pair.BudsOutSince = 0;
        }
        else if (pair.BudsOutSince == 0)
        {
            pair.BudsOutSince = pair.LastSeen;
        }
        if (pair.Offer is { } offer)
        {
            if (RemoveIfClosed(pair, offer) || RemoveIfLeft(pair, offer))
            {
                return true;
            }
            if (batteries == offer.Batteries)
            {
                return false;
            }
            pair.Offer = offer with { Batteries = batteries };
            return true;
        }
        if (pair.LinkUp)
        {
            if (!caseOpened || model.SingleBattery || _connections.Settings.Ui.ShowCasePopup == false)
            {
                return false;
            }
            pair.Offer = new NearbyOffer(pair.Address, pair.Name, model, batteries, OfferState.Battery);
            Log.Info("nearby", $"{Mac.Format(pair.Address)} case opened while connected: battery shown ({model.Name})");
            return true;
        }
        if (model.SingleBattery ? !arrived : !caseOpened)
        {
            return false;
        }
        pair.Offer = new NearbyOffer(pair.Address, pair.Name, model, batteries, OfferState.Offer);
        Log.Info("nearby", $"offer {Mac.Format(pair.Address)} created ({model.Name})");
        return true;
    }

    private static bool RemoveIfClosed(Pair pair, NearbyOffer offer)
    {
        if (offer.Model.SingleBattery || pair.LidOpen || offer.State == OfferState.Connecting || !pair.BudInCase)
        {
            return false;
        }
        Log.Info("nearby", $"offer {Mac.Format(pair.Address)} removed: lid closed (was {offer.State})");
        pair.Offer = null;
        return true;
    }

    private static bool RemoveIfLeft(Pair pair, NearbyOffer offer)
    {
        if (offer.Model.SingleBattery || pair.BudsOutSince == 0 || pair.LastSeen - pair.BudsOutSince < BudsOutMs
            || offer.State is not (OfferState.Offer or OfferState.Failed))
        {
            return false;
        }
        Log.Info("nearby", $"offer {Mac.Format(pair.Address)} removed: both buds out for {BudsOutMs} ms (was {offer.State})");
        pair.Offer = null;
        return true;
    }

    private void OnLidTimer()
    {
        bool changed = false;
        bool nearbyChanged = false;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            long next = long.MaxValue;
            foreach (Pair pair in _pairs.Values)
            {
                bool wasNearby = pair.Nearby;
                if (pair.Lid.Settle(now))
                {
                    Log.Info("nearby", $"{Mac.Format(pair.Address)} lid closed, bud in case={pair.BudInCase}, linkUp={pair.LinkUp}");
                    pair.InClosedCase = pair.BothInCase;
                    changed |= pair.Offer is { } offer && RemoveIfClosed(pair, offer);
                    nearbyChanged |= pair.Nearby != wasNearby;
                }
                else if (pair.Lid.ClosesAt != 0)
                {
                    next = Math.Min(next, pair.Lid.ClosesAt);
                }
            }
            _lidDue = next;
            if (next != long.MaxValue)
            {
                _lidTimer.Change(Math.Max(1, next - now), Timeout.Infinite);
            }
            if (changed)
            {
                Publish();
            }
        }
        Raise(changed, nearbyChanged);
    }

    private void OnExpiry()
    {
        bool changed = false;
        bool nearbyChanged = false;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            long next = long.MaxValue;
            foreach (Pair pair in _pairs.Values)
            {
                if (!pair.Present)
                {
                    continue;
                }
                long due = pair.LastSeen + GoneMs;
                if (due > now)
                {
                    next = Math.Min(next, due);
                    continue;
                }
                nearbyChanged |= pair.Nearby;
                pair.Present = false;
                pair.Lid.Gone();
                pair.BudsOutSince = 0;
                Log.Info("nearby", $"{Mac.Format(pair.Address)} gone (no adverts for 45 s), offer={pair.Offer?.State.ToString() ?? "none"}");
                if (pair.Offer is { State: OfferState.Offer or OfferState.Failed or OfferState.Battery })
                {
                    pair.Offer = null;
                    changed = true;
                }
            }
            _expiryArmed = next != long.MaxValue;
            if (_expiryArmed)
            {
                _expiry.Change(next - now, Timeout.Infinite);
            }
            if (changed)
            {
                Publish();
            }
        }
        Raise(changed, nearbyChanged);
    }

    private void OnLinkChanged(ulong address, bool up)
    {
        bool changed = false;
        bool nearbyChanged = false;
        lock (_lock)
        {
            if (_pairs.TryGetValue(address, out Pair? pair))
            {
                bool wasNearby = pair.Nearby;
                changed = SetLinkUp(pair, up);
                nearbyChanged = pair.Nearby != wasNearby;
            }
            if (changed)
            {
                Publish();
            }
        }
        Raise(changed, nearbyChanged);
        if (up)
        {
            ThreadPool.QueueUserWorkItem(static s => s.RestartScan(), this, preferLocal: false);
        }
    }

    private static bool SetLinkUp(Pair pair, bool up)
    {
        if (pair.LinkUp != up)
        {
            Log.Info("nearby", $"{Mac.Format(pair.Address)} link {(up ? "up" : "down")}, connect waiting={pair.Link is not null}, offer={pair.Offer?.State.ToString() ?? "none"}");
            if (up)
            {
                pair.Lid.LinkUp();
            }
        }
        pair.LinkUp = up;
        if (!up)
        {
            if (pair.Offer is not { State: OfferState.Connected or OfferState.Battery })
            {
                return false;
            }
            pair.Offer = null;
            return true;
        }
        pair.Link?.TrySetResult();
        if (pair.Offer is { State: OfferState.Offer or OfferState.Failed } offer)
        {
            Log.Info("nearby", $"offer {Mac.Format(pair.Address)} connected: link up (was {offer.State})");
            pair.Offer = offer with { State = OfferState.Connected };
            return true;
        }
        return false;
    }

    private void Refresh()
    {
        bool changed = false;
        bool nearbyChanged = false;
        lock (_refreshLock)
        {
            List<KnownDevice> devices = _connections.GetDevices();
            lock (_lock)
            {
                int generation = ++_generation;
                bool keysChanged = false;
                foreach (KnownDevice device in devices)
                {
                    if (_connections.Settings.GetKeys(device.Address) is not { } keys)
                    {
                        continue;
                    }
                    if (!_pairs.TryGetValue(device.Address, out Pair? pair))
                    {
                        Log.Info("nearby", $"pair {Mac.Format(device.Address)} added (has keys), linkUp={device.LinkUp}");
                        pair = new Pair(device.Address);
                        _pairs.Add(device.Address, pair);
                    }
                    if (pair.SetKeys(keys))
                    {
                        keysChanged = true;
                    }
                    pair.Generation = generation;
                    pair.ModelNumber = device.ModelNumber;
                    if (pair.Name != device.Name)
                    {
                        pair.Name = device.Name;
                        if (pair.Offer is { } offer)
                        {
                            pair.Offer = offer with { Name = device.Name };
                            changed = true;
                        }
                    }
                    bool wasNearby = pair.Nearby;
                    changed |= SetLinkUp(pair, device.LinkUp);
                    nearbyChanged |= pair.Nearby != wasNearby;
                }
                foreach (Pair pair in _pairs.Values)
                {
                    if (pair.Generation != generation)
                    {
                        Log.Info("nearby", $"pair {Mac.Format(pair.Address)} removed (unpaired or keys gone)");
                        _pairs.Remove(pair.Address);
                        pair.CancelConnect();
                        pair.Dispose();
                        changed |= pair.Offer is not null;
                        nearbyChanged |= pair.Nearby;
                        keysChanged = true;
                    }
                }
                if (keysChanged)
                {
                    _resolved.Clear();
                }
                if (changed)
                {
                    Publish();
                }
            }
        }
        Raise(changed, nearbyChanged);
    }

    private void Raise(bool offersChanged, bool nearbyChanged)
    {
        if (offersChanged)
        {
            OffersChanged?.Invoke();
        }
        if (nearbyChanged)
        {
            NearbyChanged?.Invoke();
        }
    }

    private void Publish()
    {
        int count = 0;
        foreach (Pair pair in _pairs.Values)
        {
            if (pair.Offer is not null)
            {
                count++;
            }
        }
        var offers = new NearbyOffer[count];
        int i = 0;
        foreach (Pair pair in _pairs.Values)
        {
            if (pair.Offer is { } offer)
            {
                offers[i++] = offer;
            }
        }
        Volatile.Write(ref _offers, offers);
    }

    private sealed class Pair(ulong address) : IDisposable
    {
        private ProximityKeys? _keys;

        public ulong Address { get; } = address;
        public Aes IrkCipher { get; private set; } = null!;
        public Aes EncCipher { get; private set; } = null!;
        public string Name { get; set; } = "";
        public string? ModelNumber { get; set; }
        public bool LinkUp { get; set; }
        public bool Present { get; set; }
        public CaseLid Lid { get; } = new();
        public bool LidOpen => Lid.Open;
        public long BudsOutSince { get; set; }
        public PodBatteries Batteries { get; set; }
        public bool BudInCase { get; set; }
        public bool InClosedCase { get; set; }
        public bool BothInCase { get; set; }
        public bool InEar { get; set; }
        public byte Activity { get; set; }
        public long LastSeen { get; set; }
        public int Generation { get; set; }
        public NearbyOffer? Offer { get; set; }
        public bool Nearby => Present && !LinkUp && !InClosedCase;
        public TaskCompletionSource? Link { get; set; }

        public bool SetKeys(ProximityKeys keys)
        {
            if (ReferenceEquals(_keys, keys))
            {
                return false;
            }
            Dispose();
            _keys = keys;
            IrkCipher = Proximity.CreateIrkCipher(keys.Irk);
            EncCipher = Proximity.CreateCipher(keys.EncKey);
            return true;
        }

        public void CancelConnect()
        {
            Link?.TrySetCanceled();
            Link = null;
        }

        public void Dispose()
        {
            IrkCipher?.Dispose();
            EncCipher?.Dispose();
        }
    }
}
