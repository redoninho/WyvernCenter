using WyvernCenter.Core.Verify;

namespace WyvernCenter.UI;

/// <summary>
/// "Send support report": the report is already saved and its text copied; this window offers every way to get it to
/// the developer (Gmail, Outlook.com, the PC's email app, by hand, or GitHub) and says where it goes and when to
/// expect an answer. Wyvern sends nothing itself.
/// </summary>
public static class ReportDialog
{
    public const string ReplyPromise = "We try to reply within 24 hours.";

    /// <param name="folder">The folder holding report.md and dsdt.aml.</param>
    /// <param name="report">report.md's text (put on the clipboard here).</param>
    public static Form Create(AppController app, string folder, string report)
    {
        var form = new ScrollForm
        {
            Text = "Send support report",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.CenterParent,
            BackColor = Theme.FormBack,
            ForeColor = Theme.ForeMain,
            Font = Theme.UiFont(10f),
        };
        int pad = Theme.S(18), w = Theme.S(500), inner = w - 2 * pad, gap = Theme.S(8), bh = Theme.S(36), y = Theme.S(14);
        Label Text(string text, int height, float size = 9.5f, FontStyle style = FontStyle.Regular, Color? color = null)
        {
            var l = new Label
            {
                Text = text, UseMnemonic = false, Font = Theme.UiFont(size, style), ForeColor = color ?? Theme.ForeMain,
                Bounds = new Rectangle(pad, y, inner, Theme.S(height)),
            };
            form.Controls.Add(l);
            y += Theme.S(height) + Theme.S(4);
            return l;
        }
        RButton[] Buttons(params (string Text, Action Act, bool Accent, bool Enabled)[] buttons)
        {
            var bw = (inner - (buttons.Length - 1) * gap) / buttons.Length;
            var made = buttons.Select((b, i) =>
            {
                var button = new RButton
                {
                    Text = b.Text, Enabled = b.Enabled, BorderColor = b.Accent ? Theme.Accent : Theme.ButtonMain,
                    Bounds = new Rectangle(pad + i * (bw + gap), y, i == buttons.Length - 1 ? inner - i * (bw + gap) : bw, bh),
                };
                button.Click += (_, _) => b.Act();
                return button;
            }).ToArray();
            form.Controls.AddRange(made);
            y += bh + Theme.S(6);
            return made;
        }

        var status = new Label { UseMnemonic = false, Font = Theme.UiFont(9f, FontStyle.Bold), ForeColor = Theme.InUse };
        void Say(string text, bool ok = true)
        {
            status.ForeColor = ok ? Theme.InUse : Theme.Warn;
            status.Text = text;
        }
        const string next = "A new email is opening: paste the report with Ctrl + V, then send.";
        void Email(Action open)
        {
            TryCopy(report);
            open();
            Say(next);
        }

        var copied = TryCopy(report);
        // The ACPI table can't be read on every laptop: then there is only the report text, and nothing to attach.
        var hasTable = File.Exists(Path.Combine(folder, "dsdt.aml"));
        Text("Your report is ready", 26, 13f, FontStyle.Bold);
        Text("Your laptop's model, its readings, what the check found and what Wyvern changed. No serial numbers or " +
             "personal data. Wyvern sends nothing itself: pick a way below.", 58);
        Text($"Send it to   {VerifyPlan.ReportEmail}", 26, 12f, FontStyle.Bold, Theme.Accent);
        Text(ReplyPromise, 20, 9f, color: Theme.ForeDim);
        y += Theme.S(8);

        // 1. A new email, already addressed.
        Text("1.  Open a new email, already addressed", 22, 10f, FontStyle.Bold);
        var app2 = SupportLinks.EmailApp;
        Buttons(
            ("Gmail", () => Email(() => SupportLinks.EmailWithGmail(app.ModelName, app.FirmwareId, hasTable)), true, true),
            ("Outlook.com", () => Email(() => SupportLinks.EmailWithOutlookWeb(app.ModelName, app.FirmwareId, hasTable)), true, true),
            (app2 is null ? "No email app" : Short(app2), () => Email(() => SupportLinks.EmailWithApp(app.ModelName, app.FirmwareId, hasTable)), true, app2 is not null));
        Text("Then press Ctrl + V to paste the whole report (it's already copied) and send." +
             (hasTable ? " Attaching dsdt.aml from the folder helps too." : " That's all: this laptop has no second file to attach."), 50, 8.75f, color: Theme.ForeDim);
        y += Theme.S(6);

        // 2. By hand, with any email.
        Text("2.  Or by hand, from any email", 22, 10f, FontStyle.Bold);
        Buttons(
            ("Copy address", () => { var ok = TryCopy(VerifyPlan.ReportEmail); Say(ok ? $"Copied {VerifyPlan.ReportEmail}. Paste it into \"To\", then click Copy report." : "Couldn't copy. The address is " + VerifyPlan.ReportEmail, ok); }, false, true),
            ("Copy report", () => { var ok = TryCopy(report); Say(ok ? "Report copied. Paste it into the email with Ctrl + V." : "Couldn't copy: use Open folder.", ok); }, false, true),
            ("Open folder", () => { app.OpenReportFolder(folder); Say(hasTable ? "Folder opened: report.md and dsdt.aml are the two files to attach." : "Folder opened: report.md is the file to attach."); }, false, true));
        y += Theme.S(8);

        // 3. GitHub.
        Text("3.  Or on GitHub, if you have an account", 22, 10f, FontStyle.Bold);
        Buttons(("Post on GitHub (\"Support my laptop\" form)", () =>
        {
            TryCopy(report);
            SupportLinks.Open(VerifyPlan.ReportIssueUrl);
            Say("GitHub is opening: paste the report with Ctrl + V" + (hasTable ? ", then drag dsdt.aml in from the folder." : "."));
        }, false, true));
        y += Theme.S(8);

        status.Bounds = new Rectangle(pad, y, inner - Theme.S(104), Theme.S(40));
        var close = new RButton { Text = "Close", DialogResult = DialogResult.Cancel, Bounds = new Rectangle(w - pad - Theme.S(90), y + Theme.S(2), Theme.S(90), Theme.S(34)) };
        form.Controls.AddRange(new Control[] { status, close });
        form.CancelButton = close;
        form.ClientSize = new Size(w, y + Theme.S(34) + Theme.S(18));
        // Last: set earlier, Windows Forms scales the still empty window and leaves the controls at 100 %.
        form.AutoScaleDimensions = new SizeF(96F, 96F);
        form.AutoScaleMode = AutoScaleMode.Dpi;
        form.HandleCreated += (_, _) => Theme.DarkTitleBar(form.Handle);
        Say(copied ? "Report saved and copied." : "Report saved.");
        return form;
    }

    private static string Short(string name) => name.Length <= 18 ? name : name[..17] + "…";

    /// <summary>Creates the report, then shows the window. <paramref name="busy"/> gets a progress or error line (null when done).</summary>
    /// <param name="evenUnchecked">Send what there is even though this laptop hasn't been through the check yet.</param>
    public static void Show(AppController app, Form owner, Action<string?, bool> busy, bool evenUnchecked = false)
    {
        // A report without the check's results is only raw readings: it can't get a model supported. So the check
        // comes first; its last page comes back here (and its first page offers "Report only" for anyone in a hurry).
        if (!evenUnchecked && !app.HasCheckResults && app.CanVerify)
        {
            busy("This laptop hasn't been checked yet, so the check opens first: a few minutes, and it ends with sending the report.", true); // "true": not proceeding, so the caller re-enables its button
            app.ShowVerify();
            return;
        }
        busy("Reading the firmware…", false);
        app.PrepareSupportReport((folder, report, error) =>
        {
            if (owner.IsDisposed) return;
            if (folder is null || report is null) { busy("Couldn't create the report: " + error, true); return; }
            busy(null, false);
            using var dialog = Create(app, folder, report);
            dialog.ShowDialog(owner);
        });
    }

    private static bool TryCopy(string text)
    {
#if DEBUG
        if (Demo.On) return true; // the simulated app leaves the clipboard alone
#endif
        try { Clipboard.SetText(text); return true; }
        catch { return false; }
    }
}
