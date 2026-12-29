namespace WyvernCenter.Core.Features;

/// <summary>
/// Takes the CPU limit of the profile in use (clock cap, turbo off) out of the power plan while the check measures an
/// MSI level: under a low cap every level gives the same power. Only for a limit Wyvern set itself; without a profile the
/// power plan is the user's own. If the laptop goes down meanwhile, the next start sets the profile again, limit included.
/// Hardware thread.
/// </summary>
public sealed class CpuLimitLift
{
    /// <summary>In the level step's notes when the limit was out of the way.</summary>
    public const string Note = "the profile's CPU limit was off during the test";

    private readonly ICpuPower _cpu;
    private Profile? _profile;

    public CpuLimitLift(ICpuPower cpu) => _cpu = cpu;

    public bool Active => _profile is not null;
    /// <summary>The lifted limit in MHz; 0 = none.</summary>
    public int CapMhz => CpuClock.For(_profile?.MaxClockMhz, frequencyCapWorks: true).FreqMaxMhz;

    /// <returns>True when a limit was lifted.</returns>
    public bool Lift(Profile? profile)
    {
        if (Active) return true;
        if (profile is null || profile.MaxClockMhz is null && profile.Turbo != Turbo.Off) return false;
        _cpu.SaveOriginalsIfMissing(); // fail closed, like the applier
        _profile = profile; // before the first write, so that a half-done lift is put back too
        _cpu.SetBoost(CpuBoost.Aggressive);
        _cpu.SetMaxFrequency(0);
        return true;
    }

    /// <summary>Sets the profile's own limit again; stays <see cref="Active"/> when that fails, to be tried again.</summary>
    public void PutBack()
    {
        if (_profile is not { } p) return;
        _cpu.SaveOriginalsIfMissing(); // the user may have switched to a plan Wyvern hasn't written to yet
        _cpu.SetMaxFrequency(CapMhz);
        _cpu.SetBoost(Profile.BoostFor(p.Turbo));
        _profile = null;
    }
}
