using System.Runtime.InteropServices;
using System.Text;

namespace WyvernCenter.Core.Features;

/// <summary>A global hotkey: RegisterHotKey's modifier flags and a virtual key.</summary>
public readonly record struct HotkeyCombo(uint Modifiers, int Key);

/// <summary>
/// Default hotkeys that don't get in the way of typing. Ctrl + Alt is the AltGr key, and many layouts type letters with
/// it: Polish and UK ó are Ctrl + Alt + O. With Shift added some of those keys still type (the capital Ó), so the default
/// moves to a function key there, which types nothing on any layout.
/// </summary>
public static class HotkeyDefaults
{
    public const uint Alt = 0x1, Ctrl = 0x2, Shift = 0x4;
    private const int F9 = 0x78, F10 = 0x79;

    /// <summary>The defaults up to 0.6.1: Ctrl + Alt + P (next profile) and Ctrl + Alt + O (overlay).</summary>
    public static readonly HotkeyCombo OldProfile = new(Ctrl | Alt, 'P'), OldOverlay = new(Ctrl | Alt, 'O');
    public static readonly HotkeyCombo Profile = new(Ctrl | Shift | Alt, 'P'), Overlay = new(Ctrl | Shift | Alt, 'O');
    private static readonly HotkeyCombo ProfileSpare = new(Ctrl | Shift | Alt, F9), OverlaySpare = new(Ctrl | Shift | Alt, F10);

    /// <summary>
    /// The hotkeys to use from now on. Only a default (old or new) that types a character on this keyboard is replaced;
    /// one that doesn't, or that the user chose, stays.
    /// </summary>
    /// <param name="types">What a combination types on this keyboard, or null.</param>
    public static (HotkeyCombo Profile, HotkeyCombo Overlay) Settle(HotkeyCombo profile, HotkeyCombo overlay, Func<HotkeyCombo, string?> types)
    {
        var p = Pick(profile, OldProfile, Profile, ProfileSpare, taken: overlay, types);
        return (p, Pick(overlay, OldOverlay, Overlay, OverlaySpare, taken: p, types));
    }

    private static HotkeyCombo Pick(HotkeyCombo now, HotkeyCombo old, HotkeyCombo fresh, HotkeyCombo spare, HotkeyCombo taken, Func<HotkeyCombo, string?> types)
    {
        if (now != old && now != fresh || types(now) is null) return now;
        return fresh != taken && types(fresh) is null ? fresh : spare != taken ? spare : now;
    }
}

/// <summary>What key combinations type on the keyboard layouts installed in Windows.</summary>
public static class KeyboardTyping
{
    /// <summary>The character <paramref name="combo"/> types on any installed layout; null when it types nothing (or Windows can't say).</summary>
    public static string? Types(HotkeyCombo combo)
    {
        const uint altGr = HotkeyDefaults.Ctrl | HotkeyDefaults.Alt;
        if ((combo.Modifiers & altGr) != altGr || (combo.Modifiers & ~(altGr | HotkeyDefaults.Shift)) != 0) return null; // only AltGr combinations type letters
        try
        {
            var layouts = new IntPtr[32];
            var count = GetKeyboardLayoutList(layouts.Length, layouts);
            var keys = new byte[256];
            foreach (var vk in new[] { 0x11, 0xA2, 0x12, 0xA5 }) keys[vk] = 0x80; // Ctrl + right Alt, as AltGr sends it
            if ((combo.Modifiers & HotkeyDefaults.Shift) != 0) keys[0x10] = keys[0xA0] = 0x80;
            foreach (var layout in layouts.Take(count))
            {
                var text = new StringBuilder(8);
                // Flag 4: leave the keyboard's own dead-key state alone. A negative result is a dead key (an accent).
                var n = ToUnicodeEx((uint)combo.Key, MapVirtualKeyEx((uint)combo.Key, 0, layout), keys, text, text.Capacity, 4, layout);
                if (n != 0 && text.Length > 0 && !char.IsControl(text[0])) return text.ToString(0, Math.Min(text.Length, Math.Abs(n)));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return null;
    }

    [DllImport("user32.dll")] private static extern int GetKeyboardLayoutList(int size, [Out] IntPtr[] list);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyEx(uint code, uint mapType, IntPtr layout);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint key, uint scanCode, byte[] keyState, StringBuilder text, int size, uint flags, IntPtr layout);
}
