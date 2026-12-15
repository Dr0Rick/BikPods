using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using WPods.Core;
using Timer = System.Threading.Timer;

namespace WPods.Audio;

internal enum CaptureState
{
    Idle,
    Capturing,
    Unavailable,
}

internal sealed class VirtualMic
{
    private const int MaxPcmBytes = 65536;
    private const int MaxBackoffShift = 6;

    private readonly Action<CaptureState> _stateChanged;
    private readonly Lock _lock = new();
    private readonly Timer _reopen;
    private readonly byte[] _pcmMessage = new byte[1 + 8 + MaxPcmBytes];
    private NamedPipeClientStream? _pipe;
    private byte[]? _device;
    private CaptureState? _state;
    private int _failures;

    public VirtualMic(Action<CaptureState> stateChanged)
    {
        _stateChanged = stateChanged;
        _reopen = new Timer(static s => ((VirtualMic)s!).Connect(), this, Timeout.Infinite, Timeout.Infinite);
        _pcmMessage[0] = ServicePipes.MicPcm;
    }

    public void Open() => ThreadPool.QueueUserWorkItem(static s => ((VirtualMic)s!).Connect(), this);

    public void SetDevice(ulong address, string name, bool reported, bool hdVoice)
    {
        byte[] message = new byte[10 + Encoding.UTF8.GetByteCount(name)];
        message[0] = ServicePipes.MicDevice;
        BinaryPrimitives.WriteUInt64LittleEndian(message.AsSpan(1), address);
        message[9] = (byte)((reported ? ServicePipes.MicNameReported : 0) | (hdVoice ? ServicePipes.MicHdVoice : 0));
        Encoding.UTF8.GetBytes(name, message.AsSpan(10));
        lock (_lock)
        {
            if (_device is not null && message.AsSpan().SequenceEqual(_device))
            {
                return;
            }
            Log.Info("vmic", $"device {Mac.Format(address)} \"{name}\"{(hdVoice ? " (HD voice)" : "")}");
            _device = message;
            if (_pipe is { } pipe)
            {
                SendLocked(pipe, message, "device");
            }
        }
    }

    public void ClearDevice() => SetDevice(0, "", reported: false, hdVoice: false);

    public void Write(ReadOnlySpan<short> pcm, long position)
    {
        lock (_lock)
        {
            if (_pipe is not { } pipe)
            {
                return;
            }
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(pcm);
            BinaryPrimitives.WriteInt64LittleEndian(_pcmMessage.AsSpan(1), position);
            bytes.CopyTo(_pcmMessage.AsSpan(9));
            SendLocked(pipe, _pcmMessage.AsSpan(0, 9 + bytes.Length), "PCM");
        }
    }

    private void Connect()
    {
        NamedPipeClientStream? pipe = ServicePipes.Connect(ServicePipes.MicPipe, out int error);
        lock (_lock)
        {
            if (pipe is null)
            {
                Log.Warn("vmic", $"open failed, Win32 error {error}");
                ScheduleReopenLocked();
                SetStateLocked(CaptureState.Unavailable);
                return;
            }
            Log.Info("vmic", "opened");
            _pipe = pipe;
            if (_device is { } device)
            {
                SendLocked(pipe, device, "device");
            }
            if (_pipe != pipe)
            {
                return;
            }
        }
        _ = ReadLoopAsync(pipe);
    }

    private async Task ReadLoopAsync(NamedPipeClientStream pipe)
    {
        byte[] buffer = new byte[16];
        string reason;
        try
        {
            while (true)
            {
                int count = await pipe.ReadAsync(buffer).ConfigureAwait(false);
                if (count == 0)
                {
                    reason = "pipe closed by the service";
                    break;
                }
                if (buffer[0] != ServicePipes.MicCapture || count < 2)
                {
                    Log.Warn("vmic", $"unknown message kind 0x{buffer[0]:X2} ({count} bytes), ignored");
                    continue;
                }
                lock (_lock)
                {
                    if (_pipe != pipe)
                    {
                        return;
                    }
                    _failures = 0;
                    SetStateLocked(buffer[1] != 0 ? CaptureState.Capturing : CaptureState.Idle);
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            reason = $"read failed: 0x{e.HResult:X8} {e.Message}";
        }
        lock (_lock)
        {
            if (_pipe == pipe)
            {
                Log.Warn("vmic", $"capture state {reason}; closing");
                CloseLocked();
            }
        }
    }

    private void SendLocked(NamedPipeClientStream pipe, ReadOnlySpan<byte> message, string what)
    {
        try
        {
            pipe.Write(message);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Log.Warn("vmic", $"{what} write failed: 0x{e.HResult:X8} {e.Message}; closing");
            CloseLocked();
        }
    }

    private void CloseLocked()
    {
        _pipe!.Dispose();
        _pipe = null;
        ScheduleReopenLocked();
        SetStateLocked(CaptureState.Unavailable);
    }

    private void SetStateLocked(CaptureState state)
    {
        if (_state == state)
        {
            return;
        }
        Log.Info("vmic", $"capture state {_state?.ToString() ?? "unknown"} -> {state}");
        _state = state;
        _stateChanged(state);
    }

    private void ScheduleReopenLocked()
    {
        Log.Info("vmic", $"reopen in {1000 << _failures} ms");
        _reopen.Change(1000 << _failures, Timeout.Infinite);
        _failures = Math.Min(_failures + 1, MaxBackoffShift);
    }
}
