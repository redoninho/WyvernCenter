using WyvernCenter.UI;

namespace WyvernCenter;

/// <summary>Instead of <see cref="KeyboardForm"/> where there is no RGB keyboard Wyvern can colour: says so, and how to get it added.</summary>
public sealed class KeyboardNoteForm : ScrollForm
{
    public const string MoreModels = "Support for more models is being added step by step. Send us a support report: it helps us get a fix to you, " +
                                     "usually within 24-48 hours.";

    public KeyboardNoteForm(AppController app)
    {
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
        Text = "Keyboard colours";
        Icon = app.AppIcon;

        var L = new UiLayout(this, 500);
        L.Space(12);
        L.Header(Glyphs.Keyboard, "Keyboard colours");
        var off = app.KeyboardChipFound; // it's there, but changes are switched off
        L.Text(off ? "Wyvern found your RGB keyboard, but changes are off right now. The main window says why."
            : "Wyvern doesn't see an RGB keyboard it can control on this laptop. If yours has a single colour, that's normal: " +
              "use the brightness buttons.", Theme.ForeMain, 9.5f, 62).UseMnemonic = false;
        if (!off)
        {
            L.Space(4);
            L.Header(Glyphs.Info, "Do you have an RGB keyboard?");
            L.Text(MoreModels, Theme.ForeDim, 9.5f, 62).UseMnemonic = false;
            AddReportButton(L, app, this);
        }
        L.Add(new RButton { Text = "Close", BorderColor = Theme.Accent }, 32).Click += (_, _) => Close();
        L.Space(12);
        ClientSize = new Size(L.Width, L.Y);
        ResumeLayout(false);
    }

    /// <summary>"Send support report…"; its own text shows the progress.</summary>
    internal static void AddReportButton(UiLayout L, AppController app, Form owner)
    {
        const string label = "Send support report…";
        var button = L.Add(new RButton { Text = label, BorderColor = Theme.Accent }, 32);
        // Without the full check first: the report has the keyboard's chip either way.
        button.Click += (_, _) => ReportDialog.Show(app, owner, (text, failed) =>
        {
            if (owner.IsDisposed) return;
            button.Enabled = text is null || failed;
            button.Text = text ?? label;
        }, evenUnchecked: true);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(Handle);
    }
}
