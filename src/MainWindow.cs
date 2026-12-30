using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Media;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace VRPerformanceLogger
{
    /// <summary>Starting the logger at Windows logon: a value in HKCU\...\Run (the installer's task writes the same one).</summary>
    internal static class Autostart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string Name = "VRPerformanceLogger";

        /// <summary>The shortcut older install.ps1 versions put in the Startup folder.</summary>
        static string OldShortcut { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "VR Performance Logger.lnk"); } }

        public static bool Enabled
        {
            get
            {
                try { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) if (k != null && k.GetValue(Name) != null) return true; }
                catch { }
                return File.Exists(OldShortcut);
            }
        }

        public static void Set(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(Name, "\"" + Application.ExecutablePath + "\" --background");
                else if (k.GetValue(Name) != null) k.DeleteValue(Name);
            }
            try { if (File.Exists(OldShortcut)) File.Delete(OldShortcut); } catch { }
            Log.Info("start at logon " + (on ? "on" : "off"));
        }
    }

    /// <summary>
    /// The logger's window, in NewLink's style: a side bar (Live, Settings, the viewer, the data folder, Quit), the live
    /// state with the main values of the last second, the last freeze and the recent sessions. Everything is drawn with
    /// GDI (Ui.cs). Closing it frees it: the logger keeps recording from the notification area, and the window is built
    /// again when it is opened.
    /// </summary>
    internal sealed class MainWindow : Form
    {
        readonly Core core;
        readonly Config cfg;
        readonly TrayApp tray;
        readonly Theme T;
        readonly Timer timer;
        readonly Panel side = new Panel(), content = new Panel(), live = new Panel(), settings = new Panel();
        readonly NavItem navLive, navSettings, navViewer, navFolder, navQuit;
        readonly StatusCard status;
        readonly FlatButton markBtn;
        readonly Tile fpsTile, gpuTile, encTile, pingTile;
        readonly Banner freeze;
        readonly Label sessionsTitle = new Label();
        readonly ListBox sessions = new ListBox();
        readonly CardPanel settingsCard;
        readonly Label settingsTitle = new Label(), streamerLbl = new Label(), sampleLbl = new Label(), sampleNote = new Label(),
                       langLbl = new Label(), autostartLbl = new Label(), managedLbl = new Label(), dataLbl = new Label(),
                       collectLbl = new Label(), collectNote = new Label();
        readonly Choice streamerBox, langBox, collectBox;
        readonly Stepper sampleBox;
        readonly ToggleSwitch autostartBox;
        readonly FlatButton dataBtn, collectBtn;
        readonly ToolTip tips = new ToolTip();
        Icon appIcon;
        Dictionary<string, double> shownRow;
        bool loading;
        DateTime sessionsStamp = DateTime.MinValue;
        string sessionsCurrent, currentMinute;

        static readonly string[] StreamerIds = StreamerRegistry.Ids;

        public MainWindow(Core core, Config cfg, TrayApp tray)
        {
            this.core = core;
            this.cfg = cfg;
            this.tray = tray;
            T = Theme.Load();
            Font = T.Body;
            BackColor = T.Bg;
            ForeColor = T.Text;
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            try { appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); Icon = appIcon; } catch { }

            navLive = new NavItem(T) { Glyph = "\uE9D9", Selected = true };
            navSettings = new NavItem(T) { Glyph = "\uE713" };
            navViewer = new NavItem(T) { Glyph = "\uE9D2" };
            navFolder = new NavItem(T) { Glyph = "\uE838" };
            navQuit = new NavItem(T) { Glyph = "\uE7E8" };
            status = new StatusCard(T);
            markBtn = new FlatButton(T) { Primary = true, Glyph = "\uE7C1", Surface = T.Card };
            fpsTile = new Tile(T) { Unit = "fps" };
            gpuTile = new Tile(T) { Unit = "%", Format = "0" };
            encTile = new Tile(T) { Unit = "ms" };
            pingTile = new Tile(T) { Unit = "ms", Format = "0" };
            freeze = new Banner(T) { Visible = false };
            settingsCard = new CardPanel(T);
            sampleBox = new Stepper(T);
            streamerBox = new Choice(T);
            langBox = new Choice(T);
            collectBox = new Choice(T);
            collectBtn = new FlatButton(T) { Surface = T.Card };
            autostartBox = new ToggleSwitch(T);
            dataBtn = new FlatButton(T) { Glyph = "\uE838", Surface = T.Card };

            BuildLayout();
            ApplyTexts();
            LoadSettings();
            float s = DeviceDpi / 96f;
            MinimumSize = new Size((int)(720 * s), (int)(540 * s));
            ClientSize = new Size((int)(860 * s), (int)(620 * s));
            ActiveControl = sessions;   // not the Mark button: a stray Space would record a mark
            timer = new Timer { Interval = 1000 };
            timer.Tick += (o, e) => { if (WindowState == FormWindowState.Minimized) return; RefreshState(); RefreshSessions(false); };
            timer.Start();
        }

        int D(float px) { return (int)Math.Round(px * DeviceDpi / 96f); }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            T.StyleTitleBar(Handle);
            T.StyleNative(sessions, "DarkMode_Explorer");
        }

        void BuildLayout()
        {
            // Side bar: the app's name, the two pages, then actions.
            side.Dock = DockStyle.Left;
            side.BackColor = T.Side;
            side.Paint += PaintSide;
            side.Layout += (o, e) => LayoutSide();
            foreach (var n in new[] { navLive, navSettings, navViewer, navFolder, navQuit }) side.Controls.Add(n);
            navLive.Click += (o, e) => ShowPage(false);
            navSettings.Click += (o, e) => ShowPage(true);
            navViewer.Click += (o, e) => tray.OpenViewer(true, null);
            navFolder.Click += (o, e) => TrayApp.OpenFolder(core.CurrentSessionDir ?? core.DataDir);
            navQuit.Click += (o, e) => tray.Quit();

            content.Dock = DockStyle.Fill;
            content.BackColor = T.Bg;
            content.Controls.Add(live);
            content.Controls.Add(settings);
            Controls.Add(content);
            Controls.Add(side);

            // Live page: state, live values, last freeze, recent sessions (a double-click opens one in the viewer).
            live.Dock = DockStyle.Fill;
            live.BackColor = T.Bg;
            live.Layout += (o, e) => LayoutLive();
            markBtn.Click += (o, e) => { core.Mark("window"); SystemSounds.Asterisk.Play(); };
            sessionsTitle.AutoSize = false;
            sessionsTitle.ForeColor = T.Text2;
            sessionsTitle.BackColor = T.Bg;
            sessionsTitle.Font = T.Small;
            sessions.DrawMode = DrawMode.OwnerDrawFixed;
            sessions.BorderStyle = BorderStyle.None;
            sessions.BackColor = T.Bg;
            sessions.ForeColor = T.Text;
            sessions.IntegralHeight = false;
            sessions.ItemHeight = D(48);
            sessions.DrawItem += DrawSession;
            sessions.DoubleClick += (o, e) => OpenSelected();
            sessions.KeyDown += (o, e) => { if (e.KeyCode == Keys.Enter) OpenSelected(); };
            live.Controls.Add(markBtn);
            foreach (Control c in new Control[] { status, fpsTile, gpuTile, encTile, pingTile, freeze, sessionsTitle, sessions }) live.Controls.Add(c);

            // Settings page: one card with the settings a user changes.
            settings.Dock = DockStyle.Fill;
            settings.BackColor = T.Bg;
            settings.Visible = false;
            settings.Padding = new Padding(D(20));
            settingsTitle.Dock = DockStyle.Top;
            settingsTitle.Height = D(40);
            settingsTitle.Font = T.Title;
            settingsTitle.ForeColor = T.Text;
            settingsTitle.BackColor = T.Bg;
            settingsCard.Dock = DockStyle.Top;
            settingsCard.AutoSize = true;
            settingsCard.Padding = new Padding(D(18), D(12), D(18), D(12));
            var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, BackColor = T.Card };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var l in new[] { streamerLbl, collectLbl, sampleLbl, langLbl, autostartLbl, dataLbl })
            {
                l.AutoSize = true; l.Anchor = AnchorStyles.Left; l.Margin = new Padding(0, D(12), D(24), D(12));
                l.ForeColor = T.Text; l.BackColor = T.Card; l.MaximumSize = new Size(D(230), 0);
            }
            foreach (var cb in new[] { streamerBox, langBox, collectBox })
            {
                cb.Size = new Size(D(280), D(34)); cb.Anchor = AnchorStyles.Left; cb.Margin = new Padding(0, D(6), 0, D(6));
            }
            sampleBox.Size = new Size(D(112), D(32));
            sampleBox.Minimum = 1;
            sampleBox.Maximum = 30;
            foreach (var l in new[] { sampleNote, managedLbl, collectNote }) { l.AutoSize = true; l.ForeColor = T.Text2; l.BackColor = T.Card; l.Font = T.Small; }
            sampleNote.Margin = new Padding(D(10), D(8), 0, 0);
            sampleNote.MaximumSize = new Size(D(200), 0);   // what is left of the row at the default size; longer languages take two lines
            var sampleRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, D(4), 0, D(4)), BackColor = T.Card, Anchor = AnchorStyles.Left };
            sampleRow.Controls.Add(sampleBox);
            sampleRow.Controls.Add(sampleNote);
            // What is collected: the mode, the list of the custom one, and what the mode gives.
            collectNote.MaximumSize = new Size(D(390), 0);
            collectNote.Margin = new Padding(D(2), 0, 0, D(8));
            collectBtn.Margin = new Padding(D(8), D(6), 0, D(6));
            collectBtn.Click += (o, e) => ChooseCollected();
            var collectRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0), BackColor = T.Card };
            collectRow.Controls.Add(collectBox);
            collectRow.Controls.Add(collectBtn);
            var collectCell = new FlowLayoutPanel { AutoSize = true, WrapContents = false, FlowDirection = FlowDirection.TopDown, Margin = new Padding(0), BackColor = T.Card, Anchor = AnchorStyles.Left };
            collectCell.Controls.Add(collectRow);
            collectCell.Controls.Add(collectNote);
            collectLbl.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            autostartBox.Size = new Size(D(48), D(28));
            autostartBox.Anchor = AnchorStyles.Left;
            managedLbl.Margin = new Padding(0, D(12), 0, D(12));
            managedLbl.Anchor = AnchorStyles.Left;
            dataBtn.Anchor = AnchorStyles.Left;
            dataBtn.Click += (o, e) => TrayApp.OpenFolder(core.DataDir);
            grid.Controls.Add(streamerLbl, 0, 0); grid.Controls.Add(streamerBox, 1, 0);
            grid.Controls.Add(collectLbl, 0, 1); grid.Controls.Add(collectCell, 1, 1);
            grid.Controls.Add(sampleLbl, 0, 2); grid.Controls.Add(sampleRow, 1, 2);
            grid.Controls.Add(langLbl, 0, 3); grid.Controls.Add(langBox, 1, 3);
            grid.Controls.Add(autostartLbl, 0, 4); grid.Controls.Add(autostartBox, 1, 4);
            grid.Controls.Add(managedLbl, 0, 5); grid.SetColumnSpan(managedLbl, 2);
            grid.Controls.Add(dataLbl, 0, 6); grid.Controls.Add(dataBtn, 1, 6);
            settingsCard.Controls.Add(grid);
            settings.Controls.Add(settingsCard);
            settings.Controls.Add(settingsTitle);
            streamerBox.SelectedIndexChanged += (o, e) => OnStreamer();
            collectBox.SelectedIndexChanged += (o, e) => OnCollect();
            sampleBox.ValueChanged += (o, e) => OnSample();
            langBox.SelectedIndexChanged += (o, e) => OnLanguage();
            autostartBox.CheckedChanged += (o, e) => OnAutostart();
        }

        public void ShowPage(bool showSettings)
        {
            navLive.Selected = !showSettings;
            navSettings.Selected = showSettings;
            live.Visible = !showSettings;
            settings.Visible = showSettings;
        }

        void LayoutSide()
        {
            side.Width = D(200);
            int x = D(10), w = side.Width - 2 * x, h = D(38), y = D(64);
            navLive.SetBounds(x, y, w, h); y += h + D(4);
            navSettings.SetBounds(x, y, w, h);
            int bottom = side.Height - D(40);
            navQuit.SetBounds(x, bottom - h, w, h);
            navFolder.SetBounds(x, bottom - 2 * h - D(4), w, h);
            navViewer.SetBounds(x, bottom - 3 * h - D(8), w, h);
        }

        void PaintSide(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            if (appIcon != null) g.DrawIcon(appIcon, new Rectangle(D(18), D(20), D(24), D(24)));
            Theme.DrawText(g, "VR Performance Logger", T.Brand, T.Text, new Rectangle(D(50), D(14), side.Width - D(54), D(36)),
                       TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            Theme.DrawText(g, Core.Version, T.Small, T.Text3, new Rectangle(D(20), side.Height - D(34), side.Width - D(24), D(24)), TextFormatFlags.VerticalCenter);
        }

        void LayoutLive()
        {
            int pad = D(20), gap = D(12), w = live.Width - 2 * pad, y = pad;
            if (w <= 0) return;
            status.SetBounds(pad, y, w, D(72));
            var bs = markBtn.Measure();
            status.RightReserve = bs.Width + D(16);
            markBtn.SetBounds(pad + w - bs.Width - D(16), y + (D(72) - bs.Height) / 2, bs.Width, bs.Height);
            markBtn.BringToFront();
            y += D(72) + gap;
            int tw = (w - 3 * gap) / 4, th = D(70);
            var tiles = new[] { fpsTile, gpuTile, encTile, pingTile };
            for (int i = 0; i < 4; i++) tiles[i].SetBounds(pad + i * (tw + gap), y, tw, th);
            y += th + gap;
            if (freeze.Visible) { freeze.SetBounds(pad, y, w, D(40)); y += D(40) + gap; }
            sessionsTitle.SetBounds(pad + D(2), y + D(4), w, D(22));
            y += D(28);
            sessions.SetBounds(pad, y, w, Math.Max(D(60), live.Height - y - pad));
        }

        /// <summary>Every text of the window, in the current language (called again when the language changes).</summary>
        public void ApplyTexts()
        {
            loading = true;
            Text = "VR Performance Logger";
            navLive.Text = Texts.T("app.nav.live");
            navSettings.Text = Texts.T("app.settings");
            navViewer.Text = Texts.T("app.nav.viewer");
            navFolder.Text = Texts.T("app.nav.folder");
            navQuit.Text = Texts.T("app.quit");
            markBtn.Text = Texts.T("app.mark.short");
            tips.SetToolTip(markBtn, Texts.T("app.mark", "hotkey", cfg.Hotkey));
            fpsTile.Title = Texts.T("app.col.fps");
            gpuTile.Title = Texts.T("viewer.series.gpu_util");
            encTile.Title = Texts.T("viewer.series.enc_avg100_ms");
            pingTile.Title = Texts.T("viewer.series.ping_avg");
            sessionsTitle.Text = Texts.T("app.sessions.title");
            settingsTitle.Text = Texts.T("app.settings");
            streamerLbl.Text = Texts.T("app.streamer");
            sampleLbl.Text = Texts.T("app.sample");
            collectLbl.Text = Texts.T("app.collect");
            collectBox.AccessibleName = collectLbl.Text;
            collectBtn.Text = Texts.T("app.collect.choose");
            collectBtn.Size = collectBtn.Measure();
            collectBox.Items.Clear();
            foreach (string m in Measures.Modes) collectBox.Items.Add(Texts.T("app.collect." + m));
            collectBox.SelectedIndex = Array.IndexOf(Measures.Modes, cfg.Collect);
            collectBox.Invalidate();
            ShowCollect();
            langLbl.Text = Texts.T("app.language");
            autostartLbl.Text = Texts.T("app.autostart");
            managedLbl.Text = cfg.ManagedBy.Length > 0 ? Texts.T("app.managed", "app", cfg.ManagedBy) : "";
            dataLbl.Text = Texts.T("app.data.folder");
            dataBtn.Text = core.DataDir;
            var ds = dataBtn.Measure();
            dataBtn.Size = new Size(Math.Min(ds.Width, D(420)), ds.Height);
            streamerBox.AccessibleName = streamerLbl.Text;
            sampleBox.AccessibleName = sampleLbl.Text;
            langBox.AccessibleName = langLbl.Text;
            autostartBox.AccessibleName = autostartLbl.Text;
            int si = streamerBox.SelectedIndex;
            streamerBox.Items.Clear();
            foreach (string id in StreamerIds) streamerBox.Items.Add(Texts.T("app.streamer." + id));
            streamerBox.SelectedIndex = si >= 0 ? si : 0;
            int li = langBox.SelectedIndex;
            langBox.Items.Clear();
            foreach (string l in Texts.Languages) langBox.Items.Add(l == "auto" ? Texts.T("app.language.auto") : Texts.NameOf(l));
            langBox.SelectedIndex = li >= 0 ? li : 0;
            streamerBox.Invalidate(); langBox.Invalidate();
            foreach (var t in new Control[] { fpsTile, gpuTile, encTile, pingTile, side }) t.Invalidate();
            live.PerformLayout();
            loading = false;
            RefreshState();
            RefreshSessions(true);
        }

        void LoadSettings()
        {
            loading = true;
            streamerBox.SelectedIndex = Math.Max(0, Array.IndexOf(StreamerIds, cfg.Streamer));
            sampleBox.Value = Math.Max(1, Math.Min(30, cfg.SampleSec));
            langBox.SelectedIndex = Math.Max(0, Array.IndexOf(Texts.Languages, cfg.Language));
            autostartBox.Checked = Autostart.Enabled;
            // When another program starts and stops the logger (NewLink), it also decides when it runs.
            autostartBox.Visible = autostartLbl.Visible = cfg.ManagedBy.Length == 0;
            managedLbl.Visible = cfg.ManagedBy.Length > 0;
            loading = false;
        }

        void Save()
        {
            try { cfg.SaveUser(); }
            catch (Exception ex) { Log.Error("user.ini not saved", ex); MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        void OnStreamer()
        {
            if (loading || streamerBox.SelectedIndex < 0) return;
            string id = StreamerIds[streamerBox.SelectedIndex];
            if (id == cfg.Streamer) return;
            core.SetStreamerSetting(id);
            cfg.Streamer = id;   // core applies it on its thread; saved now so the next start uses it
            Save();
        }

        void ShowCollect()
        {
            collectNote.Text = Texts.T("app.collect." + cfg.Collect + ".note");
            collectBtn.Visible = cfg.Collect == "custom";
        }

        void OnCollect()
        {
            if (loading || collectBox.SelectedIndex < 0) return;
            string mode = Measures.Modes[collectBox.SelectedIndex];
            if (mode == cfg.Collect) return;
            UseCollect(mode, cfg.CollectItems);
        }

        void ChooseCollected()
        {
            using (var d = new CollectDialog(T, Measures.Of("custom", cfg.CollectItems), appIcon))
                if (d.ShowDialog(this) == DialogResult.OK) UseCollect("custom", d.Chosen);
        }

        void UseCollect(string mode, string[] items)
        {
            core.SetCollectSetting(mode, items);
            cfg.Collect = mode;
            cfg.CollectItems = items;
            ShowCollect();
            Save();
        }

        void OnSample()
        {
            if (loading) return;
            int sec = sampleBox.Value;
            core.SetSampleSecSetting(sec);
            cfg.SampleSec = sec;
            Save();
        }

        void OnLanguage()
        {
            if (loading || langBox.SelectedIndex < 0) return;
            cfg.Language = Texts.Languages[langBox.SelectedIndex];
            Save();
            Texts.Load(cfg.Language);
            ApplyTexts();
            tray.ApplyTexts();
        }

        void OnAutostart()
        {
            if (loading) return;
            try { Autostart.Set(autostartBox.Checked); }
            catch (Exception ex)
            {
                Log.Error("start at logon not changed", ex);
                loading = true; autostartBox.Checked = Autostart.Enabled; loading = false;
            }
        }

        static double First(Dictionary<string, double> row, params string[] keys)
        {
            double v;
            foreach (string k in keys) if (row.TryGetValue(k, out v) && !double.IsNaN(v)) return v;
            return double.NaN;
        }

        void RefreshState()
        {
            var s = core.CurrentSession;
            var st = core.Streamer;
            bool incident = (DateTime.Now - core.LastIncidentLocal).TotalMinutes < 10;
            Color dot = s == null ? T.Text3 : incident ? T.Warn : T.Good;
            string title;
            if (s == null) title = Texts.T("app.state.waiting");
            else
            {
                var d = DateTime.Now - s.Start;
                title = Texts.T("app.state.recording", "time", ((int)d.TotalHours).ToString("0") + ":" + d.Minutes.ToString("00") + ":" + d.Seconds.ToString("00"));
            }
            var parts = new List<string>();
            string sname = st == null || st.Id == "none" ? Texts.T("app.streamer.none") : st.Name;
            parts.Add(Texts.T("app.detail.streamer", "name", sname) + (cfg.Streamer == "auto" && st != null && st.Id != "none" ? " (" + Texts.T("app.detail.detected") + ")" : ""));
            var vr = core.OpenVr;
            if (vr != null && vr.Connected) parts.Add(Texts.T("app.detail.steamvr_on"));
            else if (s == null) parts.Add(Texts.T("app.detail.steamvr_off"));
            if (s != null && s.Incidents > 0) parts.Add(Texts.T("app.detail.incidents", "n", s.Incidents));
            string world = s != null ? s.LastWorld : null;
            if (world != null) parts.Add(world);   // last: a long name is the one cut
            string detail = string.Join("  ·  ", parts);
            if (detail != status.Detail || title != status.Title || dot != status.Dot)
            {
                status.Title = title; status.Detail = detail; status.Dot = dot;
                status.Invalidate();
            }

            // Live values of the last second while recording.
            var row = core.LastRow;
            if (row == null) { if (shownRow != null) foreach (var t in new[] { fpsTile, gpuTile, encTile, pingTile }) t.Clear(); }
            else if (!ReferenceEquals(row, shownRow))
            {
                fpsTile.Push(First(row, "drv_fps", "vr_fps", "hmd_fps"));
                gpuTile.Push(First(row, "gpu_util"));
                encTile.Push(First(row, "enc_avg100_ms", "hmd_encode_ms"));
                pingTile.Push(First(row, "ping_avg"));
            }
            shownRow = row;

            // The latest alert of this session: a freeze, or a GPU or processor that holds the game back.
            bool held = core.PcAlertText != null && core.PcAlertLocal > core.LastFreezeLocal;
            string alert = held ? core.PcAlertText : core.LastFreezeText;
            DateTime alertAt = held ? core.PcAlertLocal : core.LastFreezeLocal;
            bool showFreeze = s != null && alert != null && alertAt >= s.Start;
            if (showFreeze)
            {
                string head = Texts.T(held ? core.PcAlertKey : "app.freeze.last", "time", alertAt.ToString("HH:mm:ss"));
                if (head != freeze.Head || alert != freeze.Body) { freeze.Head = head; freeze.Body = alert; freeze.Invalidate(); }
            }
            if (freeze.Visible != showFreeze) { freeze.Visible = showFreeze; live.PerformLayout(); }

            // Another program (NewLink) may have written another mode in user.ini.
            int mode = Array.IndexOf(Measures.Modes, cfg.Collect);
            if (mode != collectBox.SelectedIndex)
            {
                loading = true;
                collectBox.SelectedIndex = mode;
                loading = false;
                ShowCollect();
            }

            // NewLink sets the row interval from its own page (settings.ini); show what is in use.
            int now = core.SampleSecNow;
            string note = now != cfg.SampleSec && st != null && st.Id == "newlink" ? Texts.T("app.sample.newlink", "sec", now) : Texts.T("app.sample.note");
            if (sampleNote.Text != note) sampleNote.Text = note;
        }

        sealed class SessionRow
        {
            public string Id, Start, Duration, Streamer, Fps;
            public int Freezes, Incidents, Crashes;
            public bool Current, Empty;
        }

        /// <summary>The last sessions from sessions.csv (newest first), plus the one being recorded.</summary>
        void RefreshSessions(bool force)
        {
            string file = Path.Combine(core.DataDir, "sessions.csv");
            DateTime stamp = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : DateTime.MinValue;
            var cs = core.CurrentSession;   // once: the core thread may end it meanwhile
            string cur = cs != null ? cs.Id : null;
            if (!force && stamp == sessionsStamp && cur == sessionsCurrent)
            {
                // The session being recorded is the first row; its duration changes once a minute.
                string minute = cs != null ? ((int)(DateTime.Now - cs.Start).TotalMinutes).ToString() : null;
                if (minute != currentMinute && sessions.Items.Count > 0) { currentMinute = minute; sessions.Invalidate(sessions.GetItemRectangle(0)); }
                return;
            }
            sessionsStamp = stamp;
            sessionsCurrent = cur;
            var rows = new List<SessionRow>();
            if (cs != null) rows.Add(new SessionRow { Id = cs.Id, Current = true });
            foreach (var r in SessionIndex.Read(file).Take(200))
            {
                Func<string, string> g = k => { string v; return r.TryGetValue(k, out v) ? v : ""; };
                if (g("id") == cur) continue;
                double min, fps;
                int n;
                string start = g("start");
                DateTime t;
                if (DateTime.TryParse(start, CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) start = t.ToString("yyyy-MM-dd  HH:mm");
                var row = new SessionRow { Id = g("id"), Start = start };
                row.Duration = double.TryParse(g("duration_min"), NumberStyles.Float, CultureInfo.InvariantCulture, out min)
                    ? ((int)(min / 60)).ToString("0") + " h " + ((int)min % 60).ToString("00") : "";
                string f = g("vr_fps_mean").Length > 0 ? g("vr_fps_mean") : g("fps_mean");
                row.Fps = double.TryParse(f, NumberStyles.Float, CultureInfo.InvariantCulture, out fps) ? fps.ToString("0") + " fps" : "";
                string sid = g("streamer");
                row.Streamer = sid.Length == 0 ? "" : Texts.T("app.streamer." + sid);
                row.Freezes = int.TryParse(g("freeze_suspects"), out n) ? n : 0;
                row.Incidents = int.TryParse(g("incidents"), out n) ? n : 0;
                row.Crashes = int.TryParse(g("process_crashes"), out n) ? n : 0;
                rows.Add(row);
            }
            if (rows.Count == 0) rows.Add(new SessionRow { Empty = true });
            string selected = sessions.SelectedItem is SessionRow ? ((SessionRow)sessions.SelectedItem).Id : null;
            int top = sessions.TopIndex;
            sessions.BeginUpdate();
            sessions.Items.Clear();
            foreach (var r in rows) { int i = sessions.Items.Add(r); if (selected != null && r.Id == selected) sessions.SelectedIndex = i; }
            if (top > 0 && top < sessions.Items.Count) sessions.TopIndex = top;   // a new row does not scroll the list back up
            sessions.EndUpdate();
        }

        void DrawSession(object sender, DrawItemEventArgs e)
        {
            var g = e.Graphics;
            using (var bg = new SolidBrush(T.Bg)) g.FillRectangle(bg, e.Bounds);
            if (e.Index < 0 || e.Index >= sessions.Items.Count) return;
            var r = (SessionRow)sessions.Items[e.Index];
            var box = new RectangleF(e.Bounds.X, e.Bounds.Y, e.Bounds.Width - D(4), e.Bounds.Height - D(6));
            if (r.Empty)
            {
                Theme.DrawText(g, Texts.T("app.sessions.none"), T.Body, T.Text2, Rectangle.Round(box), TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
                return;
            }
            bool sel = (e.State & DrawItemState.Selected) != 0;
            Theme.FillRound(g, sel ? T.CardHover : T.Card, box, D(10));
            Theme.DrawRound(g, sel ? T.Accent : T.Border, box, D(10));
            var s = core.CurrentSession;
            string start = r.Start, dur = r.Duration, streamer = r.Streamer, fps = r.Fps;
            if (r.Current && s != null)
            {
                start = s.Start.ToString("yyyy-MM-dd  HH:mm");
                var d = DateTime.Now - s.Start;
                dur = ((int)d.TotalHours).ToString("0") + " h " + d.Minutes.ToString("00");
                streamer = core.Streamer != null ? core.Streamer.Name : "";
                fps = "";
            }
            int x = (int)box.X + D(14), y = (int)box.Y, h = (int)box.Height;
            // Badge: what matters most first.
            string badge; Color c;
            if (r.Current) { badge = Texts.T("app.recording"); c = T.Accent; }
            else if (r.Crashes > 0) { badge = Texts.T("app.badge.crashes", "n", r.Crashes); c = T.Bad; }
            else if (r.Freezes > 0) { badge = Texts.T("app.badge.freezes", "n", r.Freezes); c = T.Warn; }
            else if (r.Incidents > 0) { badge = Texts.T("app.badge.incidents", "n", r.Incidents); c = T.Warn; }
            else { badge = Texts.T("app.badge.clean"); c = T.Good; }
            var bs = TextRenderer.MeasureText(g, badge, T.Small, Size.Empty, TextFormatFlags.NoPadding);
            var br = new RectangleF(box.Right - bs.Width - D(36), y + h / 2 - D(11), bs.Width + D(16), D(22));
            // Columns stop before the badge in a narrow window or a long language.
            int limit = (int)br.Left - D(8);
            var vc = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
            Action<string, Color, int, int> col = (text, color, left, width) =>
            {
                int cw = Math.Min(width, limit - left);
                if (cw > D(24)) Theme.DrawText(g, text, T.Body, color, new Rectangle(left, y, cw, h), vc);
            };
            col(start, T.Text, x, D(150));
            col(dur, T.Text2, x + D(160), D(80));
            col(streamer, T.Text2, x + D(245), D(130));
            col(fps, T.Text2, x + D(380), D(70));
            Theme.FillRound(g, Theme.Mix(sel ? T.CardHover : T.Card, c, T.Dark ? 0.18 : 0.14), br, D(6));
            Theme.DrawText(g, badge, T.Small, c, Rectangle.Round(br), TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
            Theme.DrawText(g, "\uE76C", T.Icon8, T.Text3, new Rectangle((int)box.Right - D(22), y, D(16), h), TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
        }

        void OpenSelected()
        {
            var r = sessions.SelectedItem as SessionRow;
            if (r != null && !r.Empty) tray.OpenViewer(true, r.Id);
        }

        public void ShowFront()
        {
            if (!Visible) Show();
            // A program that starts the logger with a hidden window (NewLink, through Node's windowsHide) makes Windows
            // turn the first Show into a hide while Visible stays true: show it again for real.
            if (!Native.IsWindowVisible(Handle)) Native.ShowWindow(Handle, Native.SW_SHOWNORMAL);
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Closing frees the window (no memory or timer while it is not shown); the logger keeps recording from the
            // notification area, and the tray builds the window again when it is opened.
            if (e.CloseReason == CloseReason.UserClosing && !tray.Quitting) tray.HiddenOnce();
            base.OnFormClosing(e);
        }

        /// <summary>Not in OnFormClosing: a Windows shutdown that the user cancels leaves the window open.</summary>
        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                tips.Dispose();
                if (appIcon != null) appIcon.Dispose();
                T.DisposeFonts();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>A panel drawn as a rounded card; its child controls use the card colour.</summary>
    internal sealed class CardPanel : Panel
    {
        readonly Theme T;

        public CardPanel(Theme t)
        {
            T = t;
            BackColor = t.Card;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            float s = DeviceDpi / 96f;
            e.Graphics.Clear(T.Bg);
            var r = new RectangleF(0, 0, Width - 1, Height - 1);
            Theme.FillRound(e.Graphics, T.Card, r, 14 * s);
            Theme.DrawRound(e.Graphics, T.Border, r, 14 * s);
        }
    }

    /// <summary>Reads sessions.csv (written by Session.AppendIndex), newest session first (by id: an interrupted session's row comes later).</summary>
    internal static class SessionIndex
    {
        public static List<Dictionary<string, string>> Read(string file)
        {
            var list = new List<Dictionary<string, string>>();
            try
            {
                if (!File.Exists(file)) return list;
                string[] lines;
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(fs, Encoding.UTF8)) lines = r.ReadToEnd().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length < 2) return list;
                var head = Split(lines[0]);
                for (int i = lines.Length - 1; i >= 1; i--)
                {
                    var cells = Split(lines[i]);
                    var d = new Dictionary<string, string>();
                    for (int j = 0; j < head.Count && j < cells.Count; j++) d[head[j]] = cells[j];
                    list.Add(d);
                }
                list = list.OrderByDescending(d => d.ContainsKey("id") ? d["id"] : "", StringComparer.Ordinal).ToList();
            }
            catch (Exception ex) { Log.ErrorOnce("sessions.csv read", "sessions.csv unreadable", ex); }
            return list;
        }

        /// <summary>One CSV line: commas, double quotes around cells that hold them, "" for a quote.</summary>
        public static List<string> Split(string line)
        {
            var cells = new List<string>();
            var sb = new StringBuilder();
            bool q = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (q)
                {
                    if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else if (c == '"') q = false;
                    else sb.Append(c);
                }
                else if (c == '"') q = true;
                else if (c == ',') { cells.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(c);
            }
            cells.Add(sb.ToString());
            return cells;
        }
    }
}
