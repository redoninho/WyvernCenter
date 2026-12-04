using WyvernCenter.Core.Profile;

namespace WyvernCenter.Tests;

public static class TestProfiles
{
    /// <summary>
    /// A profile whose fan curves can't be written. No shipped profile is like that any more (every MSI laptop gets
    /// MSI's own curve rule), but the code paths for it stay: a future profile may need them, and they must stay safe.
    /// </summary>
    public static ModelProfile WithReadOnlyCurves(ModelProfile p) => p with
    {
        Settings = p.Settings.ToDictionary(kv => kv.Key, kv => kv.Key.Contains("CurveSpeed") ? kv.Value with { ReadOnly = true } : kv.Value),
    };
}
