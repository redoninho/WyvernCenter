using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using WyvernCenter.Core.Keyboard;
using WyvernCenter.UI;

namespace WyvernCenter;

/// <summary>Colours of an RGB keyboard: the whole keyboard or one zone at a time, and the brightness. Changes apply at once.</summary>
public sealed class KeyboardForm : ScrollForm
{
    private static readonly (string Name, LightColor Color)[] Presets =
    {
        ("White", new(255, 255, 255)), ("Red", new(255, 0, 0)), ("Orange", new(255, 128, 0)), ("Yellow", new(255, 255, 0)),
        ("Green", new(0, 255, 0)), ("Cyan", new(0, 255, 255)), ("Blue", new(0, 0, 255)), ("Purple", new(160, 0, 255)),
    };

    private readonly AppController app;
    private readonly KeyboardPicture picture;
    private readonly ColorField? field;
    private readonly TextBox? hex;
    private readonly Label lblWhat, lblStatus;
    private readonly List<RButton> swatches, levels;
    private readonly RButton? btnWhole;
    // Dragging over the colour field sends the colour a moment after the mouse rests, not on every step.
    private readonly System.Windows.Forms.Timer send = new() { Interval = 120 };
    private LightColor[] colors;
    private bool syncing;

    public KeyboardForm(AppController app)
    {
        this.app = app;
        colors = app.KeyboardZoneColors;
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

        var L = new UiLayout(this, 560);
        L.Space(12);
        L.Header(Glyphs.Keyboard, "Keyboard colours",
            "Steady colours only. They replace the keyboard's own pattern or effect, and Wyvern sets them again after a restart or sleep. " +
            "Nothing is saved in the keyboard itself.");
        picture = L.Add(new KeyboardPicture { Colors = colors }, 176);
        picture.ZoneClicked += zone => Select(picture.Selected == zone ? null : zone);
        if (colors.Length > 1)
        {
            btnWhole = L.Add(new RButton { Text = "Whole keyboard", BorderColor = Theme.Accent }, 32);
            btnWhole.Click += (_, _) => Select(null);
        }
        lblWhat = L.Text("", Theme.ForeDim, 9f, 22);
        L.Space(4);

        L.Header(Glyphs.Palette, "Colour");
        swatches = L.Row(Presets.Length, 34, i =>
        {
            var (name, c) = Presets[i];
            var b = new RButton { Text = "■", ForeColor = Color.FromArgb(c.R, c.G, c.B), BorderColor = Theme.Accent, AccessibleName = name };
            b.Click += (_, _) => Pick(c, now: true);
            L.Tip(b, name);
            return b;
        });
        if (app.KeyboardAnyColor)
        {
            field = L.Add(new ColorField(), 130);
            field.Picked += c => Pick(c, now: false);
            var code = L.Row(2, 28, i => i == 0
                ? new Label { Text = "Colour code (#RRGGBB)", ForeColor = Theme.ForeDim, Font = Theme.UiFont(9f), TextAlign = ContentAlignment.MiddleLeft }
                : (Control)new TextBox { BackColor = Theme.ButtonMain, ForeColor = Theme.ForeMain, BorderStyle = BorderStyle.FixedSingle, MaxLength = 7, AccessibleName = "Colour code" });
            hex = (TextBox)code[1];
            hex.TextChanged += (_, _) => { if (!syncing && KeyboardLightChoice.Parse(hex.Text) is { } c) Pick(c, now: false); };
        }
        L.Space(4);

        L.Header(Glyphs.Sun, "Brightness");
        levels = L.Row(4, 34, i =>
        {
            var b = new RButton { Text = new[] { "Off", "Low", "Mid", "High" }[i], BorderColor = Theme.Accent };
            b.Click += (_, _) => { send.Stop(); app.SetKeyboardLight(colors, i); };
            return b;
        });
        L.Space(4);
        lblStatus = L.Text("", Theme.ForeDim, 9f, 54);
        lblStatus.UseMnemonic = false;
        KeyboardNoteForm.AddReportButton(L, app, this);
        var last = L.Row(2, 32, i => new RButton { Text = i == 0 ? "Stop controlling it" : "Close", BorderColor = Theme.Accent });
        L.Tip(last[0], app.KeyboardCanGoBack
            ? "Wyvern forgets your colours and the keyboard goes back to the lighting saved in it."
            : "Wyvern forgets your colours. This keyboard has no safe way back to its own lighting, so it may keep these until it restarts or another program sets it.");
        last[0].Click += (_, _) => { send.Stop(); app.ForgetKeyboardLight(); };
        btnForget = last[0];
        last[1].Click += (_, _) => Close();
        L.Space(12);
        ClientSize = new Size(L.Width, L.Y);
        ResumeLayout(false);

        send.Tick += (_, _) => Send();
        app.StateChanged += Sync;
        Sync();
    }

    private readonly RButton btnForget;

    private int LevelOrFull => app.KeyboardLevel is > 0 and <= 3 and int level ? level : 3;

    private void Send()
    {
        send.Stop();
        app.SetKeyboardLight(colors, LevelOrFull);
    }

    private void Pick(LightColor color, bool now)
    {
        colors = colors.Select((c, i) => picture.Selected is null || picture.Selected == i ? color : c).ToArray();
        send.Stop();
        if (now) Send(); else send.Start();
        Show(colors);
    }

    private void Select(int? zone)
    {
        picture.Selected = zone;
        Show(colors);
    }

    private void Sync()
    {
        if (IsDisposed) return;
        if (!send.Enabled && !app.Busy) colors = app.KeyboardZoneColors; // not while the user is choosing
        Show(colors);
    }

    private void Show(LightColor[] now)
    {
        syncing = true;
        var level = app.KeyboardLevel;
        picture.Colors = now;
        picture.Percent = level is int p ? LightReports.Percent[Math.Clamp(p, 0, 3)] : 100;
        picture.Invalidate();
        var shown = picture.Selected is int z ? now[z] : now.All(c => c == now[0]) ? now[0] : (LightColor?)null;
        if (btnWhole is not null) btnWhole.Activated = picture.Selected is null;
        lblWhat.Text = now.Length == 1 ? "One colour for the whole keyboard."
            : picture.Selected is int zone ? $"Changing zone {zone + 1} of {now.Length}." : "Changing the whole keyboard. Click a part of it to change only that.";
        for (var i = 0; i < swatches.Count; i++) swatches[i].Activated = shown == Presets[i].Color;
        for (var i = 0; i < levels.Count; i++) levels[i].Activated = level == i;
        field?.Mark(shown);
        if (hex is { Focused: false }) hex.Text = shown?.ToString() ?? "";
        btnForget.Enabled = app.Settings.KeyboardLight is not null;
        lblStatus.Text = app.KeyboardProblem is { } problem ? "Didn't work: " + problem
            : app.Settings.KeyboardLight is null ? "Nothing is sent to the keyboard until you pick something."
            : "Sent. Did nothing change? " + KeyboardNoteForm.MoreModels;
        lblStatus.ForeColor = app.KeyboardProblem is null ? Theme.ForeDim : Theme.Warn;
        syncing = false;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(Handle);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (send.Enabled) Send(); // the last colour counts, also when closed at once
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            app.StateChanged -= Sync;
            send.Dispose();
        }
        base.Dispose(disposing);
    }

#if DEBUG
    public void DemoPick(int? zone, LightColor color) { Select(zone); Pick(color, now: true); }
#endif

    /// <summary>A drawing of a keyboard in its colours; a click picks the zone under the mouse.</summary>
    private sealed class KeyboardPicture : Control
    {
        // Widths of the keys in each row, in key units; every row is 18.5 units with the number pad.
        private static readonly float[][] Rows =
        {
            new[] { 1f, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1.5f, 1, 1, 1, 1 },
            new[] { 1f, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1.5f, 1, 1, 1, 1 },
            new[] { 1.5f, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 },
            new[] { 1.75f, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1.75f, 1, 1, 1, 1 },
            new[] { 2.25f, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2.25f, 1, 1, 1, 1 },
            new[] { 1.25f, 1, 1.25f, 1.25f, 5, 1.25f, 1.25f, 1.25f, 1, 1, 1, 1, 1 },
        };
        private const float Units = 18.5f;

        public LightColor[] Colors = { new(255, 255, 255) };
        public int Percent = 100;
        public int? Selected;
        public event Action<int>? ZoneClicked;

        public KeyboardPicture()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            AccessibleName = "Keyboard";
        }

        protected override void OnMouseMove(MouseEventArgs e) { Cursor = Colors.Length > 1 ? Cursors.Hand : Cursors.Default; base.OnMouseMove(e); }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (Colors.Length > 1) ZoneClicked?.Invoke(Math.Clamp(e.X * Colors.Length / Math.Max(1, Width), 0, Colors.Length - 1));
            base.OnMouseClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var s = Theme.Px(this);
            Theme.ClearToParent(g, this);
            using (var panel = new SolidBrush(Theme.Panel)) g.FillRectangle(panel, ClientRectangle);
            float pad = 8 * s, gap = 3 * s, unit = (Width - 2 * pad) / Units, row = (Height - 2 * pad) / Rows.Length;
            for (var r = 0; r < Rows.Length; r++)
            {
                var x = pad;
                foreach (var w in Rows[r])
                {
                    var left = x;
                    var right = x + w * unit;
                    // A wide key (the space bar) can lie in two zones: each part in its own colour.
                    var key = new RectangleF(left, pad + r * row, right - left - gap, row - gap);
                    for (var z = 0; z < Colors.Length; z++)
                    {
                        float zl = Width * z / (float)Colors.Length, zr = Width * (z + 1) / (float)Colors.Length;
                        var part = RectangleF.Intersect(key, new RectangleF(zl, 0, zr - zl, Height));
                        if (part.Width <= 0) continue;
                        var c = Colors[z];
                        var full = Color.FromArgb(c.R, c.G, c.B);
                        var dim = Selected is int sel && sel != z ? 0.35f : 1f;
                        using var fill = new SolidBrush(Theme.Blend(full, Theme.ButtonMain, Percent / 100f * dim * 0.9f));
                        g.FillRectangle(fill, part);
                    }
                    x = right;
                }
            }
            if (Selected is int chosen)
            {
                using var pen = new Pen(Theme.Accent, Math.Max(2, 2 * s)) { Alignment = PenAlignment.Inset };
                g.DrawRectangle(pen, Width * chosen / Colors.Length, 0, Width / Colors.Length - 1, Height - 1);
            }
        }
    }

    /// <summary>All colours: hue from left to right, paler towards the bottom. Brightness has its own buttons.</summary>
    private sealed class ColorField : Control
    {
        private Bitmap? map;
        private LightColor? marked;
        public event Action<LightColor>? Picked;

        public ColorField()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Cross;
            AccessibleName = "Colour field";
        }

        public void Mark(LightColor? color)
        {
            if (marked == color) return;
            marked = color;
            Invalidate();
        }

        private static LightColor At(float x, float y)
        {
            float Channel(float shift)
            {
                var k = (shift + x * 6) % 6;
                return 1 - (1 - y) * Math.Clamp(Math.Min(k, 4 - k), 0, 1);
            }
            byte B(float v) => (byte)Math.Round(255 * Math.Clamp(v, 0, 1));
            return new(B(Channel(5)), B(Channel(3)), B(Channel(1)));
        }

        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Choose(e); }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); Choose(e); }

        private void Choose(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || Width < 2 || Height < 2) return;
            Picked?.Invoke(At(Math.Clamp(e.X / (Width - 1f), 0, 1) % 1f, Math.Clamp(e.Y / (Height - 1f), 0, 1)));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 2 || Height < 2) return;
            // Drawn small once and stretched: the colours change smoothly, so no detail is lost.
            if (map is null)
            {
                map = new Bitmap(180, 40, PixelFormat.Format24bppRgb);
                for (var y = 0; y < map.Height; y++)
                    for (var x = 0; x < map.Width; x++)
                    {
                        var c = At(x / (float)map.Width, y / (map.Height - 1f));
                        map.SetPixel(x, y, Color.FromArgb(c.R, c.G, c.B));
                    }
            }
            var g = e.Graphics;
            using (var edges = new ImageAttributes())
            {
                edges.SetWrapMode(WrapMode.TileFlipXY);
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(map, ClientRectangle, 0, 0, map.Width, map.Height, GraphicsUnit.Pixel, edges);
            }
            if (marked is not { } m) return;
            var color = Color.FromArgb(m.R, m.G, m.B);
            int max = Math.Max(m.R, Math.Max(m.G, m.B)), min = Math.Min(m.R, Math.Min(m.G, m.B));
            if (max == 0) return;
            float r = 6 * Theme.Px(this), px = color.GetHue() / 360f * (Width - 1), py = min / (float)max * (Height - 1);
            using var outer = new Pen(Color.Black, 3 * Theme.Px(this));
            using var inner = new Pen(Color.White, 1.5f * Theme.Px(this));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawEllipse(outer, px - r, py - r, 2 * r, 2 * r);
            g.DrawEllipse(inner, px - r, py - r, 2 * r, 2 * r);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) map?.Dispose();
            base.Dispose(disposing);
        }
    }
}
