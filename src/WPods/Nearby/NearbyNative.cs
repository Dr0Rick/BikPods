using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace WPods.Nearby;

internal static unsafe partial class NearbyNative
{
    [LibraryImport("wpods_native.dll")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    public static partial int wpn_ble_start(delegate* unmanaged[Stdcall]<nint, ulong, byte, short, byte*, uint, void> callback, nint context);

    [LibraryImport("wpods_native.dll")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    public static partial void wpn_ble_stop();

    [LibraryImport("wpods_native.dll")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    public static partial int wpn_bt_connect_audio(ulong btAddress);
}
