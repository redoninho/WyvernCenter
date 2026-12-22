using WyvernCenter.Core.Features;

namespace WyvernCenter;

/// <summary>Hotkeys that would block typing a letter: moved once if they are still the defaults, warned about if chosen.</summary>
public sealed partial class AppController
{
    private HotkeyCombo ProfileCombo => new(Settings.HotkeyModifiers, Settings.HotkeyKey);
    private HotkeyCombo OverlayCombo => new(Settings.OverlayHotkeyModifiers, Settings.OverlayHotkeyKey);

    /// <summary>Once per installation, before the hotkeys are registered.</summary>
    private void SettleHotkeys()
    {
        if (Settings.HotkeysSettled) return;
        var (oldProfile, oldOverlay) = (ProfileCombo, OverlayCombo);
        var (profile, overlay) = HotkeyDefaults.Settle(oldProfile, oldOverlay, KeyboardTyping.Types);
        (Settings.HotkeyModifiers, Settings.HotkeyKey) = (profile.Modifiers, profile.Key);
        (Settings.OverlayHotkeyModifiers, Settings.OverlayHotkeyKey) = (overlay.Modifiers, overlay.Key);
        // Said only to someone who had the old keys; on a new installation there is nothing to unlearn.
        Settings.ProfileHotkeyMoved = profile != oldProfile && oldProfile == HotkeyDefaults.OldProfile;
        Settings.OverlayHotkeyMoved = overlay != oldOverlay && oldOverlay == HotkeyDefaults.OldOverlay;
        Settings.HotkeysSettled = true;
        Settings.Save();

        var moved = new List<string>();
        if (Settings.ProfileHotkeyMoved) moved.Add($"Next profile is now {HotkeyText}.");
        if (Settings.OverlayHotkeyMoved) moved.Add($"The overlay is now {OverlayHotkeyText}.");
        if (moved.Count == 0) return;
        var text = string.Join(" ", moved) + " The old keys blocked typing a letter on your keyboard. You can change them in Settings.";
        Status = text;
        Post(() => { tray.ShowBalloonTip(10000, "Hotkey changed", text, ToolTipIcon.Info); });
    }

    /// <summary>One line for Settings about a hotkey: it was moved, or it blocks typing a character. Null when all is well.</summary>
    public (string Text, bool Warn)? HotkeyNote(bool overlay)
    {
        if (KeyboardTyping.Types(overlay ? OverlayCombo : ProfileCombo) is { } typed) return ($"These keys type {typed} on your keyboard: pick others.", true);
        return (overlay ? Settings.OverlayHotkeyMoved : Settings.ProfileHotkeyMoved) ? ("New keys: the old ones blocked typing a letter.", false) : null;
    }

    /// <summary>The user has seen the note in Settings (or picked their own keys).</summary>
    public void HotkeyNoteSeen()
    {
        if (!Settings.ProfileHotkeyMoved && !Settings.OverlayHotkeyMoved) return;
        Settings.ProfileHotkeyMoved = Settings.OverlayHotkeyMoved = false;
        Settings.Save();
    }
}
