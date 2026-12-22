namespace WyvernCenter.Core.Verify;

/// <summary>What one fan did while the check asked for full speed.</summary>
/// <param name="Asked">The highest value the firmware was running (0-150) meanwhile.</param>
/// <param name="Seconds">How long until it clearly sped up; null when it didn't.</param>
public sealed record FanResponse(string Fan, string Step, int? Before, int? Peak, int? Asked, double? Seconds, int? TempC);

/// <summary>
/// Follows both fans through a full-speed test: fed with every fan reading the check takes, so the report has the speed
/// before, the peak and the time, not only the last reading. Call from one thread (the hardware queue).
/// </summary>
public sealed class FanResponseWatch
{
    private sealed record Reading(int? Rpm, int? Asked, int? TempC);
    private readonly Dictionary<string, Reading> _last = new();
    private readonly Dictionary<string, FanResponse> _current = new();
    private readonly List<FanResponse> _done = new();
    private string? _step;
    private DateTime _since;

    public IReadOnlyList<FanResponse> Results => _done.ToList();

    public void Begin(string step, DateTime now)
    {
        End();
        (_step, _since) = (step, now);
    }

    public void Sample(string fan, int? rpm, int? asked, int? tempC, DateTime now)
    {
        if (tempC is <= 0) tempC = null; // a sleeping GPU reads 0
        if (_step is null) { _last[fan] = new Reading(rpm, asked, tempC); return; }
        var r = _current.TryGetValue(fan, out var c) ? c : new FanResponse(fan, _step, _last.GetValueOrDefault(fan)?.Rpm, null, null, null, null);
        var faster = r.Before is int b && rpm > Math.Max(b * 1.15, 300);
        _current[fan] = r with
        {
            Peak = Max(r.Peak, rpm), Asked = Max(r.Asked, asked), TempC = Max(r.TempC, tempC),
            Seconds = r.Seconds ?? (faster ? Math.Round((now - _since).TotalSeconds, 1) : null),
        };
    }

    public void End()
    {
        // A step tried again replaces its first try.
        foreach (var r in _current.Values)
        {
            _done.RemoveAll(d => d.Fan == r.Fan && d.Step == r.Step);
            _done.Add(r);
        }
        _current.Clear();
        _step = null;
    }

    private static int? Max(int? a, int? b) => a is int x && b is int y ? Math.Max(x, y) : a ?? b;
}
