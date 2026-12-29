namespace WyvernCenter.Core.Safety;

/// <summary>
/// Runs work that isn't important (the keyboard's colours) away from the hardware queue, so a USB device that hangs can
/// never hold up the fans or the CPU: the caller waits only so long, and nothing new starts while the old work is stuck.
/// </summary>
public sealed class SideWork
{
    private readonly int _limitMs;
    private readonly object _gate = new();
    private Task<string?>? _running;

    public SideWork(int limitMs = 1500) => _limitMs = limitMs;

    /// <returns>What the work returned (null: fine), or what went wrong. Never throws.</returns>
    public string? Run(Func<string?> work)
    {
        Task<string?> task;
        lock (_gate)
        {
            if (_running is { IsCompleted: false }) return "the keyboard isn't answering";
            _running = task = Task.Factory.StartNew(() =>
            {
                try { return work(); }
                catch (Exception ex) { return "error: " + ex.GetType().Name; }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        return task.Wait(_limitMs) ? task.Result : "the keyboard isn't answering";
    }
}
