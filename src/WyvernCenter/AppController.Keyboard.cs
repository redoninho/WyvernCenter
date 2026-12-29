using System.Diagnostics;
using WyvernCenter.Core.Keyboard;
using WyvernCenter.Core.Safety;

namespace WyvernCenter;

/// <summary>What the user picked for an RGB keyboard. Not there until they pick something: until then nothing is sent.</summary>
public sealed class KeyboardLightChoice
{
    /// <summary>"#RRGGBB": one for the whole keyboard, or one per zone from left to right.</summary>
    public string[] Colors { get; set; } = Array.Empty<string>();
    /// <summary>0 off to 3 high.</summary>
    public int Level { get; set; } = 3;

    /// <summary>One colour per zone; white where the settings file has none that can be read.</summary>
    public LightColor[] For(int zones)
    {
        var all = (Colors ?? Array.Empty<string>()).Select(c => Parse(c) ?? LightColor.White).DefaultIfEmpty(LightColor.White).ToArray();
        return all.Length == zones ? all : Enumerable.Repeat(all[0], zones).ToArray();
    }

    public static LightColor? Parse(string? text) => text?.Trim().TrimStart('#') is { Length: 6 } code
        && int.TryParse(code, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var v)
        ? new LightColor((byte)(v >> 16), (byte)(v >> 8), (byte)v) : null;
}

/// <summary>
/// The keyboard light. Two ways: the firmware's level (single-colour keyboards) and, where one is found, the RGB
/// keyboard's own chip. A laptop whose firmware level may work keeps it until the user picks a colour; only then, or
/// once the firmware level is known not to work, do the brightness buttons go to the chip.
/// </summary>
public sealed partial class AppController
{
    private readonly KeyboardLights lights;
    private readonly SideWork lightWork = new(); // a keyboard that hangs must never hold up the fans
    private volatile bool lightWanted; // after sleep: the chip may have lost the colour

    private static bool SteelSeriesAppRuns() => new[] { "SteelSeriesGG", "SteelSeriesEngine", "SteelSeriesEngine3" }.Any(name =>
    {
        var all = Process.GetProcessesByName(name);
        foreach (var p in all) p.Dispose();
        return all.Length > 0;
    });

    /// <summary>An RGB keyboard Wyvern can control was found, and changes are allowed.</summary>
    public bool KeyboardColors => lights.Chip is not null && !Ec.ReadOnlyMode;
    /// <summary>The old 3-zone keyboards only have eight colours of their own.</summary>
    public bool KeyboardAnyColor => lights.Chip?.Protocol is not (null or LightProtocol.ThreeZone);
    /// <summary>The keyboard can go back to the lighting saved in it.</summary>
    public bool KeyboardCanGoBack => lights.Chip?.Protocol is { } p && LightReports.BackToSaved(p).Count > 0;
    /// <summary>One colour per zone; white before anything was picked.</summary>
    public LightColor[] KeyboardZoneColors => (Settings.KeyboardLight ?? new()).For(lights.Chip?.Protocol is { } p ? LightReports.ZoneCount(p) : 1);
    /// <summary>The brightness Wyvern set, 0 to 3; else the firmware's; null when unknown.</summary>
    public int? KeyboardLevel => Settings.KeyboardLight?.Level ?? BacklightLevel;
    /// <summary>Why the last change didn't reach the keyboard; null when it did.</summary>
    public string? KeyboardProblem { get; private set; }

    /// <summary>Also where changes are switched off.</summary>
    public bool KeyboardChipFound => lights.Chip is not null;

    private Form? keyboardForm;

    public void ShowKeyboard()
    {
        if (keyboardForm is KeyboardNoteForm && KeyboardColors) keyboardForm.Close(); // the keyboard was found meanwhile
        if (keyboardForm is null || keyboardForm.IsDisposed) keyboardForm = KeyboardColors ? new KeyboardForm(this) : new KeyboardNoteForm(this);
        Present(keyboardForm);
    }

    private bool FirmwareLight => KeyboardLightFits && Ec.IsAvailable("kbdBacklight");
    private bool LightThroughChip => KeyboardColors && (Settings.KeyboardLight is not null || !FirmwareLight);
    /// <summary>The brightness buttons do something here.</summary>
    public bool BacklightAvailable => FirmwareLight || KeyboardColors;
    /// <summary>0 to 3; null when unknown.</summary>
    public int? BacklightLevel => LightThroughChip ? Settings.KeyboardLight?.Level : Cached("kbdBacklight");

    public void SetBacklight(int level)
    {
        if (LightThroughChip) SetKeyboardLight(KeyboardZoneColors, level);
        else SetSetting("kbdBacklight", level, "Backlight");
    }

    /// <param name="colors">One per zone.</param>
    public void SetKeyboardLight(IReadOnlyList<LightColor> colors, int level)
    {
        if (!KeyboardColors) return;
        StopCheck("you changed the keyboard light");
        RunHw("Keyboard light", () =>
        {
            var results = new List<SetResult>();
            // Where both ways exist they go together, or a low firmware level would keep the chip's colour dark.
            if (FirmwareLight && Ec.TryGet("kbdBacklight") != level) results.Add(Ec.Set("kbdBacklight", level));
            var chip = SendLight(colors, level);
            results.Add(chip);
            if (chip.Ok)
                Post(() =>
                {
                    Settings.KeyboardLight = new KeyboardLightChoice { Colors = colors.Select(c => c.ToString()).ToArray(), Level = level };
                    Settings.Save();
                });
            return results;
        });
    }

    /// <summary>Forgets the colours; the keyboard goes back to its saved lighting where it can.</summary>
    public void ForgetKeyboardLight()
    {
        if (Settings.KeyboardLight is null) return;
        Settings.KeyboardLight = null;
        Settings.Save();
        RunHw("Keyboard light", () => new[] { LightResult(lightWork.Run(lights.BackToSaved)) });
    }

    /// <summary>Hardware queue.</summary>
    private SetResult SendLight(IReadOnlyList<LightColor> colors, int level) => LightResult(lightWork.Run(() => lights.Set(colors, level)));

    private SetResult LightResult(string? problem)
    {
        log.Append($"keyboard light: {problem ?? lights.Last}");
        KeyboardProblem = problem;
        return new SetResult("keyboard light", problem is null ? SetOutcome.Ok : SetOutcome.Failed, problem ?? "done");
    }

    /// <summary>Start-up: looks for a chip (reads descriptions only) and shows the user's own colour again if they picked one.</summary>
    private void StartKeyboardLight() => Task.Run(() =>
    {
        // Off the hardware queue: starting up, the fans and the profile come first whatever the USB devices do.
        if (lightWork.Run(() => lights.Find() is null ? "none" : null) is not null) return;
        log.Append("keyboard light: found " + lights.Chip);
        Notify(); // its brightness buttons may work now
        if (Settings.KeyboardLight is not null && !quitting) QueueKeyboardLight();
    });

    private void QueueKeyboardLight() => hw.TryEnqueueOnce("keyboard light", () => { if (ReapplyKeyboardLight()) lightWanted = false; });

    /// <summary>Hardware queue: at start-up and after sleep; nothing where the user never picked a colour.</summary>
    /// <returns>False when it should be tried again.</returns>
    private bool ReapplyKeyboardLight() =>
        Ec.ReadOnlyMode || Settings.KeyboardLight is not { } choice || SendLight(KeyboardZoneColors, choice.Level).Ok;
}
