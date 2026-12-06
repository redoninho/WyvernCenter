using WyvernCenter.Core.Features;
using WyvernCenter.UI;

namespace WyvernCenter;

/// <summary>Auto mode's choices: which profile each activity uses, on the charger and on battery. Changes save at once.</summary>
public sealed class AutoProfilesForm : Form
{
    private static readonly Activity[] Activities = { Activity.Away, Activity.Light, Activity.Working, Activity.Gaming };

    private static string Explain(Activity a) => a switch
    {
        Activity.Away => "No keyboard, mouse or touch input for 5 minutes, the CPU almost idle and nothing full-screen. Any input ends it at once.",
        Activity.Light => "You're using the laptop, but the CPU has little to do: browsing, writing, videos (full-screen too).",
        Activity.Working => "The CPU has been busy for about ten seconds: at least one core's worth (a single-threaded job counts), " +
                            "including work running behind a video or another window.",
        _ => "A full-screen app that keeps the CPU busy, or a game in exclusive full-screen.",
    };

    private readonly AppController app;
    private readonly List<(Activity Activity, bool OnAc, RDropdown Box)> boxes = new();
    private readonly Label lblNow;
    private List<string> ids = new();

    public AutoProfilesForm(AppController app)
    {
        this.app = app;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Theme.FormBack;
        ForeColor = Theme.ForeMain;
        Font = Theme.UiFont(10.5f);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        Text = "Auto mode profiles";
        Icon = app.AppIcon;

        var L = new UiLayout(this, 470);
        L.Space(12);
        L.Header(Glyphs.Refresh, "Auto mode profiles",
            "Auto mode looks every 2 seconds at three things: how long since you last used the keyboard or mouse, how busy the CPU is, " +
            "and whether a full-screen app is in front. It moves to a busier activity within seconds and back down only after a minute of calm, " +
            "so short bursts (opening an app) don't switch anything. Nothing is sent anywhere; app names aren't looked at.");
        var intro = L.Text("Pick the profile for each activity. The CPU itself still speeds up instantly when you click or type: " +
                           "these choices are about fans, heat and battery. Hover a name for what counts as it.", Theme.ForeDim, 9f, 40);
        intro.UseMnemonic = false;
        L.Space(4);
        L.Row(3, 20, i => new Label
        {
            Text = i == 0 ? "" : i == 1 ? "On the charger" : "On battery",
            ForeColor = Theme.ForeDim,
            Font = Theme.UiFont(9f),
            TextAlign = ContentAlignment.BottomLeft,
        });
        foreach (var a in Activities)
        {
            var activity = a;
            L.Row(3, 32, i =>
            {
                if (i == 0)
                {
                    var name = new Label
                    {
                        Text = AppController.ActivityName(activity),
                        ForeColor = Theme.ForeMain,
                        Font = Theme.UiFont(10f),
                        TextAlign = ContentAlignment.MiddleLeft,
                        Cursor = Cursors.Help,
                    };
                    L.Tip(name, Explain(activity));
                    return (Control)name;
                }
                var onAc = i == 1;
                var box = new RDropdown();
                box.SelectedIndexChanged += (_, _) =>
                {
                    if (box.SelectedIndex >= 0 && box.SelectedIndex < ids.Count) app.SetAutoChoice(activity, onAc, ids[box.SelectedIndex]);
                };
                boxes.Add((activity, onAc, box));
                return box;
            });
        }
        L.Space(6);
        lblNow = L.Text("", Theme.ForeMain, 9f, 22);
        lblNow.UseMnemonic = false;
        lblNow.AutoEllipsis = true;
        var close = L.Add(new RButton { Text = "Close", BorderColor = Theme.Accent }, 30);
        close.Click += (_, _) => Close();
        L.Space(12);
        ClientSize = new Size(L.Width, L.Y);
        ResumeLayout(false);

        app.StateChanged += Sync;
        app.ProfilesChanged += Sync;
        Sync();
    }

    private void Sync()
    {
        if (IsDisposed) return;
        var newIds = app.Store.Profiles.Select(p => p.Id).ToList();
        var names = app.Store.Profiles.Select(p => p.Name).ToList();
        var relist = !newIds.SequenceEqual(ids) || boxes.Any(b => !b.Box.Items.SequenceEqual(names));
        ids = newIds;
        foreach (var (activity, onAc, box) in boxes)
        {
            if (relist)
            {
                box.Items.Clear();
                box.Items.AddRange(names);
            }
            box.SetSilently(Math.Max(0, ids.IndexOf(app.AutoChoices.For(activity, onAc))));
            box.Invalidate();
        }
        lblNow.Text = app.AutoOn
            ? $"Now: {AppController.ActivityName(app.AutoActivity)}" + (app.AutoReason != "" ? $" ({app.AutoReason})" : "") + (app.ActiveProfile is { } now ? $" → {now.Name}" : "")
            : "Auto mode is off: turn it on in the main window or the tray menu.";
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(Handle);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            app.StateChanged -= Sync;
            app.ProfilesChanged -= Sync;
        }
        base.Dispose(disposing);
    }
}
