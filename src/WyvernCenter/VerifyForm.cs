using WyvernCenter.Core.Features;
using WyvernCenter.Core.Verify;
using WyvernCenter.UI;

namespace WyvernCenter;

/// <summary>
/// "Check my laptop": the full check behind Settings, optional. Wyvern judges the readings and each brief change itself;
/// the owner is asked only what it can't see (did the keyboard light change, does a fan that reads 0 RPM turn). The
/// results go into the support report. Control is on with or without it.
/// </summary>
public sealed class VerifyForm : ScrollForm
{
    private enum Page { Intro, Step, Consent, Done }

    private readonly AppController app;
    private readonly List<VerifyStep> steps;
    private readonly List<VerifyResult> results = new();
    private readonly Label lblStep, lblTitle, lblBody, lblLive, lblQuestion;
    private readonly RButton btnPrimary, btnYes, btnNo, btnSkip, btnExtra2;
    private Action? extra2;
    private readonly System.Windows.Forms.Timer poll = new() { Interval = 600 };
    private Page page = Page.Intro;
    private int index = -1;
    private int run; // the app's number for this check
    private bool consented, testsSkipped, polling, started, ended;

    // The step in progress: is it running, was its change taken, is its result in (then only "Next" is left).
    private bool running, accepted, finishing, done;
    private string applyNote = "";
    private SensorReading? last;
    private ReadingsCheck readings = new();
    private FanReaction? fans;
    /// <summary>What a Yes or No will mean; null while nothing is asked.</summary>
    private Action<StepAnswer>? asked;
    // The performance-level step: the run in progress, and what the report needs (power source, the firmware's bytes
    // before the switch and part-way into the test level).
    private ModeMeasurement? measure;
    private bool limitLifted;
    private bool applied, viewing;
    private PowerLineStatus powerAtStart;
    private IReadOnlyDictionary<string, int>? firmwareBefore, firmwareDuring;
    private string levelNow = "your current level", levelTest = "the other level";

    private static bool FanStep(VerifyStep s) => s.Setting is VerifyPlan.MaxCooling or "coolerBoost" or "fanMode";

    private VerifyStep Current => steps[index];

    public VerifyForm(AppController app)
    {
        this.app = app;
        steps = app.VerifySteps().ToList();
        Text = "Check my laptop";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.FormBack;
        ForeColor = Theme.ForeMain;
        Font = Theme.UiFont(10f);

        int w = Theme.S(480), pad = Theme.S(18), inner = w - 2 * pad, y = Theme.S(14);
        Label Add(int height, float size, FontStyle style = FontStyle.Regular, Color? color = null)
        {
            var l = new Label
            {
                Bounds = new Rectangle(pad, y, inner, Theme.S(height)),
                Font = Theme.UiFont(size, style),
                ForeColor = color ?? Theme.ForeMain,
                UseMnemonic = false,
            };
            Controls.Add(l);
            y += Theme.S(height) + Theme.S(6);
            return l;
        }
        lblStep = Add(18, 8.5f, color: Theme.ForeDim);
        lblTitle = Add(28, 13f, FontStyle.Bold);
        lblBody = Add(124, 10f);
        lblLive = Add(52, 11.5f, FontStyle.Bold, Theme.Accent);
        lblQuestion = Add(46, 10f, FontStyle.Bold);

        int bh = Theme.S(34), bw = (inner - 3 * Theme.S(8)) / 4;
        RButton Button(int i, string text, bool accent = false) => new()
        {
            Text = text,
            Bounds = new Rectangle(pad + i * (bw + Theme.S(8)), y, bw, bh),
            BorderColor = accent ? Theme.Accent : Theme.ButtonMain,
        };
        btnPrimary = Button(0, "Start", accent: true);
        btnYes = Button(1, "Yes", accent: true);
        btnNo = Button(2, "No");
        btnSkip = Button(3, "Skip");
        btnExtra2 = Button(2, "");
        btnExtra2.Visible = false;
        Controls.AddRange(new Control[] { btnPrimary, btnYes, btnNo, btnSkip, btnExtra2 });
        ClientSize = new Size(w, y + bh + Theme.S(16));
        // Last: set earlier, Windows Forms scales the still empty window and leaves the controls at 100 %.
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        btnPrimary.Click += (_, _) => Primary();
        btnYes.Click += (_, _) => Answer(StepAnswer.Yes);
        btnNo.Click += (_, _) => Answer(StepAnswer.No);
        btnSkip.Click += (_, _) => Skip();
        btnExtra2.Click += (_, _) => extra2?.Invoke();
        poll.Tick += (_, _) => Poll();
        app.CheckStopped += OnCheckStopped;
        HandleCreated += (_, _) => Theme.DarkTitleBar(Handle);
        FormClosed += (_, _) =>
        {
            app.CheckStopped -= OnCheckStopped;
            poll.Dispose();
            StopLoad();
            if (started && !ended) app.VerifyEnd(run, results, CheckKind.StoppedEarly); // puts back anything still changed
        };
        ShowIntro();
    }

    // ---- Pages ----------------------------------------------------------------------------------

    private void ShowIntro()
    {
        page = Page.Intro;
        lblStep.Text = $"{steps.Count} steps · a few minutes · optional";
        lblTitle.Text = "Check my laptop";
        lblBody.Text = "Wyvern shows what it reads, then, if you agree, changes one setting at a time for a moment and puts it back. " +
                       "It helps us support your model better. Nothing is locked without it.";
        lblLive.Font = Theme.UiFont(9.5f, FontStyle.Bold);
        lblLive.ForeColor = Theme.Warn;
        lblLive.Text = app.MsiApps.Any(s => s.Running)
            ? "MSI Center or Dragon Center is running. Close it first: it can change settings during the check." : "";
        lblQuestion.Text = "Wyvern sends nothing by itself. At the end you can send a report.";
        SetButtons(primary: "Start");
        // For someone who only wants to send what Wyvern reads (a problem report, say) without the check.
        if (!app.HasCheckResults) Extra("Report only", () => SendReport(evenUnchecked: true));
    }

    private void Next()
    {
        index++;
        running = accepted = finishing = done = applied = false;
        applyNote = "";
        last = null;
        fans = null;
        asked = null;
        measure = null;
        lblLive.Font = Theme.UiFont(11.5f, FontStyle.Bold);
        lblLive.ForeColor = Theme.Accent;
        if (index >= steps.Count) { Finish(testsSkipped ? CheckKind.StoppedEarly : CheckKind.Full); return; }
        if (Current.Kind != StepKind.Readings && !consented) { ShowConsent(); return; }
        page = Page.Step;
        lblStep.Text = $"Step {index + 1} of {steps.Count} · " + (Current.Kind == StepKind.Readings
            ? "readings, nothing changes" : "Wyvern changes this briefly, then puts it back");
        lblTitle.Text = Current.Title;
        lblBody.Text = Current.Instruction;
        lblQuestion.Text = "";
        lblLive.Text = "";
        SetButtons(primary: Current.Kind == StepKind.Readings ? null : "Test it", skip: true);
        if (Current.Kind == StepKind.Measure) ShowLevels();
        poll.Start();
        Poll();
    }

    private void ShowConsent()
    {
        page = Page.Consent;
        poll.Stop();
        lblStep.Text = "Before the next steps";
        lblTitle.Text = "Short tests";
        lblBody.Text = "The next steps change one setting at a time for a moment, then put it back. " +
                       "If you close this window, anything still changed is put back too.";
        lblLive.Text = "";
        lblQuestion.Text = "Run the tests?";
        SetButtons(primary: "Continue", skip: true, skipText: "Finish");
    }

    /// <summary>The last page, once the session is over: only then is it known whether everything really went back.</summary>
    private void Finish(CheckKind kind, string? why = null)
    {
        if (ended) return;
        ended = true;
        page = Page.Done;
        poll.Stop();
        StopLoad();
        lblStep.Text = "Finished";
        lblTitle.Text = why is null ? "Thank you!" : "Stopped";
        lblBody.Text = "Putting everything back…";
        lblLive.Text = lblQuestion.Text = "";
        SetButtons(primary: null, skip: true, skipText: "Close");
        app.VerifyEnd(run, results, kind, notBack =>
        {
            if (IsDisposed) return;
            lblLive.Font = Theme.UiFont(9.5f, FontStyle.Bold);
            lblLive.ForeColor = Theme.Warn;
            lblLive.Text = why is null ? "" : $"Stopped because {why}.";
            lblBody.Text = VerifyPlan.Ending(results, notBack, app.FirmwareWritable);
            lblQuestion.Text = $"Send the report? It goes to {VerifyPlan.ReportEmail}. {ReportDialog.ReplyPromise}";
            SetButtons(primary: "Send report…", skip: true, skipText: "Close");
            btnPrimary.Activated = true;
        });
    }

    /// <summary>The user changed something, or the laptop went to sleep: the session is over already.</summary>
    private void OnCheckStopped(string why)
    {
        if (!started || ended || IsDisposed) return;
        if (page == Page.Step && !done) Record(Current, StepAnswer.Skipped, "stopped: " + why, accepted);
        Finish(CheckKind.StoppedEarly, why);
    }

    /// <summary>Creates the report and opens the window with every way to send it.</summary>
    /// <param name="evenUnchecked">From the first page: send what Wyvern reads without running the check.</param>
    private void SendReport(bool evenUnchecked = false)
    {
        var before = (lblLive.Text, lblLive.ForeColor);
        ReportDialog.Show(app, this, (text, failed) =>
        {
            if (IsDisposed) return;
            btnPrimary.Enabled = text is null || failed;
            (lblLive.Text, lblLive.ForeColor) = text is null ? before : (text, failed ? Theme.Warn : Theme.ForeMain);
        }, evenUnchecked || page == Page.Done);
    }

    private void Extra(string text, Action action)
    {
        btnExtra2.Text = text;
        btnExtra2.Visible = btnExtra2.Enabled = true;
        extra2 = action;
    }

    // ---- Buttons ----------------------------------------------------------------------------------

    private void Primary()
    {
        switch (page)
        {
            case Page.Intro:
                btnPrimary.Enabled = false;
                run = app.VerifyBegin(_ => // without a session the readings still work, and each test says it couldn't run
                {
                    if (IsDisposed) { app.VerifyEnd(run, results, CheckKind.StoppedEarly); return; } // closed before it began
                    started = true;
                    Next();
                });
                break;
            case Page.Consent:
                consented = true;
                index--;
                Next();
                break;
            case Page.Step when done:
                Next();
                break;
            case Page.Step when !running && Current.Kind == StepKind.Measure:
                StartMeasure();
                break;
            case Page.Step when !running && Current.Kind == StepKind.Change:
                StartChange();
                break;
            case Page.Done:
                SendReport();
                break;
        }
    }

    private void Answer(StepAnswer answer)
    {
        if (page != Page.Step || asked is not { } then) return;
        asked = null;
        then(answer);
    }

    private void Skip()
    {
        if (page == Page.Done) { Close(); return; }
        if (page == Page.Consent)
        {
            testsSkipped = true;
            for (; index < steps.Count; index++) Record(steps[index], StepAnswer.Skipped, "tests not run");
            Finish(CheckKind.StoppedEarly);
            return;
        }
        if (page != Page.Step || finishing) return;
        if (asked is not null) { Answer(StepAnswer.Skipped); return; }
        if (measure is not null) { FinishMeasure("stopped by you"); return; }
        Settle(StepAnswer.Skipped, null, running ? "stopped by you" : "skipped");
    }

    private void Record(VerifyStep step, StepAnswer answer, string notes, bool accepted = false) => results.Add(new VerifyResult(step.Id, step.Title, answer, notes, accepted));

    /// <summary>
    /// Ends the current step, once: puts its setting back, records the result, then shows it with "Next"
    /// (<paramref name="shown"/> null: straight on to the next step).
    /// </summary>
    private void Settle(StepAnswer answer, string? shown, string note, string details = "")
    {
        if (finishing) return;
        finishing = true;
        var step = Current;
        SetButtons(primary: null);
        lblQuestion.Text = "";
        if (step.Kind != StepKind.Readings) lblLive.Text = "Putting it back…";
        app.VerifyRevert(step, (ok, back) =>
        {
            if (IsDisposed || ended) return;
            Record(step, answer, string.Join("; ", new[] { note, applyNote, back + (ok ? "" : " (NOT put back)") }.Where(n => n != "")), accepted);
            running = false;
            done = true;
            if (shown is null) { Next(); return; }
            lblLive.ForeColor = answer == StepAnswer.Yes ? Theme.InUse : Theme.Warn;
            lblLive.Text = step.Kind == StepKind.Readings && last is { } r ? r.Text : shown;
            lblQuestion.Text = step.Kind == StepKind.Readings ? shown : details;
            SetButtons(primary: "Next");
        });
    }

    private void Ask(string question, Action<StepAnswer> then)
    {
        lblQuestion.Text = question;
        asked = then;
        SetButtons(primary: null, answers: true, skip: true, skipText: "Can't tell");
    }

    // ---- Change steps -----------------------------------------------------------------------------

    private void StartChange()
    {
        running = true;
        var step = Current;
        SetButtons(primary: null);
        lblLive.Text = "Changing it…";
        SensorReading? before = null;
        if (FanStep(step)) app.VerifySensors(r => before = r); // queued before the change
        app.VerifyApply(step, (ok, note) =>
        {
            if (IsDisposed || ended) return;
            accepted = ok;
            applyNote = note;
            if (!ok) Settle(StepAnswer.Skipped, "The laptop didn't take the change. Nothing else is affected.", "refused");
            else if (FanStep(step))
            {
                fans = new FanReaction(before?.CpuRpm, DateTime.Now);
                lblLive.Text = "Watching the fan…";
                SetButtons(primary: null, skip: true, skipText: "Stop");
            }
            else if (step.Question != "")
            {
                lblLive.Text = "Changed.";
                Ask(step.Question, answer =>
                {
                    if (step.Setting == "kbdBacklight" && answer != StepAnswer.Skipped) app.SetKeyboardLightWorks(answer == StepAnswer.Yes);
                    Settle(answer, answer == StepAnswer.No ? "Its buttons are hidden now. Run the check again to bring them back." : null, "owner's answer");
                });
            }
            else Settle(StepAnswer.Yes, "Works: the laptop took the new value.", "read back");
        });
    }

    private void OnFan(SensorReading r)
    {
        if (fans is not { } f || finishing || asked is not null) return;
        var auto = Current.Id == "fanAuto";
        switch (f.Sample(r.CpuRpm, DateTime.Now))
        {
            case FanVerdict.Watching:
                lblLive.Text = r.Text;
                break;
            case FanVerdict.Faster:
                Settle(StepAnswer.Yes, auto ? "The fan turns in Auto, but not with the fan setting you had. Click restore in the main window to give the fans back to the laptop."
                    : $"Works: the fan went up to {f.Peak} RPM.", f.Note);
                break;
            case FanVerdict.NoChange:
                Settle(StepAnswer.Skipped, "It can be switched on. The fan speed didn't change much in this test.", f.Note);
                break;
            case FanVerdict.CantTell when auto && !r.FanStopped:
                Settle(StepAnswer.Skipped, "In Auto the laptop keeps this fan off right now, so this couldn't tell.", f.Note + " in Auto, where it is told to rest");
                break;
            case FanVerdict.CantTell when auto:
                lblBody.Text = "It reads 0 RPM in Auto too. " + VerifyPlan.FanStoppedAdvice;
                Ask(Current.Question, a => Settle(a, null, VerifyPlan.ReadingsNote(f.Note + " in Auto", true, a)));
                break;
            default:
                Ask(Current.Question, a => Settle(a, null, f.Note + "; owner's answer"));
                break;
        }
    }

    // ---- Readings step ----------------------------------------------------------------------------

    private void OnReading(SensorReading r)
    {
        last = r;
        if (finishing || asked is not null) return;
        lblLive.Text = r.Text;
        var verdict = readings.Look(r);
        if (verdict == ReadingsVerdict.Checking) return;
        var (answer, shown) = ReadingsCheck.Describe(verdict);
        var note = r.Text.Replace("\n", " / ");
        if (verdict != ReadingsVerdict.FanStopped) Settle(answer, shown, note);
        else if (r.CanTryAuto)
        {
            // Wyvern can find out more itself first: does it turn when the laptop controls it?
            steps.Insert(index + 1, VerifyPlan.FanAuto);
            Settle(answer, shown + " The next step looks into it.", note);
        }
        else
        {
            lblBody.Text = Current.Instruction + " " + VerifyPlan.FanStoppedAdvice;
            Ask(VerifyPlan.FanStoppedQuestion, a => Settle(a, null, VerifyPlan.ReadingsNote(note, true, a)));
        }
    }

    // ---- Performance-level step ---------------------------------------------------------------------
    // CPU load in the current level, then in the test level (ModeMeasurement decides when). Samples come from the
    // app's monitor while this window is a viewer. Every way out stops the load and puts the level back.

    private void ShowLevels()
    {
        var step = Current;
        app.VerifyLevelNames(step, (now, test) =>
        {
            if (IsDisposed || page != Page.Step || Current != step) return;
            (levelNow, levelTest) = (now, test);
            if (!running && !finishing) lblLive.Text = $"Now: {now}. Test: {test}.";
        });
    }

    private void StartMeasure()
    {
        running = true;
        measure = new ModeMeasurement(DateTime.Now);
        powerAtStart = SystemInformation.PowerStatus.PowerLineStatus;
        firmwareBefore = firmwareDuring = null;
        SetButtons(primary: null, skip: true, skipText: "Stop");
        lblQuestion.Text = "Running. The fans may get louder.";
        app.SampleArrived += OnSample;
        app.AddViewer();
        viewing = true;
        limitLifted = false;
        app.VerifyLiftCpuLimit(lifted => limitLifted = lifted); // well before the first readings that count
        app.VerifyLoad(true);
        lblLive.Text = measure.Progress(DateTime.Now, null, levelNow);
    }

    private void OnSample()
    {
        if (IsDisposed || page != Page.Step || finishing || measure is not { Phase: < 3 } m || app.LastSample is not { } s) return;
        var now = DateTime.Now;
        switch (m.Sample(s, now, app.FailsafeEngaged))
        {
            case MeasureEvent.SwitchNow:
                lblLive.Text = $"Switching to {levelTest}…";
                btnSkip.Enabled = false;
                app.VerifySnapshot(snap => firmwareBefore = snap); // queued before the switch, so it reads the old level
                SetLevel(() =>
                {
                    btnSkip.Enabled = true;
                    if (accepted) m.Switched(DateTime.Now);
                    else FinishMeasure(null);
                });
                break;
            case MeasureEvent.CoolDown:
                app.VerifyLoad(false);
                lblLive.Text = m.Progress(now, s, levelNow);
                break;
            case MeasureEvent.Resume:
                app.VerifyLoad(true, m.LoadShare);
                lblLive.Text = m.Progress(now, null, levelNow);
                break;
            case MeasureEvent.Finished:
                FinishMeasure(null);
                break;
            case MeasureEvent.Stopped:
                Stopped(m.StopReason!);
                break;
            default:
                if (m.SnapshotDue(now)) app.VerifySnapshot(snap => firmwareDuring = snap);
                lblLive.Text = m.Progress(now, s, m.Phase == 1 ? levelNow : levelTest);
                break;
        }
    }

    private void SetLevel(Action then) => app.VerifyApply(Current, (ok, note) =>
    {
        if (IsDisposed || ended) return;
        applied = true;
        accepted = ok;
        applyNote = note;
        then();
    });

    /// <summary>Too hot, or no readings: before the switch, still find out (without any load) whether the level can be set.</summary>
    private void Stopped(string why)
    {
        app.VerifyLoad(false);
        if (applied) { FinishMeasure(why); return; }
        btnSkip.Enabled = false;
        lblLive.Text = "Couldn't measure. Checking the level can be set…";
        SetLevel(() => FinishMeasure(why));
    }

    private void FinishMeasure(string? stopped)
    {
        if (measure is not { } m || finishing) return;
        m.Stop(stopped ?? "finished");
        StopLoad();
        SetButtons(primary: null);
        var power = SystemInformation.PowerStatus.PowerLineStatus;
        app.VerifyStillSet(Current, held =>
        {
            if (IsDisposed || ended) return;
            var (answer, shown, note) = m.Result(accepted, held, power != powerAtStart, stopped, levelNow, levelTest);
            // For a level that changes nothing (or only late), the report needs more than two averages.
            var diagnostics = new[]
            {
                note,
                limitLifted ? CpuLimitLift.Note : "",
                m.Trace(levelNow, levelTest),
                m.LoadShare < 1 ? $"with {m.LoadShare * 100:F0} % of the CPU's threads (hotter at more)" : "",
                powerAtStart switch { PowerLineStatus.Online => "plugged in", PowerLineStatus.Offline => "on battery", _ => "power source unknown" },
                applied ? $"firmware bytes changed by the switch: {FirmwareSnapshot.Diff(firmwareBefore, firmwareDuring)}" : "",
            };
            Settle(answer, shown, string.Join("; ", diagnostics.Where(d => d != "")),
                (m.Before is null ? "" : $"{levelNow}: {ModeMeasurement.Show(m.Before)}\n") + (m.After is null ? "" : $"{levelTest}: {ModeMeasurement.Show(m.After)}"));
        });
    }

    private void StopLoad()
    {
        app.VerifyLoad(false);
        app.SampleArrived -= OnSample;
        if (viewing) { app.RemoveViewer(); viewing = false; }
    }

    // ---- Live values ------------------------------------------------------------------------------

    private void Poll()
    {
        if (page != Page.Step || IsDisposed || done) return;
        var step = Current;
        if (step.Kind == StepKind.Measure)
        {
            if (measure is { } m && m.Stalled(DateTime.Now) && !finishing) { m.Stop(ModeMeasurement.StalledReason); Stopped(ModeMeasurement.StalledReason); }
            else if (!running)
                lblQuestion.Text = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline
                    ? "Plug in the charger first: on battery every level gives the same power." : "";
            return;
        }
        if (polling || step.Kind == StepKind.Change && fans is null) return;
        polling = true;
        app.VerifySensors(r =>
        {
            polling = false;
            if (IsDisposed || page != Page.Step || Current != step) return;
            if (step.Kind == StepKind.Readings) OnReading(r); else OnFan(r);
        });
    }

#if DEBUG
    // For Demo.RunShots: what the window shows, and its buttons' actions, without any mouse or keyboard input.
    internal string DemoTitle => lblTitle.Text;
    internal string DemoLive => lblLive.Text;
    internal string DemoQuestion => lblQuestion.Text;
    internal string? DemoPrimary => btnPrimary.Visible && btnPrimary.Enabled ? btnPrimary.Text : null;
    internal void DemoClickPrimary() => Primary();
    internal void DemoAnswer(StepAnswer answer) => Answer(answer);
    internal void DemoSkip() => Skip();
#endif

    private void SetButtons(string? primary, bool answers = false, bool skip = false, string skipText = "Skip")
    {
        btnExtra2.Visible = false; // the first page turns it on itself
        btnPrimary.Activated = false;
        btnPrimary.Visible = btnPrimary.Enabled = primary is not null;
        if (primary is not null) btnPrimary.Text = primary;
        btnYes.Visible = btnNo.Visible = btnYes.Enabled = btnNo.Enabled = answers;
        btnSkip.Visible = btnSkip.Enabled = skip;
        btnSkip.Text = skipText;
    }
}
