using System.Runtime.InteropServices;

namespace WPods.Ui;

internal static unsafe partial class TrayMenu
{
    public const int Open = 1;
    public const int Startup = 2;
    public const int Quit = 3;

    private const uint MfString = 0x0000;
    private const uint MfChecked = 0x0008;
    private const uint MfSeparator = 0x0800;
    private const uint TpmLeftAlign = 0x0000;
    private const uint TpmRightAlign = 0x0008;
    private const uint TpmBottomAlign = 0x0020;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;
    private const int SmMenuDropAlignment = 40;
    private const int WmNull = 0x0000;
    private const nint SetPreferredAppModeOrdinal = 135;
    private const nint FlushMenuThemesOrdinal = 136;
    private const int AllowDark = 1;

    private static delegate* unmanaged<void> s_flushMenuThemes;

    public static void AllowDarkMode()
    {
        nint uxtheme = LoadLibrary("uxtheme.dll");
        if (uxtheme == 0)
        {
            return;
        }
        nint setPreferredAppMode = GetProcAddress(uxtheme, SetPreferredAppModeOrdinal);
        if (setPreferredAppMode != 0)
        {
            ((delegate* unmanaged<int, int>)setPreferredAppMode)(AllowDark);
        }
        s_flushMenuThemes = (delegate* unmanaged<void>)GetProcAddress(uxtheme, FlushMenuThemesOrdinal);
    }

    public static void FlushThemes()
    {
        if (s_flushMenuThemes != null)
        {
            s_flushMenuThemes();
        }
    }

    public static int Show(nint owner, string open, string startup, bool startupChecked, string quit)
    {
        nint menu = CreatePopupMenu();
        try
        {
            AppendMenu(menu, MfString, Open, open);
            AppendMenu(menu, MfString | (startupChecked ? MfChecked : 0), Startup, startup);
            AppendMenu(menu, MfSeparator, 0, null);
            AppendMenu(menu, MfString, Quit, quit);
            SetMenuDefaultItem(menu, Open, 0);
            GetCursorPos(out long cursor);
            int x = (int)cursor;
            int y = (int)(cursor >> 32);
            uint align = GetSystemMetrics(SmMenuDropAlignment) != 0 ? TpmRightAlign : TpmLeftAlign;
            NativeUi.SetForegroundWindow(owner);
            int command = TrackPopupMenuEx(menu, align | TpmBottomAlign | TpmRightButton | TpmReturnCmd, x, y, owner, 0);
            PostMessage(owner, WmNull, 0, 0);
            return command;
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "LoadLibraryW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint LoadLibrary(string name);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetProcAddress(nint module, nint ordinal);

    [LibraryImport("user32.dll")]
    private static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(nint menu);

    [LibraryImport("user32.dll", EntryPoint = "AppendMenuW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenu(nint menu, uint flags, nint id, string? text);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetMenuDefaultItem(nint menu, uint item, uint byPosition);

    [LibraryImport("user32.dll")]
    private static partial int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint owner, nint parameters);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint hwnd, int msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out long point);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);
}
