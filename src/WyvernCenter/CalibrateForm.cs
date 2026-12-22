using WyvernCenter.Core.Features;
using WyvernCenter.Core.Verify;
using WyvernCenter.UI;

namespace WyvernCenter;

/// <summary>
/// "Setting up Wyvern for your laptop": the first thing a new user sees. It runs by itself (see <see cref="Calibration"/>)
/// with a live list, and ends on what works here. Skipping or closing it changes nothing about what Wyvern can do.
/// </summary>
public sealed class CalibrateForm : ScrollForm
{
    private readonly AppController app;
    private readonly Label lblTitle, lblIntro, lblResult;
    private readonly List<(Label Mark, Label Title, Label Detail)> rows = new();
    private readonly RButton btnMain, btnAgain, btnSend;
    private readonly Panel track, bar;
    private readonly System.Windows.Forms.Timer blink = new() { Interval = 350 };
    private IReadOnlyList<CalibrationLine> lines = Array.Empty<CalibrationLine>();
    private int tick;
    private bool running, closing;
    private string? stoppedWhy;

    public CalibrateForm(AppController app)
    {
        this.app = app;
        Text = "Wyvern Center set-up";
        Icon = app.AppIcon;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.FormBack;
        ForeColor = Theme.ForeMain;
        Font = Theme.UiFont(10f);

        int w = Theme.S(540), pad = Theme.S(22), inner = w - 2 * pad, y = Theme.S(20);
        Label Text_(int height, float size, Color color, FontStyle style = FontStyle.Regular)
        {
            var l = new Label { Bounds = new Rectangle(pad, y, inner, Theme.S(height)), Font = Theme.UiFont(size, style), ForeColor = color, UseMnemonic = false };
            Controls.Add(l);
            y += Theme.S(height);
            return l;
        }
        lblTitle = Text_(30, 14f, Theme.ForeMain, FontStyle.Bold);
        lblTitle.Text = "Setting up Wyvern for your laptop";
        lblIntro = Text_(42, 9.5f, Theme.ForeDim);
        y += Theme.S(8);
        track = new Panel { Bounds = new Rectangle(pad, y, inner, Theme.S(3)), BackColor = Theme.BorderSecond };
        bar = new Panel { Bounds = new Rectangle(0, 0, 0, Theme.S(3)), BackColor = Theme.Accent };
        track.Controls.Add(bar);
        Controls.Add(track);
        y += Theme.S(16);

        int rowHeight = Theme.S(32), markWidth = Theme.S(28), titleWidth = Theme.S(190);
        for (var i = 0; i < 6; i++, y += rowHeight)
        {
            Label Cell(int x, int width, float size, FontStyle style = FontStyle.Regular)
            {
                var l = new Label
                {
                    Bounds = new Rectangle(x, y, width, rowHeight), Font = Theme.UiFont(size, style), TextAlign = ContentAlignment.MiddleLeft,
                    UseMnemonic = false, AutoEllipsis = true,
                };
                Controls.Add(l);
                return l;
            }
            rows.Add((Cell(pad, markWidth, 11f, FontStyle.Bold), Cell(pad + markWidth, titleWidth, 10f),
                Cell(pad + markWidth + titleWidth, inner - markWidth - titleWidth, 9f)));
        }
        y += Theme.S(10);
        lblResult = Text_(76, 10.5f, Theme.ForeMain, FontStyle.Bold);
        y += Theme.S(8);

        int bh = Theme.S(38), gap = Theme.S(8), side = Theme.S(126);
        btnMain = new RButton { Bounds = new Rectangle(w - pad - Theme.S(170), y, Theme.S(170), bh), BorderColor = Theme.Accent };
        btnSend = new RButton { Text = "Send the result to us", Font = Theme.UiFont(9f), Secondary = true, Bounds = new Rectangle(pad, y, Theme.S(184), bh), BorderColor = Theme.ButtonMain };
        btnAgain = new RButton { Text = "Run again", Font = Theme.UiFont(9f), Secondary = true, Bounds = new Rectangle(btnSend.Right + gap, y, btnMain.Left - 2 * gap - btnSend.Right, bh), BorderColor = Theme.ButtonMain };
        Controls.AddRange(new Control[] { btnMain, btnSend, btnAgain });
        ClientSize = new Size(w, y + bh + Theme.S(20));
        // Last, so everything above is scaled with it.
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        int logo = Theme.S(300);
        BackgroundImage = LogoBackdrop.Make(ClientSize, BackColor, new Rectangle(w - logo - Theme.S(10), Theme.S(70), logo, logo), 0.13f);
        BackgroundImageLayout = ImageLayout.None;
        DoubleBuffered = true;
        LogoBackdrop.SeeThroughLabels(this);

        btnMain.Click += (_, _) => // Skip while running, "Open Wyvern" afterwards: the main window may be closed by then
        {
            var open = !running;
            Close();
            if (open) app.ShowMain();
        };
        btnAgain.Click += (_, _) => Start();
        btnSend.Click += (_, _) =>
        {
            var before = lblResult.Text;
            ReportDialog.Show(app, this, (text, failed) =>
            {
                if (IsDisposed) return;
                btnSend.Enabled = text is null || failed;
                lblResult.Text = text ?? before;
            }, evenUnchecked: true);
        };
        blink.Tick += (_, _) => { tick++; Draw(); };
        app.CheckStopped += OnStopped;
        HandleCreated += (_, _) => Theme.DarkTitleBar(Handle);
        Shown += (_, _) => { if (!running && lines.Count == 0) Start(); };
        FormClosed += (_, _) =>
        {
            closing = true;
            app.CheckStopped -= OnStopped;
            blink.Dispose();
            if (running) app.StopCalibration();
        };
    }

    private void OnStopped(string why) => stoppedWhy = why;

    internal void Start()
    {
        running = true;
        stoppedWhy = null;
        lblTitle.Text = "Setting up Wyvern for your laptop";
        lblIntro.Text = "This takes a minute at most and needs nothing from you. Each setting is changed for a moment, then put back." +
                        (app.MsiApps.Any(s => s.Running) ? " Please close MSI Center or Dragon Center: it can get in the way." : "");
        lblIntro.ForeColor = Theme.ForeDim;
        lblResult.Text = "";
        btnMain.Text = "Skip";
        btnMain.Activated = false;
        btnSend.Visible = btnAgain.Visible = false;
        blink.Start();
        app.RunCalibration(l => { if (!closing) { lines = l; Draw(); } }, (result, notBack) => { if (!closing) ShowResult(result, notBack); });
    }

    private void ShowResult(CalibrationResult result, IReadOnlyList<string> notBack)
    {
        running = false;
        lines = result.Lines;
        blink.Stop();
        lblTitle.Text = result.Finished ? "Your laptop is ready" : "Set-up stopped";
        lblIntro.Text = VerifyPlan.NotBackText(notBack) ?? (!result.Finished ? "Everything is back as it was." : "Everything is back as it was. Pick a profile in the main window to start.");
        lblIntro.ForeColor = notBack.Count > 0 ? Theme.Warn : Theme.ForeDim;
        lblResult.Text = stoppedWhy is { } why ? $"Stopped because {why}. Wyvern works without this; you can calibrate any time." : result.Headline;
        btnMain.Text = "Open Wyvern";
        btnMain.Activated = true;
        btnSend.Visible = result.Finished;
        btnSend.Enabled = true;
        btnAgain.Visible = true;
        Draw();
    }

    private void Draw()
    {
        for (var i = 0; i < rows.Count && i < lines.Count; i++)
        {
            var (mark, title, detail) = rows[i];
            var l = lines[i];
            (mark.Text, mark.ForeColor) = l.State switch
            {
                CalibrationState.Works => ("✓", Theme.InUse),
                CalibrationState.NotAvailable => ("–", Theme.ForeDim),
                CalibrationState.Unsure => ("?", Theme.Warn),
                CalibrationState.Running => (tick % 2 == 0 ? "»" : " ", Theme.Accent),
                _ => ("·", Theme.ForeDim),
            };
            title.Text = l.Title;
            title.ForeColor = l.State is CalibrationState.Waiting or CalibrationState.NotAvailable ? Theme.ForeDim : Theme.ForeMain;
            detail.Text = l.State == CalibrationState.Works && l.Detail == "" ? "works" : l.State == CalibrationState.Running && l.Detail == "" ? "checking…" : l.Detail;
            detail.ForeColor = l.State == CalibrationState.Running ? Theme.ForeMain : Theme.ForeDim;
        }
        var done = lines.Count(l => l.State is not (CalibrationState.Waiting or CalibrationState.Running));
        bar.SetBounds(0, 0, track.Width * done / rows.Count, track.Height);
    }

#if DEBUG
    // For Demo.RunShots: no mouse or keyboard input.
    internal bool DemoRunning => running;
    internal string DemoLines => string.Join(", ", lines.Select(l => $"{l.Id} {l.State} {l.Detail}"));
    internal string DemoResult => lblResult.Text;
    internal void DemoClickMain() => btnMain.PerformClick();
    internal void DemoShow(CalibrationResult result, IReadOnlyList<string> notBack, string? why = null)
    {
        stoppedWhy = why;
        ShowResult(result, notBack);
    }
    internal string DemoLine(string id) => lines.FirstOrDefault(l => l.Id == id)?.State.ToString() ?? "";
#endif
}
