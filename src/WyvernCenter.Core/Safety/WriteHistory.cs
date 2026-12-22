namespace WyvernCenter.Core.Safety;

/// <summary>One write attempt, or several identical ones (<see cref="Count"/>), as a support report lists it.</summary>
/// <param name="Reason">A short fixed code, never an exception's own text (that can hold paths or names).</param>
public sealed record WriteRecord(string Setting, int? Before, int? Wanted, int? ReadBack, SetOutcome Outcome, string Reason, int Count, DateTime At)
{
    public bool Ok => Outcome == SetOutcome.Ok;
}

/// <summary>
/// The last write attempts, for the support report: repeats are counted instead of listed again, and when it is full
/// the oldest success goes first, so a refusal is still there after a day of normal use. Thread-safe.
/// </summary>
public sealed class WriteHistory
{
    public const int Capacity = 40;
    public const string NotRecognised = "notRecognised", DidNotHold = "didNotHold";

    private readonly object _lock = new();
    private readonly List<WriteRecord> _items = new();
    /// <summary>Settable for tests.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.Now;

    public void Add(SetResult r)
    {
        var b = r.Bytes;
        var item = new WriteRecord(r.Setting, b?.Before, b?.Wanted, b?.ReadBack, r.Outcome, ReasonOf(r), 1, Clock());
        lock (_lock)
        {
            var same = _items.FindIndex(i => i with { Count = 1, At = item.At } == item);
            if (same >= 0)
            {
                item = item with { Count = _items[same].Count + 1 };
                _items.RemoveAt(same);
            }
            else if (_items.Count >= Capacity)
            {
                var success = _items.FindIndex(i => i.Ok);
                _items.RemoveAt(success >= 0 ? success : 0);
            }
            _items.Add(item);
        }
    }

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<WriteRecord> Snapshot()
    {
        lock (_lock) return _items.ToList();
    }

    // EcController's own refusals, by a part of their text. Anything else becomes "other": never the text itself.
    private static readonly (string Part, string Code)[] Refusals =
    {
        ("expected layout", NotRecognised), ("not allowed", "valueNotAllowed"), ("read-only mode", "controlOff"),
        ("read-only setting", "readOnlySetting"), ("not verified", "notVerified"), ("failed a moment ago", "failedEarlier"),
        ("route unavailable", "notReachable"), ("original value", "originalNotReadable"), ("no test session", "noTestSession"),
        ("not testable", "notTestable"), ("unknown setting", "unknownSetting"), ("snapshot file", "originalsFileUnreadable"),
    };

    private static string ReasonOf(SetResult r) => r.Outcome switch
    {
        SetOutcome.Ok => r.Bytes is { } b && b.Before == b.Wanted ? "alreadySet" : "",
        SetOutcome.Failed => r.Bytes?.Error ?? DidNotHold,
        _ => Refusals.FirstOrDefault(x => r.Message.Contains(x.Part, StringComparison.Ordinal)).Code ?? "other",
    };
}
