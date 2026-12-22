using System.Management;
using System.Runtime.Intrinsics.X86;
using WyvernCenter.Core.Features;

namespace WyvernCenter.Core.Monitoring;

/// <summary>Finds this machine's CPU and GPU ranges (no driver): CPUID, Windows, and NVIDIA's NVML.</summary>
public static class HardwareDetect
{
    /// <summary>
    /// Base and top (turbo) MHz from CPUID leaf 0x16 (Intel since 6th gen); null where it isn't reported. Asked on every
    /// core: on a CPU with fast and slow cores each kind may answer for itself.
    /// </summary>
    public static (int BaseMhz, int MaxMhz)? CpuFromCpuid()
    {
        var all = new List<(int, int)?>();
        // Its own thread: moving it from core to core ends with it.
        var asker = new Thread(() =>
        {
            for (var core = 0; core < Math.Min(Environment.ProcessorCount, 64); core++)
                if (SetThreadAffinityMask(GetCurrentThread(), (nuint)1 << core) != 0) all.Add(CpuidOnThisCore());
        }) { IsBackground = true };
        asker.Start();
        asker.Join();
        return Fastest(all) ?? CpuidOnThisCore();
    }

    /// <summary>The answer with the highest top speed.</summary>
    public static (int BaseMhz, int MaxMhz)? Fastest(IEnumerable<(int BaseMhz, int MaxMhz)?> cores) => cores.Where(c => c is not null).MaxBy(c => c!.Value.MaxMhz);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern nuint SetThreadAffinityMask(IntPtr thread, nuint mask);

    private static (int BaseMhz, int MaxMhz)? CpuidOnThisCore()
    {
        try
        {
            if (!X86Base.IsSupported || X86Base.CpuId(0, 0).Eax < 0x16) return null;
            var (eax, ebx, _, _) = X86Base.CpuId(0x16, 0);
            return (eax & 0xFFFF, ebx & 0xFFFF);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The CPU's rated clock as Windows reports it (its base clock), or null.</summary>
    public static int? CpuBaseFromWindows()
    {
        try
        {
            using var s = new ManagementObjectSearcher("SELECT MaxClockSpeed FROM Win32_Processor");
            foreach (var o in s.Get()) using (o) return Convert.ToInt32(o["MaxClockSpeed"]);
        }
        catch
        {
            // not available: the caller falls back
        }
        return null;
    }

    /// <summary>Limits worth trusting (e.g. ones cached in settings, which could be hand-edited or corrupt).</summary>
    public static bool Plausible(GpuLimits? g) => g is { TopMhz: >= 300 and <= 4000, MaxW: >= 5 and <= 400 };

    public static HardwareLimits Detect(GpuLimits? gpu) => Combine(CpuFromCpuid(), CpuBaseFromWindows(), gpu);

    /// <summary>Picks plausible CPU numbers from what was found; the top speed is estimated when only the base is known.</summary>
    public static HardwareLimits Combine((int BaseMhz, int MaxMhz)? cpuid, int? wmiBaseMhz, GpuLimits? gpu)
    {
        static bool Plausible(int mhz) => mhz is >= 800 and <= 7000;
        static int R100(double v) => (int)Math.Round(v / 100, MidpointRounding.AwayFromZero) * 100;
        // A low base clock leaves much room for turbo, a high one little: 2.5 -> 4.5, 3.2 -> 4.5, 3.8 -> 5.1 GHz.
        static int Estimate(int b) => R100(Math.Min(b * 1.8, Math.Max(4500, b * 1.35)));

        int baseMhz, maxMhz;
        if (cpuid is var (b, m) && Plausible(b))
        {
            baseMhz = R100(b);
            maxMhz = Plausible(m) && m >= b ? R100(m) : Estimate(b);
        }
        else if (wmiBaseMhz is int w && Plausible(w))
        {
            baseMhz = R100(w);
            maxMhz = Estimate(baseMhz);
        }
        else
        {
            baseMhz = HardwareLimits.Fallback.CpuBaseMhz;
            maxMhz = HardwareLimits.Fallback.CpuMaxMhz;
        }
        return new HardwareLimits(baseMhz, Math.Max(maxMhz, baseMhz), gpu);
    }

    /// <summary>
    /// Makes room for clock caps saved earlier on this laptop: a cap above the top speed counts as "no cap" and would be
    /// dropped for good, but here it's the detected (often estimated) top speed that is too low.
    /// </summary>
    public static HardwareLimits KeepSavedCaps(HardwareLimits hw, IEnumerable<int?> savedCaps)
    {
        var top = savedCaps.Where(c => c <= 7000).Max() ?? 0;
        return top > hw.CpuMaxMhz ? hw with { CpuMaxMhz = top / 100 * 100 + 100 } : hw;
    }

    /// <summary>The GPU power range's top in watts: the highest limit the driver allows (laptops with Dynamic Boost
    /// report a default below it).</summary>
    public static int? GpuMaxWatts(uint? defaultMw, uint? constraintMaxMw, uint? enforcedMw)
    {
        var best = new[] { constraintMaxMw, enforcedMw, defaultMw }.Where(v => v is > 0).Max();
        return best is uint mw ? (int)Math.Round(mw / 1000.0, MidpointRounding.AwayFromZero) : null;
    }
}
