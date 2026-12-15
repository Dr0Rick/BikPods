using System.ComponentModel;

namespace WPods.Core;

internal static unsafe class HandsFree
{
    private static readonly Guid Service = new("0000111E-0000-1000-8000-00805F9B34FB");

    public static void SetEnabled(ulong address, bool enabled, Action? changing = null)
    {
        if (!Native.TryFindPairedDevice(address, out nint radio, out Native.BluetoothDeviceInfo device))
        {
            throw new InvalidOperationException("Windows could not find this paired AirPods device on any Bluetooth radio.");
        }
        try
        {
            if (TryIsEnabled(radio, device, out bool current, out _) && current == enabled)
            {
                return;
            }
            changing?.Invoke();
            uint result = Native.BluetoothSetServiceState(radio, device, Service, enabled ? 1u : 0u);
            if (result is Native.ErrorSuccess or Native.EInvalidArg)
            {
                return;
            }
            if (result == Native.ErrorInvalidParameter && TryIsEnabled(radio, device, out current, out _) && current == enabled)
            {
                return;
            }
            uint queryResult = 0;
            if (!enabled && TryIsEnabled(radio, device, out current, out queryResult) && !current)
            {
                return;
            }
            string details = enabled ? string.Empty : $" Profile-state query returned 0x{queryResult:X8}.";
            throw new Win32Exception(unchecked((int)result),
                $"Windows could not {(enabled ? "enable" : "disable")} Hands-Free Telephony for this device.{details}");
        }
        finally
        {
            Native.CloseHandle(radio);
        }
    }

    public static bool IsEnabled(ulong address)
    {
        if (!Native.TryFindPairedDevice(address, out nint radio, out Native.BluetoothDeviceInfo device))
        {
            return false;
        }
        try
        {
            return TryIsEnabled(radio, device, out bool enabled, out _) && enabled;
        }
        finally
        {
            Native.CloseHandle(radio);
        }
    }

    private static bool TryIsEnabled(nint radio, in Native.BluetoothDeviceInfo device, out bool enabled, out uint result)
    {
        enabled = false;
        uint count = 0;
        result = Native.BluetoothEnumerateInstalledServices(radio, device, ref count, null);
        if (result == Native.ErrorNotFound)
        {
            return true;
        }
        if (result is not (Native.ErrorSuccess or Native.ErrorMoreData))
        {
            return false;
        }
        if (count == 0)
        {
            return result == Native.ErrorSuccess;
        }
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Guid[] services = new Guid[count];
            uint capacity = count;
            fixed (Guid* p = services)
            {
                result = Native.BluetoothEnumerateInstalledServices(radio, device, ref capacity, p);
            }
            if (result == Native.ErrorNotFound)
            {
                return true;
            }
            if (result == Native.ErrorMoreData)
            {
                count = capacity > count ? capacity : count + 1;
                continue;
            }
            if (result != Native.ErrorSuccess)
            {
                return false;
            }
            enabled = services.AsSpan(0, (int)Math.Min(capacity, count)).Contains(Service);
            return true;
        }
        return false;
    }
}
