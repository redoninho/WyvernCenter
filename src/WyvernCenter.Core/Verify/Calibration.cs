using WyvernCenter.Core.Features;
using WyvernCenter.Core.Monitoring;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;

namespace WyvernCenter.Core.Verify;

/// <summary>Unsure: it couldn't be told this time. That never counts as broken, and nothing is hidden for it.</summary>
public enum CalibrationState { Waiting, Running, Works, NotAvailable, Unsure }

/// <param name="Note">For the report: what was written and read back.</param>
public sealed record CalibrationLine(string Id, string Title, CalibrationState State = CalibrationState.Waiting, string Detail = "", string Note = "");

/// <summary>What the fan did with a faster curve.</summary>
/// <param name="Level">The raw performance-level value during the test.</param>
/// <param name="Mode">The custom-curve mode it followed; null when it clearly followed none of them.</param>
public sealed record FanFinding(int Level, int? Mode);

/// <param name="Finished">False when it was skipped, closed or interrupted.</param>
/// <param name="Fan">Null when the test couldn't tell.</param>
public sealed record CalibrationResult(IReadOnlyList<CalibrationLine> Lines, bool Finished, FanFinding? Fan)
{
    /// <summary>The ids that aren't on this laptop.</summary>
    public IReadOnlyList<string> NotAvailable => Lines.Where(l => l.State == CalibrationState.NotAvailable).Select(l => l.Id).ToList();

    public string Headline
    {
        get
        {
            string Titles(CalibrationState s) => string.Join(", ", Lines.Where(l => l.State == s && l.Detail != Calibration.Optional).Select(l => l.Title));
            var optional = Lines.Any(l => l.Detail == Calibration.Optional) ? " The charge limit is optional: see Settings → This laptop." : "";
            if (!Finished) return "Stopped. Wyvern works without this; you can calibrate any time.";
            var (missing, unsure) = (Titles(CalibrationState.NotAvailable), Titles(CalibrationState.Unsure));
            if (missing == "" && unsure == "") return optional == "" ? "Ready. Everything works on your laptop." : "Ready." + optional;
            return "Ready." + (missing == "" ? "" : $" Not available on this laptop: {missing}.")
                + (unsure == "" ? "" : $" Not confirmed in this test, but you can still use: {unsure}.") + optional;
        }
    }

    public IReadOnlyList<VerifyResult> ForReport() => Lines.Select(l => new VerifyResult(l.Id, l.Title,
        l.State switch { CalibrationState.Works => StepAnswer.Yes, CalibrationState.NotAvailable => StepAnswer.No, _ => StepAnswer.Skipped },
        string.Join("; ", new[] { l.Detail, l.Note }.Where(t => t != "")), l.State == CalibrationState.Works)).ToList();
}

/// <summary>
/// The first-start calibration: each setting is changed for a moment, read back and put back, and the fan is measured
/// following a faster curve. No questions, no CPU load, under a minute. All hardware work goes through the test session
/// on the hardware thread; the waits in between are here, so nothing else is held up.
/// </summary>
public sealed class Calibration
{
    /// <summary>From here on it waits for another time: hot fans already run fast, so nothing could be measured.</summary>
    public const int TooHotC = 85;
    /// <summary>The fan's live curve value from which it already runs too fast to show a difference.</summary>
    private const int AlreadyFast = 100;
    private const int SettleSeconds = 8;
    /// <summary>A setting that goes through MSI's service: off until the user switches that on.</summary>
    internal const string Optional = "optional: Settings → This laptop";
    internal const string KeyboardTaken = "set; an RGB keyboard may ignore it";

    private readonly VerifySession _session;
    private readonly EcController _ec;
    private readonly IReadOnlyList<int> _fanModes;
    private readonly Func<Action, Task> _onHardware;
    private readonly Func<TimeSpan, Task> _wait;
    private readonly Func<DateTime> _now;
    private readonly List<CalibrationLine> _lines = new()
    {
        new("sensors", "Temperatures and fans"),
        new("shiftMode", "Performance level"),
        new("fanControl", "Fan control"),
        new("chargeLimit", "Charge limit"),
        new("kbdBacklight", "Keyboard light"),
        new("maxCooling", "Max Cooling"),
    };
    private FanFinding? _fan;

    /// <param name="fanModes">The custom-curve modes this firmware may use, the likeliest first.</param>
    /// <param name="onHardware">Runs one job on the hardware thread.</param>
    public Calibration(VerifySession session, EcController ec, IReadOnlyList<int> fanModes, Func<Action, Task> onHardware,
        Func<TimeSpan, Task>? wait = null, Func<DateTime>? now = null)
    {
        (_session, _ec, _fanModes, _onHardware) = (session, ec, fanModes, onHardware);
        _wait = wait ?? Task.Delay;
        _now = now ?? (() => DateTime.Now);
    }

    public IReadOnlyList<CalibrationLine> Lines => _lines;
    /// <summary>A line changed (raised where <see cref="Run"/> was awaited).</summary>
    public event Action? Changed;

    /// <summary>Runs all lines; never throws. The caller ends the test session, which puts back anything left.</summary>
    public async Task<CalibrationResult> Run(CancellationToken stop)
    {
        var finished = true;
        for (var i = 0; i < _lines.Count && finished; i++)
        {
            Set(i, CalibrationState.Running, _lines[i].Id == "fanControl" ? "your fans will get loud for a few seconds" : "");
            (CalibrationState State, string Detail, string Note) r;
            try
            {
                await _wait(TimeSpan.FromMilliseconds(600)); // long enough to read the line
                stop.ThrowIfCancellationRequested();
                r = _lines[i].Id switch
                {
                    "sensors" => await Sensors(),
                    "fanControl" => await Fans(stop),
                    "maxCooling" when !_ec.Has("coolerBoost") => SameAsFans(), // done through the fan curves here
                    "maxCooling" => await Quick("coolerBoost"),
                    var name => await Quick(name),
                };
            }
            catch (Exception ex) { r = (CalibrationState.Unsure, "couldn't be checked this time", ex.GetType().Name); }
            // Stopped half-way: the session may already be over, so a refusal here says nothing about the laptop.
            if (stop.IsCancellationRequested) (finished, r) = (false, (CalibrationState.Waiting, "", ""));
            Set(i, r.State, r.Detail, r.Note);
        }
        for (var i = 0; i < _lines.Count; i++)
            if (_lines[i].State == CalibrationState.Waiting) Set(i, CalibrationState.Waiting, "not checked");
        return new CalibrationResult(_lines.ToList(), finished, finished ? _fan : null);
    }

    private void Set(int i, CalibrationState state, string detail, string note = "")
    {
        _lines[i] = _lines[i] with { State = state, Detail = detail, Note = note };
        Changed?.Invoke();
    }

    private async Task<T> Hw<T>(Func<T> job)
    {
        T result = default!;
        await _onHardware(() => result = job());
        return result;
    }

    private int? Rpm() => FanRpm.FromTach(_ec.TryGet("cpuFanTachLo"), _ec.TryGet("cpuFanTachHi"));

    private async Task<(CalibrationState, string, string)> Sensors()
    {
        var (temp, rpm) = await Hw(() => (_ec.TryGet("cpuTemp"), Rpm()));
        var text = $"CPU {(temp is > 0 ? $"{temp} °C" : "–")} · fan {(rpm is int r ? $"{r} RPM" : "–")}";
        return (temp is >= 10 and <= 110 ? CalibrationState.Works : CalibrationState.Unsure, text, "");
    }

    /// <summary>Set, read back, put back. Only a value the firmware ignored, or a byte that is something else, is "not available".</summary>
    private Task<(CalibrationState, string, string)> Quick(string name) => Hw<(CalibrationState, string, string)>(() =>
    {
        if (_ec.Profile?.Settings.GetValueOrDefault(name) is not { } def) return NotHere("not in this model's profile");
        if (def.Route == Route.Bridge) // reading it is fine once the user has switched it on; before that it would start MSI's service
            return !_ec.IsAvailable(name) ? (CalibrationState.Unsure, Optional, "needs MSI's service")
                : _ec.TryGet(name) is not null ? (CalibrationState.Works, "on, through MSI's service", "read only, not tested")
                : (CalibrationState.Unsure, "MSI's service didn't answer", "");
        if (!_ec.IsReadable(name)) return NotHere("not readable");
        if (!_ec.Fits(name)) return NotHere("its byte holds something else");
        if (!_ec.IsTestable(name))
            return _ec.IsAvailable(name) ? (CalibrationState.Works, "", "known for this model, not tested") : NotHere("read-only for this model");
        var r = _session.Try(name);
        var note = string.Join("; ", _session.PutBack().Prepend(r.Message).Where(n => n != ""));
        if (_session.NotBack.Count > 0) return (CalibrationState.Unsure, "didn't go back as it was", note);
        // Reading the byte back says nothing about the light itself: an RGB keyboard's own chip ignores it.
        return r.Ok ? (CalibrationState.Works, name == "kbdBacklight" ? KeyboardTaken : "", note)
            : r is { Outcome: SetOutcome.Failed, Error: false } ? NotHere(note)
            : (CalibrationState.Unsure, "couldn't be checked this time", note);
    });

    private static (CalibrationState, string, string) NotHere(string why) => (CalibrationState.NotAvailable, "not available on this laptop", why);

    private (CalibrationState, string, string) SameAsFans()
    {
        var fans = _lines.Single(l => l.Id == "fanControl");
        return (fans.State, fans.State == CalibrationState.Works ? "" : fans.Detail, "done through the fan curves");
    }

    private async Task<(CalibrationState, string, string)> Fans(CancellationToken stop)
    {
        var (able, boost, before, duty, level) = await Hw(() => (
            FanCurveRules.Writable(_ec.Profile) && _ec.IsReadable("fanMode") && _ec.Fits("fanMode"),
            _ec.TryGet("coolerBoost") == 1, Rpm(), _ec.TryGet("cpuFan"), _ec.TryGet("shiftMode")));
        if (!able) return NotHere("fan curve or fan mode not usable");
        if (boost) return (CalibrationState.Unsure, "Cooler Boost is on, so the fans couldn't be measured", "");

        var notes = new List<string>();
        var refused = true;     // every mode ignored by the firmware
        var unchanged = _fanModes.Count > 0; // every mode was taken and the RPM clearly stayed the same
        var accepted = false;
        for (var n = 0; n < _fanModes.Count; n++)
        {
            // The fan must be back at its own speed before the next mode is compared with it.
            for (var i = 0; n > 0 && i < SettleSeconds; i++) { stop.ThrowIfCancellationRequested(); await _wait(TimeSpan.FromSeconds(1)); }
            stop.ThrowIfCancellationRequested();
            var mode = _fanModes[n];
            var raised = await Hw(() => _session.RaiseFan(mode));
            var response = new FanReaction(before, _now());
            var verdict = raised.Ok ? FanVerdict.Watching : FanVerdict.CantTell;
            while (verdict == FanVerdict.Watching && !stop.IsCancellationRequested)
            {
                await _wait(TimeSpan.FromSeconds(1));
                verdict = response.Sample(await Hw(Rpm), _now());
            }
            await Hw(() => _session.PutBack());
            notes.Add($"mode 0x{mode:X2}: {(raised.Ok ? response.Note : $"{raised.Setting} {raised.Message}")}");
            accepted |= raised.Ok;
            refused &= raised is { Outcome: SetOutcome.Failed, Error: false };
            unchanged &= verdict == FanVerdict.NoChange;
            if (verdict == FanVerdict.Faster)
            {
                if (level is int l) _fan = new FanFinding(l, mode);
                return (CalibrationState.Works, $"{before} → {response.Peak} RPM", string.Join("; ", notes));
            }
            if (raised.Ok && verdict == FanVerdict.CantTell) break; // no speed to go by: another mode can't tell either
        }
        var note = string.Join("; ", notes);
        if (await Hw(() => _session.NotBack.Count > 0)) return (CalibrationState.Unsure, "didn't go back as it was", note);
        if (!accepted) return refused && notes.Count > 0 ? NotHere(note) : (CalibrationState.Unsure, "couldn't be checked this time", note);
        if (!unchanged) return (CalibrationState.Unsure, "can be set; the laptop shows no fan speed to measure", note);
        if (duty >= AlreadyFast) return (CalibrationState.Unsure, "can be set; the fan was already fast", note);
        if (level is int at) _fan = new FanFinding(at, null);
        return (CalibrationState.Unsure, "can be set, but the fan didn't speed up in the test", note);
    }
}

/// <summary>What a finished calibration found, kept per firmware.</summary>
public sealed class CalibrationRecord
{
    public string Firmware { get; set; } = "";
    /// <summary>Ids of the lines that aren't on this laptop: their controls are hidden. A new calibration replaces this.</summary>
    public List<string> NotAvailable { get; set; } = new();
}

public enum CalibrationOffer { None, RunNow, Line, LineAfterUpdate }

public static class CalibrationPolicy
{
    /// <summary>What to do when the main window opens.</summary>
    /// <param name="startedOn">The firmware a run was last started on: one that never finished (skipped, or the
    /// laptop went down with it) is not started again by itself.</param>
    /// <param name="hiddenOn">The firmware the user closed the reminder on.</param>
    public static CalibrationOffer Decide(bool controlOn, string firmware, CalibrationRecord? done, string? startedOn, string? hiddenOn,
        bool profileChosen, int? cpuTemp)
    {
        if (!controlOn || firmware == "" || done?.Firmware == firmware) return CalibrationOffer.None;
        if (done is null && startedOn is null && !profileChosen && cpuTemp is not >= Calibration.TooHotC) return CalibrationOffer.RunNow;
        if (hiddenOn == firmware) return CalibrationOffer.None;
        return SameBoard(done?.Firmware ?? startedOn, firmware) ? CalibrationOffer.LineAfterUpdate : CalibrationOffer.Line;
    }

    /// <summary>The same laptop with another firmware version ("16R5EMS1.102…" and "16R5EMS1.105…").</summary>
    private static bool SameBoard(string? before, string now)
    {
        var dot = before?.IndexOf('.') ?? -1;
        return dot > 0 && before != now && now.StartsWith(before![..(dot + 1)], StringComparison.Ordinal);
    }
}
