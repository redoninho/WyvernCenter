using WyvernCenter.Core.Features;

namespace WyvernCenter.Tests;

/// <summary>The level test needs the CPU free of the profile's own limit, and the limit back afterwards.</summary>
public class CpuLimitLiftTests
{
    [Fact]
    public void ProfilesLimits_AreLifted_AndComeBack()
    {
        var cpu = new FakeCpuPower();
        cpu.SetBoost(CpuBoost.Off);
        cpu.SetMaxFrequency(1800);
        var lift = new CpuLimitLift(cpu);
        Assert.True(lift.Lift(new Profile { MaxClockMhz = 1800, Turbo = Turbo.Off }));
        Assert.Equal((0, CpuBoost.Aggressive), (cpu.MaxFrequency, cpu.Boost));
        lift.PutBack();
        Assert.False(lift.Active);
        Assert.Equal((1800, CpuBoost.Off), (cpu.MaxFrequency, cpu.Boost));
        cpu.SetMaxFrequency(2500); // whatever is set later stays: it is put back once
        lift.PutBack();
        Assert.Equal(2500, cpu.MaxFrequency);
    }

    [Fact]
    public void NoProfileOrNoLimit_TouchesNothing()
    {
        var cpu = new FakeCpuPower();
        var lift = new CpuLimitLift(cpu);
        Assert.False(lift.Lift(null)); // the power plan is the user's own
        Assert.False(lift.Lift(new Profile { MaxClockMhz = null, Turbo = Turbo.Aggressive }));
        Assert.Equal((-1, (CpuBoost?)null), (cpu.MaxFrequency, cpu.Boost));
    }

    [Fact]
    public void OriginalsThatCannotBeSaved_LeaveTheLimitOn()
    {
        var cpu = new FakeCpuPower { ThrowOnSave = true };
        var lift = new CpuLimitLift(cpu);
        Assert.Throws<IOException>(() => lift.Lift(new Profile { MaxClockMhz = 1800 }));
        Assert.False(lift.Active);
        Assert.Equal(-1, cpu.MaxFrequency);
    }

    [Fact]
    public void PutBackThatFails_IsTriedAgain()
    {
        var cpu = new FakeCpuPower();
        var lift = new CpuLimitLift(cpu);
        lift.Lift(new Profile { MaxClockMhz = 1800 });
        cpu.ThrowOnSave = true;
        Assert.Throws<IOException>(lift.PutBack);
        Assert.True(lift.Active);
        cpu.ThrowOnSave = false;
        lift.PutBack();
        Assert.Equal((false, 1800), (lift.Active, cpu.MaxFrequency));
    }
}
