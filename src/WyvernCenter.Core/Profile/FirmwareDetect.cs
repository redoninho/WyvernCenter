using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter.Core.Profile;

/// <summary>The firmware interface that answered. <paramref name="Id"/> is "" when none did.</summary>
/// <param name="Reported">False when the laptop answers but doesn't say which firmware it runs (Id is a placeholder then).</param>
public sealed record FirmwareFound(string Id, bool Reported, FirmwareInterface Interface, Wmi2Ec? Wmi2, IScmTransport? Scm, string? Problem)
{
    public static FirmwareFound None(string? problem) => new("", false, FirmwareInterface.Scm, null, null, problem);
}

/// <summary>
/// Which of MSI's two firmware interfaces this laptop has. Only reads. The newer one (v2, 11th gen+) is asked first, as
/// MSI's own software does: a laptop that answers v2 is never driven through v1.
/// </summary>
public static class FirmwareDetect
{
    public const string Wmi2Unnamed = "WMI2 (firmware not reported)";
    /// <summary>No version in it, so it only ever matches the generic profile.</summary>
    public const string ScmUnnamed = "SCM0 (firmware not reported)";

    /// <param name="openWmi2">Null when the laptop has no v2 interface.</param>
    /// <param name="openScm">v1 through MSI's own Windows classes; throws when they're missing.</param>
    /// <param name="openScmByGuid">v1 straight from the firmware; null when it isn't there.</param>
    public static FirmwareFound Once(Func<Action<string>, IWmi2Transport?> openWmi2, Func<IScmTransport> openScm,
        Func<IScmTransport?> openScmByGuid, Action<string> log)
    {
        var notes = new List<string>(); // about v2: of no interest on a v1 laptop
        var transport = openWmi2(notes.Add);
        if (transport is not null)
        {
            if (Wmi2Ec.Detect(transport, notes.Add) is { } v2)
            {
                notes.ForEach(log);
                return new FirmwareFound(v2.Firmware != "" ? v2.Firmware : Wmi2Unnamed, v2.Firmware != "", FirmwareInterface.Wmi2, v2, null, null);
            }
            (transport as IDisposable)?.Dispose();
        }

        string? problem = null;
        IScmTransport? unnamed = null;
        try
        {
            var scm = openScm();
            if (FirmwareId.Parse(scm.ReadAll(ScmClass.Software)) is { Length: > 0 } id) return Scm(id, true, scm);
            if (Answers(scm)) unnamed = scm;
        }
        catch (Exception ex) { problem = ex.Message; }
        if (openScmByGuid() is { } byGuid)
        {
            try
            {
                if (FirmwareId.Parse(byGuid.ReadAll(ScmClass.Software)) is { Length: > 0 } id)
                {
                    log("SCM0: MSI's WMI classes are missing or empty; using the firmware GUIDs");
                    return Scm(id, true, byGuid);
                }
                unnamed ??= byGuid;
            }
            catch (Exception ex) { problem = ex.Message; }
            if (!ReferenceEquals(unnamed, byGuid)) (byGuid as IDisposable)?.Dispose();
        }
        notes.ForEach(log);
        // The v2 interface is there but didn't answer properly: too unsure to call this a v1 laptop without its name.
        if (unnamed is null || transport is not null) return FirmwareFound.None(problem);
        log("SCM0: the laptop answers but doesn't report its firmware");
        return Scm(ScmUnnamed, false, unnamed);
    }

    /// <summary>
    /// Looks again after each of <paramref name="delays"/> while nothing answered: right after signing in, Windows may not
    /// be ready to ask the firmware yet. A laptop that answers without a firmware name gets one more look only.
    /// </summary>
    public static FirmwareFound WithRetries(Func<FirmwareFound> once, IReadOnlyList<TimeSpan> delays, Action<TimeSpan> sleep, Action<string> log)
    {
        var best = once();
        for (var i = 0; i < delays.Count && !best.Reported; i++)
        {
            var last = best.Id != "";
            sleep(delays[i]);
            var next = once();
            if (next.Id != "")
            {
                (best.Scm as IDisposable)?.Dispose();
                best = next;
                log($"firmware: {next.Id} on look {i + 2}");
            }
            if (last) break;
        }
        return best;
    }

    private static FirmwareFound Scm(string id, bool reported, IScmTransport scm) => new(id, reported, FirmwareInterface.Scm, null, scm, null);

    /// <summary>MSI's classes can exist on a laptop whose firmware has none of the blocks behind them.</summary>
    private static bool Answers(IScmTransport scm)
    {
        try { scm.Read(ScmClass.System, 0); return true; }
        catch { return false; }
    }
}
