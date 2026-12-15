using System.Runtime.InteropServices;

namespace WPods.Ui;

internal sealed class HostWindow : NativeWindow, IDisposable
{
    public const int PopupHotKeyId = 1;

    private const uint VkA = 0x41;
    private const int SpiSetWorkArea = 0x002F;

    private readonly Action _colorsChanged;
    private readonly Action _displayChanged;
    private readonly Action<int> _hotKey;
    private readonly HashSet<int> _registered = [];

    public HostWindow(Action colorsChanged, Action displayChanged, Action<int> hotKey)
    {
        _colorsChanged = colorsChanged;
        _displayChanged = displayChanged;
        _hotKey = hotKey;
        CreateHandle(new CreateParams { Caption = Brand.Name, Style = NativeUi.WsPopup, ExStyle = NativeUi.WsExToolWindow });
    }

    public void SetHotKey(bool enabled)
    {
        if (enabled)
        {
            Register(PopupHotKeyId, NativeUi.ModWin | NativeUi.ModShift, VkA);
        }
        else
        {
            Unregister(PopupHotKeyId);
        }
    }

    public bool Register(int id, uint modifiers, uint vk)
    {
        if (_registered.Contains(id))
        {
            return true;
        }
        if (!NativeUi.RegisterHotKey(Handle, id, modifiers | NativeUi.ModNoRepeat, vk))
        {
            return false;
        }
        _registered.Add(id);
        return true;
    }

    public void Unregister(int id)
    {
        if (_registered.Remove(id))
        {
            NativeUi.UnregisterHotKey(Handle, id);
        }
    }

    public void Dispose()
    {
        foreach (int id in _registered)
        {
            NativeUi.UnregisterHotKey(Handle, id);
        }
        _registered.Clear();
        DestroyHandle();
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case NativeUi.WmSettingChange when m.WParam == SpiSetWorkArea:
            case NativeUi.WmDisplayChange:
            case NativeUi.WmDpiChanged:
                _displayChanged();
                break;
            case NativeUi.WmSettingChange when m.LParam != 0 && Marshal.PtrToStringUni(m.LParam) == "ImmersiveColorSet":
            case NativeUi.WmDwmColorizationColorChanged:
                _colorsChanged();
                break;
            case NativeUi.WmHotKey:
                _hotKey((int)m.WParam);
                break;
        }
        base.WndProc(ref m);
    }
}
