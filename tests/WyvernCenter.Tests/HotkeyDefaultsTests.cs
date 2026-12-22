using WyvernCenter.Core.Features;

namespace WyvernCenter.Tests;

public class HotkeyDefaultsTests
{
    private const uint CtrlAlt = HotkeyDefaults.Ctrl | HotkeyDefaults.Alt, CtrlAltShift = CtrlAlt | HotkeyDefaults.Shift;

    private static string? Us(HotkeyCombo c) => null;
    /// <summary>Polish and UK: AltGr + O is ó, with Shift Ó; P types nothing.</summary>
    private static string? Polish(HotkeyCombo c) => (c.Modifiers & CtrlAlt) == CtrlAlt && c.Key == 'O' ? "ó" : null;
    private static string? UsInternational(HotkeyCombo c) => (c.Modifiers & CtrlAlt) == CtrlAlt && c.Key is 'O' or 'P' ? "ö" : null;

    [Fact]
    public void OldDefaultsStayWhereTheyTypeNothing() =>
        Assert.Equal((HotkeyDefaults.OldProfile, HotkeyDefaults.OldOverlay),
            HotkeyDefaults.Settle(HotkeyDefaults.OldProfile, HotkeyDefaults.OldOverlay, Us));

    [Fact]
    public void OnlyTheKeyThatTypesALetterMoves()
    {
        var (profile, overlay) = HotkeyDefaults.Settle(HotkeyDefaults.OldProfile, HotkeyDefaults.OldOverlay, Polish);
        Assert.Equal(HotkeyDefaults.OldProfile, profile);
        Assert.Null(Polish(overlay)); // not Ctrl + Alt + Shift + O: that types the capital Ó
        Assert.Equal(new HotkeyCombo(CtrlAltShift, 0x79), overlay);
    }

    [Fact]
    public void NewInstallationNeverStartsWithAKeyThatTypes()
    {
        var (profile, overlay) = HotkeyDefaults.Settle(HotkeyDefaults.Profile, HotkeyDefaults.Overlay, UsInternational);
        Assert.Null(UsInternational(profile));
        Assert.Null(UsInternational(overlay));
        Assert.NotEqual(profile, overlay);
    }

    [Fact]
    public void KeysTheUserChoseAreNeverChanged()
    {
        var mine = new HotkeyCombo(CtrlAlt, 'E');
        Assert.Equal((mine, HotkeyDefaults.Overlay), HotkeyDefaults.Settle(mine, HotkeyDefaults.OldOverlay,
            c => c == mine || c == HotkeyDefaults.OldOverlay ? "é" : null));
    }

    [Fact]
    public void NeverMovesOntoTheOtherHotkey()
    {
        var spare = new HotkeyCombo(CtrlAltShift, 0x79);
        var (profile, overlay) = HotkeyDefaults.Settle(spare, HotkeyDefaults.OldOverlay, Polish);
        Assert.Equal(spare, profile);
        Assert.NotEqual(profile, overlay);
    }

    [Fact]
    public void OnlyAltGrCombinationsAreAskedAbout()
    {
        Assert.Null(KeyboardTyping.Types(new HotkeyCombo(HotkeyDefaults.Ctrl, 'O')));
        Assert.Null(KeyboardTyping.Types(new HotkeyCombo(CtrlAltShift, 0x79))); // function keys type nothing on any layout
    }
}
