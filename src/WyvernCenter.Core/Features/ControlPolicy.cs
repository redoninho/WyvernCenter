using WyvernCenter.Core.Profile;

namespace WyvernCenter.Core.Features;

/// <summary>
/// When Wyvern may change settings at all. Every laptop with a known MSI interface: a model without a profile is no
/// reason to lock it, since each write is checked on its own (allowed values, the byte's layout, the saved original,
/// the read-back).
/// </summary>
public static class ControlPolicy
{
    /// <summary>Null when control is on, else the reason, for the user.</summary>
    /// <param name="writable">False on a firmware interface version Wyvern hasn't checked.</param>
    /// <param name="switchedOff">The user turned "Allow changes" off.</param>
    public static string? WhyNot(ModelSupport support, bool admin, bool storage, bool writable, bool switchedOff) =>
        !admin ? "Run Wyvern Center as administrator to change settings."
        : support == ModelSupport.None ? "No MSI controls were found on this laptop, so Wyvern can only show readings."
        : !storage ? "Wyvern's data folder isn't available, so it only shows readings."
        : !writable ? "Readings only: Wyvern doesn't know this laptop's newer controls yet. Sending a report helps add them."
        : switchedOff ? "Changes are switched off (Settings → This laptop)."
        : null;

    /// <summary>
    /// Whether the thermal failsafe may take the fans. On a model Wyvern doesn't know, not before a profile is in use:
    /// until then the fans are the laptop's own, and Wyvern writes nothing by itself.
    /// </summary>
    /// <param name="holding">Wyvern already holds the fans at full speed (that must always be able to end).</param>
    public static bool FailsafeMayAct(ModelSupport support, bool profileInUse, bool holding) =>
        support == ModelSupport.Supported || profileInUse || holding;
}
