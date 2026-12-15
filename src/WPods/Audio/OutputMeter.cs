using System.Runtime.InteropServices;

namespace WPods.Audio;

/// <summary>The level playing now on Windows' default output, whichever device that is.</summary>
internal static class OutputMeter
{
    private const int ERender = 0;
    private const int EMultimedia = 1;
    private const int ClsCtxAll = 0x17;

    /// <summary>Peak 0..1 of the last audio period; 0 without an output. Call from a thread-pool (MTA) thread.</summary>
    public static float Peak()
    {
        object? enumerator = null;
        IMMDevice? device = null;
        object? meter = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            if (((IMMDeviceEnumerator)enumerator).GetDefaultAudioEndpoint(ERender, EMultimedia, out device) < 0)
            {
                return 0;
            }
            Guid iid = typeof(IAudioMeterInformation).GUID;
            return device.Activate(ref iid, ClsCtxAll, 0, out meter) >= 0
                && ((IAudioMeterInformation)meter).GetPeakValue(out float peak) >= 0 ? peak : 0;
        }
        catch (COMException)
        {
            // The output went away between the calls.
            return 0;
        }
        finally
        {
            Release(meter);
            Release(device);
            Release(enumerator);
        }
    }

    private static void Release(object? o)
    {
        if (o is not null)
        {
            Marshal.FinalReleaseComObject(o);
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out nint devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, nint parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float peak);
    }
}
