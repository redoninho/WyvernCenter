using WyvernCenter.UI;

namespace WyvernCenter;

/// <summary>"A new version is out": comes up by itself near the tray, without taking the keyboard from what the user is doing.</summary>
public sealed class UpdateForm : ScrollForm
{
    private readonly AppController app;
    private readonly Label lblStatus;
    private readonly RButton btnUpdate, btnLater, btnSkip;
    private bool started;

    protected override bool ShowWithoutActivation => true;

    public UpdateForm(AppController app, string version)
    {
        this.app = app;
        Text = "Wyvern Center update";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.FormBack;
        ForeColor = Theme.ForeMain;
        Font = Theme.UiFont(10f);
        Icon = app.AppIcon;

        int pad = Theme.S(20), w = Theme.S(470), inner = w - 2 * pad, gap = Theme.S(8), bh = Theme.S(36), y = Theme.S(16);
        Label Line(string text, int height, float size, FontStyle style, Color color)
        {
            var l = new Label { Text = text, UseMnemonic = false, Font = Theme.UiFont(size, style), ForeColor = color, Bounds = new Rectangle(pad, y, inner, Theme.S(height)) };
            Controls.Add(l);
            y += Theme.S(height) + Theme.S(4);
            return l;
        }
        Line($"Version {version} is out", 28, 13f, FontStyle.Bold, Theme.ForeMain);
        Line($"You have {AppController.Version}. Wyvern downloads it, restarts by itself and keeps your profiles and settings.", 44, 9.5f, FontStyle.Regular, Theme.ForeDim);
        lblStatus = Line("", 40, 9f, FontStyle.Regular, Theme.ForeMain);

        var bw = (inner - 2 * gap) / 3;
        btnSkip = new RButton { Text = "Skip this one", Secondary = true, BorderColor = Theme.ButtonMain, Bounds = new Rectangle(pad, y, bw, bh) };
        btnLater = new RButton { Text = "Later", Secondary = true, BorderColor = Theme.ButtonMain, Bounds = new Rectangle(pad + bw + gap, y, bw, bh) };
        btnUpdate = new RButton { Text = "Update now", BorderColor = Theme.Accent, Activated = true, Bounds = new Rectangle(pad + 2 * (bw + gap), y, inner - 2 * (bw + gap), bh) };
        Controls.AddRange(new Control[] { btnUpdate, btnLater, btnSkip });
        ClientSize = new Size(w, y + bh + Theme.S(18));
        // Last, so everything above is scaled with it.
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        btnUpdate.Click += (_, _) => { started = true; app.InstallUpdate(); Sync(); };
        btnLater.Click += (_, _) => Close();
        btnSkip.Click += (_, _) => { app.SkipUpdate(); Close(); };
        HandleCreated += (_, _) => Theme.DarkTitleBar(Handle);
        app.StateChanged += Sync;
        FormClosed += (_, _) => app.StateChanged -= Sync;
        Sync();
    }

    /// <summary>Follows the download; a failure stays readable here and can be tried again.</summary>
    private void Sync()
    {
        if (IsDisposed) return;
        var failed = started && !app.UpdateBusy && app.UpdateStatusIsError;
        lblStatus.Text = started ? app.UpdateStatus : "";
        lblStatus.ForeColor = failed ? Theme.Warn : Theme.ForeMain;
        btnUpdate.Enabled = !app.UpdateBusy;
        btnUpdate.Text = failed ? "Try again" : "Update now";
        btnSkip.Enabled = !app.UpdateBusy;
        btnLater.Text = started && app.UpdateBusy ? "Hide" : "Later";
    }
}
