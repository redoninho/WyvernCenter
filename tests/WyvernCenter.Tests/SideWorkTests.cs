using System.Diagnostics;
using WyvernCenter.Core.Safety;

namespace WyvernCenter.Tests;

public class SideWorkTests
{
    [Fact]
    public void AStuckKeyboardHoldsUpNothing()
    {
        var side = new SideWork(100);
        using var release = new ManualResetEventSlim();
        var clock = Stopwatch.StartNew();
        Assert.NotNull(side.Run(() => { release.Wait(); return null; }));
        var ran = false;
        Assert.NotNull(side.Run(() => { ran = true; return null; })); // still stuck: refused at once, not started
        Assert.False(ran);
        Assert.True(clock.ElapsedMilliseconds < 5000);
        release.Set();
        Assert.True(SpinWait.SpinUntil(() => side.Run(() => null) is null, 5000)); // works again afterwards
    }

    [Fact]
    public void ErrorsComeBackAsText()
    {
        Assert.Equal("error: InvalidOperationException", new SideWork().Run(() => throw new InvalidOperationException()));
        Assert.Equal("no", new SideWork().Run(() => "no"));
    }
}
