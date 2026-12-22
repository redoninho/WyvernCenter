using WyvernCenter.Core.Update;
using Xunit;

namespace WyvernCenter.Tests;

public class UpdatePromptTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0);

    [Fact]
    public void NewVersion_IsOfferedAtOnce_ThenOnceADay()
    {
        Assert.True(UpdatePrompt.Due("v0.6.3", null, null, Now));
        Assert.False(UpdatePrompt.Due("v0.6.3", null, Now.AddHours(-23), Now));
        Assert.True(UpdatePrompt.Due("v0.6.3", null, Now.AddHours(-24), Now));
        Assert.True(UpdatePrompt.Due("v0.6.3", null, Now.AddYears(1), Now)); // the clock was wrong when it was shown
    }

    [Fact]
    public void SkippedVersion_StaysQuiet_ButTheNextOneIsOffered()
    {
        Assert.False(UpdatePrompt.Due("v0.6.3", "v0.6.3", null, Now));
        Assert.True(UpdatePrompt.Due("v0.6.4", "v0.6.3", null, Now));
    }
}
