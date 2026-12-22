using WyvernCenter.Core.Verify;
using WyvernCenter.UI;

namespace WyvernCenter;

/// <summary>
/// "Verify my laptop": a guided check for testers. Readings and key presses first (nothing changed), then, with
/// consent, one setting at a time changed briefly and put back; the MSI level is measured under CPU load instead of
/// asked about. The answers go into the support report, which the tester emails to <see cref="VerifyPlan.ReportEmail"/>.
/// </summary>
public sealed class VerifyForm : Form
{
    private enum Page { Intro, Step, Consent, Done }

    private readonly AppController app;
    private readonly IReadOnlyList<VerifyStep> steps;
    private readonly List<VerifyResult> results = new();
    private readonly Label lblStep, lblTitle, lblBody, lblLive, lblQuestion;
    private readonly RButton btnPrimary, btnYes, btnNo, btnSkip, btnExtra1, btnExtra2;
    private Action? extra1, extra2;
    private readonly System.Windows.Forms.Timer poll = new() { Interval = 600 };
    private readonly List<string> seen = new();
    private Page page = Page.Intro;
    private int index = -1;
    private bool consented, applied, polling, started, ended;
    private string applyNote = "";
    // The measure step: the run in progress, the level names, and whether its result is in.
    private ModeMeasurement? measure;
    // What the MSI-level step records for the report: plugged in or not, and the firmware's bytes before the switch
    // and part-way into the test level (which bytes the level changed).
    private string powerSource = "";
    private IReadOnlyDictionary<string, int>? firmwareBefore, firmwareDuring;
    private string levelNow = "your level", levelTest = "the other level";
    private bool measured, viewing, levelAccepted;
    // Fan tests (Max Cooling, Cooler Boost): the fan readings from just before the change, for the report.
    private string fansBefore = "";
    // Readings step: how many readings in a row the CPU fan should be turning but read 0, and whether that was asked about.
    private int fanStopped;
    private bool fanQuestion;

    private static bool FanStep(VerifyStep s) => s.Setting is VerifyPlan.MaxCooling or "coolerBoost";


    private VerifyStep Current => steps[index];

    public VerifyForm(AppController app)
    {
        this.app = app;
        steps = app.VerifySteps();
        Text = "Verify my laptop";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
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
        lblBody = Add(112, 10f);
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
        btnExtra1 = Button(1, "");
        btnExtra2 = Button(2, "");
        btnExtra1.Visible = btnExtra2.Visible = false;
        Controls.AddRange(new Control[] { btnPrimary, btnYes, btnNo, btnSkip, btnExtra1, btnExtra2 });
        ClientSize = new Size(w, y + bh + Theme.S(16));

        btnPrimary.Click += (_, _) => Primary();
        btnYes.Click += (_, _) => Answer(StepAnswer.Yes);
        btnNo.Click += (_, _) => Answer(StepAnswer.No);
        btnSkip.Click += (_, _) => Answer(StepAnswer.Skipped);
        btnExtra1.Click += (_, _) => extra1?.Invoke();
        btnExtra2.Click += (_, _) => extra2?.Invoke();
        poll.Tick += (_, _) => Poll();
        HandleCreated += (_, _) => Theme.DarkTitleBar(Handle);
        FormClosed += (_, _) =>
        {
            poll.Dispose();
            StopLoad();
            if (started && !ended) app.VerifyEnd(results); // puts back anything still changed
        };
        ShowIntro();
    }

    // ---- Pages ----------------------------------------------------------------------------------

    private void ShowIntro()
    {
        page = Page.Intro;
        lblStep.Text = $"{steps.Count} steps · a few minutes";
        lblTitle.Text = app.NeedsSetUp ? "Set up this laptop" : "Verify my laptop";
        lblBody.Text = "First Wyvern Center shows what it reads and you press a few keys: nothing is changed. Then, if you agree, " +
                       "it changes a few settings for a few seconds each and always puts them back." +
                       (app.NeedsSetUp ? " At the end you can switch control on for this laptop." : "");
        lblLive.Text = "";
        lblQuestion.Text = app.NeedsSetUp ? "Wyvern sends nothing by itself. At the end you can send a report by email." : "Your answers go into the support report.";
        SetButtons(primary: "Start");
        // For someone who only wants to send what Wyvern reads (a problem report, say) without the check.
        if (!app.HasCheckResults) Extra(btnExtra2, "Report only", () => SendReport(evenUnchecked: true));
    }

    private void Next()
    {
        index++;
        seen.Clear();
        applied = false;
        applyNote = "";
        measure = null;
        measured = false;
        levelAccepted = false;
        fansBefore = "";
        fanStopped = 0;
        fanQuestion = false;
        lblLive.ForeColor = Theme.Accent;
        if (index >= steps.Count) { ShowDone(); return; }
        if (Current.Kind is StepKind.Change or StepKind.Measure && !consented) { ShowConsent(); return; }
        page = Page.Step;
        lblStep.Text = $"Step {index + 1} of {steps.Count} · " + Current.Kind switch
        {
            StepKind.Readings => "readings, nothing changes",
            StepKind.Observe => "you press a key, nothing changes",

            StepKind.Measure => "Wyvern measures this under load, then puts it back",
            _ => "Wyvern changes this briefly, then puts it back",
        };
        lblTitle.Text = Current.Title;
        lblBody.Text = Current.Instruction;
        lblQuestion.Text = Current.Question;
        lblLive.Text = "";
        if (Current.Kind == StepKind.Change)
            SetButtons(primary: "Change it", answers: false, skip: true);

        else if (Current.Kind == StepKind.Measure)
        {
            SetButtons(primary: "Run it", answers: false, skip: true);
            var step = Current;
            app.VerifyLevelNames(step, (now, test) =>
            {
                if (IsDisposed || page != Page.Step || Current != step) return;
                levelNow = now;
                levelTest = test;
                lblLive.Text = $"Now: {now}. Test: {test}.";
            });
        }
        else
            SetButtons(primary: null, answers: true, skip: true);
        poll.Start();
        Poll();
    }

    private void ShowConsent()
    {
        page = Page.Consent;
        poll.Stop();
        lblStep.Text = "Before the next steps";
        lblTitle.Text = "Short tests";
        lblBody.Text = "The next steps change one setting at a time for a few seconds, then put it back. " +
                       "If you close this window, anything still changed is put back too.";
        lblLive.Text = "";
        lblQuestion.Text = "Run the tests?";
        SetButtons(primary: "Continue", answers: false, skip: true, skipText: "Finish");
    }

    private void ShowDone()
    {
        page = Page.Done;
        poll.Stop();
        if (!ended)
        {
            ended = true;
            app.VerifyEnd(results);
        }
        int yes = results.Count(r => r.Answer == StepAnswer.Yes), no = results.Count(r => r.Answer == StepAnswer.No);
        // Honest about the one thing that matters most: whether everything really went back.
        var notBack = results.Any(r => r.Notes.Contains("NOT put back", StringComparison.Ordinal));
        var tally = $"{yes} confirmed, {no} not working, {results.Count - yes - no} skipped. " +
                    (notBack ? "Something was NOT put back: use Restore original settings in the main window." : "Everything is back as it was.");
        // "Ready" needs at least one setting actually confirmed by a test here, and nothing left changed.
        var tested = VerifyPlan.ProvesControl(steps, results);
        turnOn = app.CanTurnOnControl && tested && !notBack;
        lblStep.Text = "Finished";
        lblLive.ForeColor = Theme.Accent;
        lblQuestion.ForeColor = Theme.ForeMain;
        if (turnOn)
        {
            // A laptop without a profile: what was confirmed here is enough to control it.
            lblTitle.Text = "This laptop is ready";
            lblBody.Text = tally + "\n\nWyvern Center can now control this laptop. It checks each value before writing it, and " +
                           "Restore original settings undoes it all.";
            lblLive.Text = app.FanCurvesIncluded ? "Fan curves too: set your own in Edit profile." : "";
            lblQuestion.Text = "Please send the report first: it gets your model built-in support. Turn on control restarts Wyvern.";
            SetButtons(primary: "Turn on control", answers: false, skip: true, skipText: "Close");
            Extra(btnExtra1, "Send report…", SendReport);
            btnExtra1.BorderColor = Theme.Accent;
        }
        else
        {
            lblTitle.Text = "Thank you!";
            lblBody.Text = tally + "\n\nSending the report is what gets a laptop model supported, or a problem looked at.";
            lblLive.Text = "";
            lblQuestion.Text = $"It goes to {VerifyPlan.ReportEmail}. {ReportDialog.ReplyPromise}";
            SetButtons(primary: "Send report…", answers: false, skip: true, skipText: "Close");
        }
        btnPrimary.Activated = true;
    }

    private bool turnOn;

    /// <summary>Creates the report and opens the window with every way to send it.</summary>
    private void SendReport() => SendReport(false);

    /// <param name="evenUnchecked">From the first page: send what Wyvern reads without running the check.</param>
    private void SendReport(bool evenUnchecked) => ReportDialog.Show(app, this, (text, failed) =>
    {
        if (IsDisposed) return;
        btnPrimary.Enabled = btnExtra1.Enabled = text is null || failed;
        if (text is null) return;
        lblLive.ForeColor = failed ? Theme.Warn : Theme.ForeMain;
        lblLive.Text = text;
    }, evenUnchecked || page == Page.Done);

    private void Extra(RButton button, string text, Action action)
    {
        button.Text = text;
        button.Visible = button.Enabled = true;
        if (button == btnExtra1) extra1 = action; else extra2 = action;
    }

    // ---- Buttons ----------------------------------------------------------------------------------

    private void Primary()
    {
        switch (page)
        {
            case Page.Intro:
                btnPrimary.Enabled = false;
                app.VerifyBegin(ok =>
                {
                    if (IsDisposed) return;
                    started = true;
                    if (!ok) consented = false; // readings still work; the test steps will say they can't run
                    Next();
                });
                break;
            case Page.Consent:
                consented = true;
                index--;
                Next();
                break;
            case Page.Step when Current.Kind == StepKind.Measure && measured:
                Next();
                break;
            case Page.Step when Current.Kind == StepKind.Measure && measure is null:
                StartMeasure();
                break;
            case Page.Step when Current.Kind == StepKind.Change && !applied:
                btnPrimary.Enabled = btnSkip.Enabled = false;
                lblLive.Text = "Changing it…";
                if (FanStep(Current)) app.VerifySensors(text => fansBefore = text.Replace("\n", " / ")); // queued before the change
                app.VerifyApply(Current, (ok, note) =>
                {
                    if (IsDisposed) return;
                    applied = true;
                    applyNote = note;
                    if (ok)
                    {
                        lblLive.Text = "Changed. " + Trim(note);
                        SetButtons(primary: null, answers: true, skip: true);
                    }
                    else
                    {
                        lblLive.ForeColor = Theme.Warn;
                        lblLive.Text = "Couldn't change it: " + Trim(note);
                        SetButtons(primary: null, answers: false, skip: true, skipText: "Next");
                    }
                });
                break;
            case Page.Done when turnOn:
                btnPrimary.Enabled = btnExtra1.Enabled = false;
                lblQuestion.Text = "Restarting Wyvern Center…";
                if (app.TurnOnControl() is { } problem)
                {
                    lblQuestion.ForeColor = Theme.Warn;
                    lblQuestion.Text = problem;
                    btnPrimary.Enabled = btnExtra1.Enabled = true;
                }
                break;
            case Page.Done:
                SendReport();
                break;
        }
    }

    private void Answer(StepAnswer answer)
    {
        if (page == Page.Consent) { SkipAllChanges(); return; }
        if (page == Page.Done) { Close(); return; }
        poll.Stop();
        var step = Current;
        if (step.Kind == StepKind.Measure)
        {
            if (measure is not null) FinishMeasure("stopped by you");
            else { Record(step, StepAnswer.Skipped, "not run"); Next(); }
            return;
        }
        if (step.Kind == StepKind.Change && applied)
        {
            SetButtons(primary: null, answers: false, skip: false);
            lblLive.Text = "Putting it back…";
            app.VerifyRevert(step, (ok, note) =>
            {
                if (IsDisposed) return;
                var fans = FanStep(step) ? $"fans before: {(fansBefore == "" ? "no reading" : fansBefore)}, during: {(seen.Count == 0 ? "no reading" : seen[^1])}; " : "";
                Record(step, answer, $"{applyNote}; {fans}{note}" + (ok ? "" : " (NOT put back)"));
                lblLive.ForeColor = Theme.Accent;
                Next();
            });
            return;
        }
        var saw = seen.Count == 0 ? "no reading" : string.Join(" → ", seen);
        Record(step, answer, step.Kind == StepKind.Change ? "not changed" : VerifyPlan.ReadingsNote(saw, fanQuestion, answer));
        Next();
    }

    private void SkipAllChanges()
    {
        for (; index < steps.Count; index++)
            if (steps[index].Kind is StepKind.Change or StepKind.Measure) Record(steps[index], StepAnswer.Skipped, "tests not run");
        ShowDone();
    }

    private void Record(VerifyStep step, StepAnswer answer, string notes, bool accepted = false) => results.Add(new VerifyResult(step.Id, step.Title, answer, notes, accepted));

    // ---- Measure step ---------------------------------------------------------------------------
    // Full CPU load in the current level, then in the test level (ModeMeasurement decides when). Samples come from the
    // app's monitor while this window is a viewer. Every way out stops the load and puts the level back.

    private void StartMeasure()
    {
        measure = new ModeMeasurement(DateTime.Now);
        powerSource = SystemInformation.PowerStatus.PowerLineStatus switch
        {
            PowerLineStatus.Online => "plugged in",
            PowerLineStatus.Offline => "on battery",
            _ => "power source unknown",
        };
        firmwareBefore = firmwareDuring = null;
        SetButtons(primary: null, answers: false, skip: true, skipText: "Stop");
        lblQuestion.Text = "Running. The fans may get louder.";
        app.SampleArrived += OnSample;
        app.AddViewer();
        viewing = true;
        app.VerifyLoad(true);
        lblLive.Text = measure.Progress(DateTime.Now, null, levelNow);
    }

    private void OnSample()
    {
        if (IsDisposed || page != Page.Step || measure is not { Phase: < 3 } m || app.LastSample is not { } s) return;
        var now = DateTime.Now;
        switch (m.Sample(s, now, app.FailsafeEngaged))
        {
            case MeasureEvent.SwitchNow:
                lblLive.Text = $"Switching to {levelTest}…";
                btnSkip.Enabled = false;
                var step = Current;
                app.VerifySnapshot(snap => firmwareBefore = snap); // queued before the switch, so it reads the old level
                app.VerifyApply(step, (ok, note) =>
                {
                    if (IsDisposed) return;
                    applied = true;
                    applyNote = note;
                    levelAccepted = ok;
                    btnSkip.Enabled = true;
                    if (m.Phase == 3) { app.VerifyRevert(step, (_, _) => { }); return; } // ended while switching
                    if (ok) m.Switched(DateTime.Now);
                    else FinishMeasure("couldn't switch the level: " + Trim(note));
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
            case MeasureEvent.Stopped when !applied:
                // Too hot before the switch: without any load, at least check that the level can be set.
                app.VerifyLoad(false);
                btnSkip.Enabled = false;
                lblLive.Text = "Too hot to measure. Checking the level can be set…";
                app.VerifyApply(Current, (ok, note) =>
                {
                    if (IsDisposed) return;
                    applied = true;
                    applyNote = note;
                    levelAccepted = ok;
                    FinishMeasure(m.StopReason);
                });
                break;
            case MeasureEvent.Stopped:
                FinishMeasure(m.StopReason);
                break;
            default:
                if (m.SnapshotDue(now)) app.VerifySnapshot(snap => firmwareDuring = snap);
                lblLive.Text = m.Progress(now, s, m.Phase == 1 ? levelNow : levelTest);
                break;
        }
    }

    private void FinishMeasure(string? stopped)
    {
        if (measure is not { } m || measured) return;
        m.Stop(stopped ?? "finished");
        StopLoad();
        var step = Current;
        var (answer, summary) = stopped is null
            ? ModeMeasurement.Verdict(m.Before, m.After, levelNow, levelTest, m.LoadShare)
            : (StepAnswer.Skipped, "stopped: " + stopped);
        SetButtons(primary: null);
        lblLive.Text = "Putting your level back…";

        void Show(string revertNote)
        {
            if (IsDisposed) return;
            // For a level that changes nothing (or only late), the report needs more than two averages.
            var diagnostics = new[]
            {
                m.Trace(levelNow, levelTest),
                m.LoadShare < 1 ? $"with {m.LoadShare * 100:F0} % of the CPU's threads (hotter at more)" : "",
                powerSource,
                m.Phase == 3 && applied ? $"firmware bytes changed by the switch: {FirmwareSnapshot.Diff(firmwareBefore, firmwareDuring)}" : "",
            };
            Record(step, answer, string.Join("; ", new[] { summary }.Concat(diagnostics).Concat(new[] { applyNote, revertNote }).Where(n => n != "")), levelAccepted);
            measured = true;
            lblLive.ForeColor = answer == StepAnswer.Yes ? Theme.Accent : Theme.Warn;
            lblLive.Text = answer switch
            {
                StepAnswer.Yes => "Works: the level changed the CPU's power.",
                StepAnswer.No => "No clear difference between the levels.",
                _ when levelAccepted => "The level can be set, but its effect wasn't measured.",
                _ => "Couldn't measure it" + (stopped is null ? "." : $": {stopped}."),
            };
            lblQuestion.Text = (m.Before is null ? "" : $"{levelNow}: {ModeMeasurement.Show(m.Before)}\n") +
                               (m.After is null ? "" : $"{levelTest}: {ModeMeasurement.Show(m.After)}");
            SetButtons(primary: "Next");
        }
        if (applied) app.VerifyRevert(step, (ok, note) => Show(note + (ok ? "" : " (NOT put back)")));
        else Show("");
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
        if (polling || page != Page.Step || IsDisposed) return;
        var step = Current;
        if (step.Kind == StepKind.Measure) return; // the MSI level measurement takes its readings itself
        if (step.Kind == StepKind.Change && !applied) return;
        polling = true;
        if (step.Setting is null || FanStep(step))
            app.VerifySensors((text, stopped) =>
            {
                polling = false;
                if (IsDisposed || page != Page.Step || Current != step) return;
                Seen(text.Replace("\n", " / "));
                fanStopped = stopped ? fanStopped + 1 : 0;
                if (step.Kind == StepKind.Readings && !fanQuestion && fanStopped >= VerifyPlan.FanStoppedReadings)
                {
                    fanQuestion = true;
                    lblBody.Text = step.Instruction + " " + VerifyPlan.FanStoppedAdvice;
                    lblQuestion.Text = VerifyPlan.FanStoppedQuestion;
                }
                lblLive.Text = step.Kind == StepKind.Readings ? text : "Changed. " + text.Replace("\n", " · ");
            });
        else
            app.VerifyTrack(step.Setting, (text, changes) =>
            {
                polling = false;
                if (IsDisposed || page != Page.Step || Current != step) return;
                Seen(text);
                if (step.Kind == StepKind.Observe)
                    lblLive.Text = $"Now: {text}" + (changes > 0 ? $"   ·   changed {changes}×" : "   ·   waiting for a change");
                else lblLive.Text = $"Now: {text}";
            });
    }

    private void Seen(string value)
    {
        if (seen.Count == 0 || seen[^1] != value) seen.Add(value);
        if (seen.Count > 12) seen.RemoveAt(1);
    }

#if DEBUG
    // For Demo.RunShots: what the window shows, and its buttons' actions, without any mouse or keyboard input.
    internal string DemoTitle => lblTitle.Text;
    internal string DemoLive => lblLive.Text;
    internal string? DemoPrimary => btnPrimary.Visible && btnPrimary.Enabled ? btnPrimary.Text : null;
    internal void DemoClickPrimary() => Primary();
    internal void DemoAnswer(StepAnswer answer) => Answer(answer);
    internal void DemoClickExtra1() => extra1?.Invoke();
#endif

    private void SetButtons(string? primary, bool answers = false, bool skip = false, string skipText = "Skip")
    {
        btnExtra1.Visible = btnExtra2.Visible = false; // the last page turns them on itself
        btnPrimary.Visible = btnPrimary.Enabled = primary is not null;
        if (primary is not null) btnPrimary.Text = primary;
        btnYes.Visible = btnNo.Visible = btnYes.Enabled = btnNo.Enabled = answers;
        btnSkip.Visible = btnSkip.Enabled = skip;
        btnSkip.Text = skipText;
    }

    private static string Trim(string note) => note.Length > 120 ? note[..117] + "…" : note;
}
