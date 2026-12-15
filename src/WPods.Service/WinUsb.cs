using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WPods.Service;

internal sealed class Urb
{
    public uint Seq;
    public byte Pipe;
    public bool In;
    public uint Length;
    public byte[] Data = [];
    public volatile bool Cancelled;
    public volatile bool Running;
    public bool Completed;
    public byte[]? IsoDescriptors;
    public int Packets;
    public uint StartFrame;
    public nint Overlapped;
    public bool Held;
    public bool Internal;
    public byte[][]? Fragments;
}

internal readonly record struct IsoResult(byte[] Data, int[] Offsets, int[] Actual, int[] Status);

internal sealed unsafe partial class WinUsbDevice : IDisposable
{
    public const int ErrorAborted = 995;
    private readonly SafeFileHandle _file;
    private readonly List<nint> _interfaces = [];
    private volatile Dictionary<byte, nint> _pipes = [];

    private WinUsbDevice(SafeFileHandle file)
    {
        _file = file;
    }

    public SafeFileHandle File => _file;
    public byte[] DeviceDescriptor { get; } = new byte[18];
    public byte[] ConfigDescriptor { get; private set; } = [];
    public IReadOnlyList<nint> Interfaces => _interfaces;
    public nint FirstInterface => _interfaces[0];

    public bool IsFunction { get; private set; }

    private byte[] _realInterfaces = [];

    public const byte SerialIndex = 0xE0;

    public string Serial { get; private set; } = "";

    public static WinUsbDevice Open(string path, bool function, string serial)
    {
        SafeFileHandle file = CreateFile(path, 0xC0000000, 3, 0, 3, 0x40000000 /* FILE_FLAG_OVERLAPPED */, 0);
        if (file.IsInvalid)
        {
            throw new Win32Exception();
        }
        var dev = new WinUsbDevice(file);
        try
        {
            if (!WinUsb_Initialize(file, out nint first))
            {
                throw new Win32Exception();
            }
            dev._interfaces.Add(first);
            for (byte i = 0; WinUsb_GetAssociatedInterface(first, i, out nint assoc); i++)
            {
                dev._interfaces.Add(assoc);
            }
            fixed (byte* d = dev.DeviceDescriptor)
            {
                if (!WinUsb_GetDescriptor(first, 1, 0, 0, d, 18, out _))
                {
                    throw new Win32Exception();
                }
            }
            byte* head = stackalloc byte[9];
            if (!WinUsb_GetDescriptor(first, 2, 0, 0, head, 9, out _))
            {
                throw new Win32Exception();
            }
            var config = new byte[BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(head + 2, 2))];
            fixed (byte* c = config)
            {
                if (!WinUsb_GetDescriptor(first, 2, 0, 0, c, (uint)config.Length, out _))
                {
                    throw new Win32Exception();
                }
            }
            dev.ConfigDescriptor = config;
            Log.Info("usb", $"opened {path}: device descriptor {Convert.ToHexString(dev.DeviceDescriptor)}, configuration {Convert.ToHexString(config)}, {dev._interfaces.Count} interfaces");
            byte off = 0;
            if (!WinUsb_SetPowerPolicy(first, 0x81 /* AUTO_SUSPEND */, 1, &off))
            {
                Log.Warn("usb", $"auto-suspend not turned off: Win32 error {Marshal.GetLastPInvokeError()}");
            }
            if (function)
            {
                dev.ShowFunctionOnly();
            }
            if (BinaryPrimitives.ReadUInt16LittleEndian(dev.DeviceDescriptor.AsSpan(2)) > 0x0200)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(dev.DeviceDescriptor.AsSpan(2), 0x0200);
            }
            dev.DeviceDescriptor[16] = SerialIndex;
            dev.Serial = serial;
            dev.MapPipes();
            return dev;
        }
        catch
        {
            dev.Dispose();
            throw;
        }
    }

    private void ShowFunctionOnly()
    {
        var numbers = new List<byte>();
        byte* desc = stackalloc byte[9];
        foreach (nint h in _interfaces)
        {
            if (WinUsb_QueryInterfaceSettings(h, 0, desc))
            {
                numbers.Add(desc[2]);
            }
        }
        _realInterfaces = [.. numbers];
        byte[] c = ConfigDescriptor;
        var o = new List<byte>(c.AsSpan(0, Math.Min(9, c.Length)).ToArray());
        bool composite = _realInterfaces.Length > 1;
        if (composite)
        {
            o.AddRange([8, 0x0B, 0, (byte)_realInterfaces.Length, 0xE0, 0x01, 0x01, 0]);
        }
        int current = -1;
        for (int at = c[0]; at + 2 <= c.Length && c[at] > 0; at += c[at])
        {
            byte type = c[at + 1];
            if (type == 0x0B)
            {
                continue;
            }
            if (type == 0x04)
            {
                current = Array.IndexOf(_realInterfaces, c[at + 2]);
            }
            if (current < 0)
            {
                continue;
            }
            byte[] d = c.AsSpan(at, Math.Min(c[at], c.Length - at)).ToArray();
            if (type == 0x04)
            {
                d[2] = (byte)current;
            }
            o.AddRange(d);
        }
        byte[] config = [.. o];
        BinaryPrimitives.WriteUInt16LittleEndian(config.AsSpan(2), (ushort)config.Length);
        config[4] = (byte)_realInterfaces.Length;
        config[7] &= unchecked((byte)~0x20);
        ConfigDescriptor = config;
        if (composite)
        {
            DeviceDescriptor[4] = 0xEF;
            DeviceDescriptor[5] = 0x02;
        }
        else
        {
            DeviceDescriptor[4] = 0xE0;
            DeviceDescriptor[5] = 0x01;
        }
        DeviceDescriptor[6] = 0x01;
        DeviceDescriptor[17] = 1;
        IsFunction = true;
        Log.Info("usb", $"function of a combined device: interfaces {string.Join(",", _realInterfaces)} shown as 0..{_realInterfaces.Length - 1}{(composite ? ", composite" : "")}");
    }

    public static bool IsDeviceLost(int error) => error is 2 or 6 or 22 or 433 or 1167;

    public bool TryGetPipeInterface(byte pipe, out nint handle) => _pipes.TryGetValue(pipe, out handle);

    public void MapPipes()
    {
        var map = new Dictionary<byte, nint>();
        byte* desc = stackalloc byte[9];
        byte* info = stackalloc byte[12];
        foreach (nint h in _interfaces)
        {
            if (!WinUsb_GetCurrentAlternateSetting(h, out byte alt) || !WinUsb_QueryInterfaceSettings(h, alt, desc))
            {
                continue;
            }
            for (byte p = 0; p < desc[4]; p++)
            {
                if (WinUsb_QueryPipe(h, alt, p, info))
                {
                    map[info[4]] = h;
                }
            }
        }
        _pipes = map;
    }

    public (byte In, byte Out) IsoPipes(int interfaceIndex)
    {
        byte input = 0;
        byte output = 0;
        byte* desc = stackalloc byte[9];
        byte* info = stackalloc byte[12];
        nint h = _interfaces[interfaceIndex];
        if (!WinUsb_GetCurrentAlternateSetting(h, out byte alt) || !WinUsb_QueryInterfaceSettings(h, alt, desc))
        {
            return (0, 0);
        }
        for (byte p = 0; p < desc[4]; p++)
        {
            if (WinUsb_QueryPipe(h, alt, p, info) && *(uint*)info == 1)
            {
                if ((info[4] & 0x80) != 0)
                {
                    input = info[4];
                }
                else
                {
                    output = info[4];
                }
            }
        }
        return (input, output);
    }

    public static int MaxBytesPerInterval(nint iface, byte pipe)
    {
        byte* desc = stackalloc byte[9];
        byte* info = stackalloc byte[12];
        if (!WinUsb_GetCurrentAlternateSetting(iface, out byte alt) || !WinUsb_QueryInterfaceSettings(iface, alt, desc))
        {
            return 0;
        }
        for (byte p = 0; p < desc[4]; p++)
        {
            if (WinUsb_QueryPipe(iface, alt, p, info) && info[4] == pipe)
            {
                return BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(info + 6, 2));
            }
        }
        return 0;
    }

    public int Control(ulong setup, byte[] buffer, out uint got)
    {
        byte target = (byte)(setup >> 32);
        nint iface = (setup & 0x1F) == 1 && target < _interfaces.Count ? _interfaces[target] : FirstInterface;
        fixed (byte* b = buffer)
        {
            return WinUsb_ControlTransfer(iface, setup, b, (uint)buffer.Length, out got, 0) ? 0 : Marshal.GetLastPInvokeError();
        }
    }

    public int Read(nint iface, byte pipe, byte[] buffer, out uint got)
    {
        fixed (byte* b = buffer)
        {
            return WinUsb_ReadPipe(iface, pipe, b, (uint)buffer.Length, out got, 0) ? 0 : Marshal.GetLastPInvokeError();
        }
    }

    public int Write(nint iface, byte pipe, byte[] data, out uint got)
    {
        fixed (byte* b = data)
        {
            return WinUsb_WritePipe(iface, pipe, b, (uint)data.Length, out got, 0) ? 0 : Marshal.GetLastPInvokeError();
        }
    }

    public uint Speed
    {
        get
        {
            byte speed = 0;
            uint length = 1;
            return WinUsb_QueryDeviceInformation(FirstInterface, 1 /* DEVICE_SPEED */, ref length, &speed) && speed is >= 1 and <= 3 ? speed : 2u;
        }
    }

    public static void Abort(nint iface, byte pipe) => WinUsb_AbortPipe(iface, pipe);

    public static void Reset(nint iface, byte pipe) => WinUsb_ResetPipe(iface, pipe);

    public int SetAlternate(int interfaceIndex, byte alt)
    {
        if (interfaceIndex >= _interfaces.Count)
        {
            return 87;
        }
        if (!WinUsb_SetCurrentAlternateSetting(_interfaces[interfaceIndex], alt))
        {
            return Marshal.GetLastPInvokeError();
        }
        MapPipes();
        return 0;
    }

    public void Dispose()
    {
        for (int i = _interfaces.Count - 1; i >= 0; i--)
        {
            WinUsb_Free(_interfaces[i]);
        }
        _interfaces.Clear();
        _file.Dispose();
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_Initialize(SafeFileHandle file, out nint iface);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_Free(nint iface);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_GetAssociatedInterface(nint iface, byte index, out nint assoc);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_GetDescriptor(nint iface, byte type, byte index, ushort lang, byte* buffer, uint length, out uint got);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_GetCurrentAlternateSetting(nint iface, out byte alt);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_SetCurrentAlternateSetting(nint iface, byte alt);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_QueryInterfaceSettings(nint iface, byte alt, byte* descriptor9);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_QueryPipe(nint iface, byte alt, byte index, byte* pipeInfo12);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_ControlTransfer(nint iface, ulong setup, byte* buffer, uint length, out uint got, nint overlapped);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_ReadPipe(nint iface, byte pipe, byte* buffer, uint length, out uint got, nint overlapped);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_WritePipe(nint iface, byte pipe, byte* buffer, uint length, out uint got, nint overlapped);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_SetPowerPolicy(nint iface, uint type, uint length, byte* value);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_QueryDeviceInformation(nint iface, uint type, ref uint length, byte* value);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_AbortPipe(nint iface, byte pipe);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_ResetPipe(nint iface, byte pipe);
}

internal sealed unsafe partial class IsoPipe
{
    private const int Slots = 64;
    private const int SlotSize = 4096;
    private const int MaxPackets = 256;
    private const long TimeFrameToleranceMs = 1000;

    private readonly WinUsbDevice _device;
    private readonly byte _pipe;
    private readonly int _bytesPerInterval;
    private readonly nint _buffer;
    private readonly nint _descriptors;
    private readonly nint _registration;
    private readonly nint[] _overlapped = new nint[Slots];
    private readonly BlockingCollection<(Urb Urb, int Slot, long End)> _pending = new(Slots - 1);
    private readonly Action<Urb, int, IsoResult?> _done;
    private readonly Thread _completer;
    private readonly bool _continuousOut;
    private int _next;
    private long _urbs;
    private long _failed;
    private volatile bool _streaming;
    private volatile bool _closing;
    private bool? _timeFrames;
    private long _nextFrame;

    public IsoPipe(WinUsbDevice device, nint iface, byte pipe, Action<Urb, int, IsoResult?> done, bool continuousOut = false)
    {
        _device = device;
        _continuousOut = continuousOut;
        Interface = iface;
        _pipe = pipe;
        _done = done;
        _bytesPerInterval = WinUsbDevice.MaxBytesPerInterval(iface, pipe);
        if (_bytesPerInterval == 0)
        {
            throw new InvalidOperationException($"pipe 0x{pipe:X2} has no bandwidth in the current alternate setting");
        }
        _buffer = (nint)NativeMemory.Alloc(Slots * SlotSize);
        _descriptors = (nint)NativeMemory.Alloc(Slots * MaxPackets * 12);
        for (int i = 0; i < Slots; i++)
        {
            _overlapped[i] = (nint)NativeMemory.AllocZeroed(32);
            *(nint*)(_overlapped[i] + 24) = CreateEvent(0, true, false, 0);
        }
        if (!WinUsb_RegisterIsochBuffer(iface, pipe, _buffer, Slots * SlotSize, out _registration))
        {
            int error = Marshal.GetLastPInvokeError();
            Free();
            throw new Win32Exception(error);
        }
        Log.Info("usb", $"iso pipe 0x{pipe:X2} open, {_bytesPerInterval} bytes per interval");
        _completer = new Thread(Complete) { IsBackground = true, Name = $"iso {pipe:X2}", Priority = ThreadPriority.Highest };
        _completer.Start();
    }

    public nint Interface { get; }

    public void Submit(Urb u)
    {
        int slot = _next;
        _next = (_next + 1) % Slots;
        int length = u.In ? u.Packets * _bytesPerInterval : u.Data.Length;
        if (length > SlotSize || u.Packets > MaxPackets)
        {
            Log.Warn("usb", $"iso 0x{_pipe:X2} URB too large ({length} bytes, {u.Packets} packets)");
            _done(u, UsbIp.EOVERFLOW, null);
            return;
        }
        nint ov = _overlapped[slot];
        ResetEvent(*(nint*)(ov + 24));
        *(long*)ov = 0;
        *(long*)(ov + 8) = 0;
        u.Overlapped = ov;
        uint offset = (uint)(slot * SlotSize);
        long end = 0;
        if (!u.In)
        {
            Marshal.Copy(u.Data, 0, _buffer + (int)offset, length);
        }
        if (!u.In && !u.Internal)
        {
            end = FrameFor(u.StartFrame, NowFrame()) + u.Packets;
            _nextFrame = end;
        }
        bool continueStream = (u.In || _continuousOut) && _streaming;
        int error = Start(u, slot, offset, length, continueStream);
        if (error != 0 && continueStream)
        {
            error = Start(u, slot, offset, length, false);
        }
        if (error != 0)
        {
            Log.Warn("usb", $"iso 0x{_pipe:X2} submit failed, Win32 error {error}");
            _streaming = false;
            _done(u, UsbIp.EPROTO, null);
            return;
        }
        _streaming = true;
        u.Running = true;
        _pending.Add((u, slot, end));
    }

    private long FrameFor(uint asked, long now)
    {
        long nearest = now + unchecked((int)(asked - (uint)now));
        if (_timeFrames is null && asked != 0)
        {
            _timeFrames = Math.Abs(nearest - now) <= TimeFrameToleranceMs;
            if (_timeFrames == false)
            {
                Log.Warn("usb", $"iso pipe 0x{_pipe:X2}: start frame {asked} is not system time ({now} ms): URBs complete back to back");
            }
        }
        return _timeFrames == true && asked != 0 ? nearest : Math.Max(_nextFrame, now + 1);
    }

    public static long NowFrame()
    {
        QueryInterruptTimePrecise(out ulong time);
        return (long)(time / 10_000);
    }

    private void WaitForFrame(long frame)
    {
        while (!_closing)
        {
            long ms = frame - NowFrame();
            if (ms <= 0)
            {
                return;
            }
            Thread.Sleep((int)Math.Min(ms, 50));
        }
    }

    public void Cancel(Urb u)
    {
        if (u.Running && u.Overlapped != 0)
        {
            CancelIoEx(_device.File, u.Overlapped);
        }
    }

    public void Close()
    {
        _closing = true;
        WinUsbDevice.Abort(Interface, _pipe);
        _pending.CompleteAdding();
        if (_completer.Join(2000))
        {
            WinUsb_UnregisterIsochBuffer(_registration);
            Free();
        }
        Log.Info("usb", $"iso pipe 0x{_pipe:X2} closed: {_urbs} URBs ok, {_failed} failed");
    }

    private int Start(Urb u, int slot, uint offset, int length, bool continueStream)
    {
        bool ok = u.In
            ? WinUsb_ReadIsochPipeAsap(_registration, offset, (uint)length, continueStream, (uint)u.Packets, _descriptors + (slot * MaxPackets * 12), u.Overlapped)
            : WinUsb_WriteIsochPipeAsap(_registration, offset, (uint)length, continueStream, u.Overlapped);
        int error = ok ? 0 : Marshal.GetLastPInvokeError();
        return error == 997 /* ERROR_IO_PENDING */ ? 0 : error;
    }

    public static IsoResult OutResult(Urb u)
    {
        var actual = new int[u.Packets];
        for (int i = 0; i < u.Packets; i++)
        {
            actual[i] = (int)BinaryPrimitives.ReadUInt32BigEndian(u.IsoDescriptors.AsSpan((16 * i) + 4));
        }
        return new IsoResult([], new int[u.Packets], actual, new int[u.Packets]);
    }

    private void Complete()
    {
        foreach ((Urb u, int slot, long end) in _pending.GetConsumingEnumerable())
        {
            bool ok = WinUsb_GetOverlappedResult(Interface, u.Overlapped, out _, true);
            int error = ok ? 0 : Marshal.GetLastPInvokeError();
            u.Running = false;
            if (!ok)
            {
                if (error != WinUsbDevice.ErrorAborted && ++_failed <= 3)
                {
                    Log.Warn("usb", $"iso 0x{_pipe:X2} transfer failed, Win32 error {error}");
                }
                _streaming = false;
                _done(u, error == WinUsbDevice.ErrorAborted ? UsbIp.ECONNRESET : UsbIp.EPROTO, null);
                continue;
            }
            _urbs++;
            if (!u.In)
            {
                WaitForFrame(end);
                _done(u, 0, u.Internal ? null : OutResult(u));
                continue;
            }
            int n = u.Packets;
            var data = new byte[n * _bytesPerInterval];
            Marshal.Copy(_buffer + (slot * SlotSize), data, 0, data.Length);
            var offsets = new int[n];
            var actual = new int[n];
            var status = new int[n];
            int* d = (int*)(_descriptors + (slot * MaxPackets * 12));
            for (int i = 0; i < n; i++)
            {
                offsets[i] = d[3 * i];
                actual[i] = d[(3 * i) + 1];
                status[i] = d[(3 * i) + 2];
            }
            _done(u, 0, new IsoResult(data, offsets, actual, status));
        }
    }

    private void Free()
    {
        for (int i = 0; i < Slots; i++)
        {
            if (_overlapped[i] != 0)
            {
                CloseHandle(*(nint*)(_overlapped[i] + 24));
                NativeMemory.Free((void*)_overlapped[i]);
                _overlapped[i] = 0;
            }
        }
        NativeMemory.Free((void*)_buffer);
        NativeMemory.Free((void*)_descriptors);
    }

    [LibraryImport("kernelbase.dll")]
    private static partial void QueryInterruptTimePrecise(out ulong time);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_RegisterIsochBuffer(nint iface, byte pipe, nint buffer, int length, out nint registration);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_UnregisterIsochBuffer(nint registration);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_ReadIsochPipeAsap(nint registration, uint offset, uint length, [MarshalAs(UnmanagedType.Bool)] bool continueStream, uint packets, nint descriptors, nint overlapped);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_WriteIsochPipeAsap(nint registration, uint offset, uint length, [MarshalAs(UnmanagedType.Bool)] bool continueStream, nint overlapped);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinUsb_GetOverlappedResult(nint iface, nint overlapped, out uint got, [MarshalAs(UnmanagedType.Bool)] bool wait);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true)]
    private static partial nint CreateEvent(nint security, [MarshalAs(UnmanagedType.Bool)] bool manualReset, [MarshalAs(UnmanagedType.Bool)] bool initialState, nint name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ResetEvent(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CancelIoEx(SafeFileHandle file, nint overlapped);
}
