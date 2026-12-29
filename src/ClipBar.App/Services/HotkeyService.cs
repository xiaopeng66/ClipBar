using ClipBar.App.Localization;
using System.Windows.Input;
using System.Windows.Interop;
using ClipBar.App.Platform;

namespace ClipBar.App.Services;

public sealed class HotkeyService : IDisposable
{
    private const int HotkeyId = 0x4C11;
    private readonly HwndSource? _source;
    private readonly Func<uint, uint, bool> _register;
    private readonly Action _unregister;
    private (uint Modifiers, uint Key)? _registered;
    private bool _disposed;

    public HotkeyService()
    {
        var parameters = new HwndSourceParameters("ClipBar.Hotkey")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = new IntPtr(-3),
        };
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);
        _register = (modifiers, key) => NativeMethods.RegisterHotKey(_source.Handle, HotkeyId, modifiers, key);
        _unregister = () => NativeMethods.UnregisterHotKey(_source.Handle, HotkeyId);
    }

    internal HotkeyService(Func<uint, uint, bool> register, Action unregister)
    {
        _register = register;
        _unregister = unregister;
    }

    public event Action? Pressed;

    private bool RegisterCombo((uint Modifiers, uint Key) combo)
    {
        if (!_register(combo.Modifiers | NativeMethods.ModNoRepeat, combo.Key)) return false;
        _registered = combo;
        return true;
    }

    public bool Register(string hotkey, out string error)
    {
        // Validate first: the old code called Unregister() before TryParse, so a typo or an
        // already-occupied combo left the app with no hotkey at all and no way back except a
        // restart. Parse before touching the live registration.
        if (!TryParse(hotkey, out var modifiers, out var virtualKey, out error))
        {
            return false;
        }

        var combo = (modifiers, virtualKey);
        if (_registered == combo)
        {
            return true;
        }

        // Release the old combo and bind the new one; if the new one is refused, re-bind the
        // previous combo so a rejected change never leaves the app without a working hotkey.
        var previous = _registered;
        Unregister();

        if (RegisterCombo(combo))
        {
            return true;
        }

        var code = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        error = code == 1409
            ? L.Get("Hotkey.Occupied")
            : L.Format("Hotkey.RegisterFailed", code);

        if (previous is { } original) RegisterCombo(original);
        return false;
    }

    public void Unregister()
    {
        if (_registered is not null)
        {
            _unregister();
            _registered = null;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            Pressed?.Invoke();
        }

        return IntPtr.Zero;
    }

    public static bool TryParse(string hotkey, out uint modifiers, out uint virtualKey, out string error)
    {
        modifiers = 0;
        virtualKey = 0;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(hotkey))
        {
            error = L.Get("Hotkey.Empty");
            return false;
        }

        var parts = hotkey.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            error = L.Get("Hotkey.ModifierRequired");
            return false;
        }

        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "win":
                case "windows":
                case "super":
                    modifiers |= NativeMethods.ModWin;
                    break;
                case "ctrl":
                case "control":
                    modifiers |= NativeMethods.ModControl;
                    break;
                case "alt":
                    modifiers |= NativeMethods.ModAlt;
                    break;
                case "shift":
                    modifiers |= NativeMethods.ModShift;
                    break;
                default:
                    error = L.Format("Hotkey.UnknownModifier", parts[i]);
                    return false;
            }
        }

        var keyName = parts[^1];
        Key key;
        if (keyName.Length == 1 && char.IsAsciiDigit(keyName[0]))
        {
            key = Key.D0 + (keyName[0] - '0');
        }
        else if (!char.IsAsciiLetter(keyName[0]) || keyName.Contains(',') || !Enum.TryParse(keyName, ignoreCase: true, out key))
        {
            error = L.Format("Hotkey.UnknownKey", keyName);
            return false;
        }

        virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey == 0)
        {
            error = L.Format("Hotkey.UnsupportedKey", keyName);
            return false;
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Unregister();
        _source?.Dispose();
    }
}
