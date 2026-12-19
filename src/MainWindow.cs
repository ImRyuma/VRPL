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
    /// The logger's window: what it is doing, the recent sessions and the settings a user changes. Closing it hides it;
    /// the logger keeps recording from the notification area until "Quit" (here or in the tray menu).
    /// </summary>
    internal sealed class MainWindow : Form
    {
        readonly Core core;
        readonly Config cfg;
        readonly TrayApp tray;
        readonly Timer timer;
        readonly Panel dot = new Panel();
        readonly Label state = new Label(), detail = new Label(), version = new Label(), sampleNote = new Label();
        readonly Button viewerBtn = new Button(), markBtn = new Button(), folderBtn = new Button(), quitBtn = new Button();
        readonly GroupBox sessionsBox = new GroupBox(), settingsBox = new GroupBox();
        readonly ListView sessions = new ListView();
        readonly Label streamerLbl = new Label(), sampleLbl = new Label(), langLbl = new Label(), managedLbl = new Label();
        readonly ComboBox streamerBox = new ComboBox(), langBox = new ComboBox();
        readonly NumericUpDown sampleBox = new NumericUpDown();
        readonly CheckBox autostartBox = new CheckBox();
        readonly LinkLabel dataLink = new LinkLabel();
        Color dotColor = Color.Gray;
        bool loading;
        DateTime sessionsStamp = DateTime.MinValue;
        string sessionsCurrent;

        static readonly string[] StreamerIds = { "auto", "newlink", "pico", "alvr", "vd", "steamlink", "none" };

        public MainWindow(Core core, Config cfg, TrayApp tray)
        {
            this.core = core;
            this.cfg = cfg;
            this.tray = tray;
            Font = new Font("Segoe UI", 9f);
            AutoScaleMode = AutoScaleMode.Font;
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(560, 520);
            ClientSize = new Size(700, 620);
            ShowInTaskbar = true;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            BuildLayout();
            ApplyTexts();
            LoadSettings();
            RefreshState();
            RefreshSessions(true);
            timer = new Timer { Interval = 1000 };
            timer.Tick += (s, e) => { RefreshState(); RefreshSessions(false); };
            timer.Start();
        }

        void BuildLayout()
        {
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(12) };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            // State: a coloured dot (grey waiting, green recording, orange recent incident), a title line and a detail line.
            var head = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2, Margin = new Padding(0, 0, 0, 8) };
            head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            dot.Size = new Size(18, 18);
            dot.Margin = new Padding(0, 6, 10, 0);
            dot.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var b = new SolidBrush(dotColor)) e.Graphics.FillEllipse(b, 1, 1, dot.Width - 3, dot.Height - 3);
            };
            state.AutoSize = true;
            state.Font = new Font(Font.FontFamily, 13f, FontStyle.Bold);
            detail.AutoSize = true;
            detail.ForeColor = SystemColors.GrayText;
            var lines = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Padding.Empty };
            lines.Controls.Add(state);
            lines.Controls.Add(detail);
            head.Controls.Add(dot, 0, 0);
            head.Controls.Add(lines, 1, 0);
            root.Controls.Add(head, 0, 0);

            var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0, 0, 0, 8) };
            foreach (var b in new[] { viewerBtn, markBtn, folderBtn }) { b.AutoSize = true; b.Padding = new Padding(6, 2, 6, 2); actions.Controls.Add(b); }
            viewerBtn.Click += (s, e) => tray.OpenViewer(true, null);
            markBtn.Click += (s, e) => { core.Mark("window"); SystemSounds.Asterisk.Play(); };
            folderBtn.Click += (s, e) => TrayApp.OpenFolder(core.CurrentSessionDir ?? core.DataDir);
            root.Controls.Add(actions, 0, 1);

            // Recent sessions; a double-click opens one in the viewer.
            sessionsBox.Dock = DockStyle.Fill;
            sessionsBox.Padding = new Padding(8);
            sessions.Dock = DockStyle.Fill;
            sessions.View = View.Details;
            sessions.FullRowSelect = true;
            sessions.MultiSelect = false;
            sessions.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            for (int i = 0; i < 6; i++) sessions.Columns.Add("");
            sessions.ItemActivate += (s, e) =>
            {
                if (sessions.SelectedItems.Count == 1) tray.OpenViewer(true, sessions.SelectedItems[0].Tag as string);
            };
            sessionsBox.Controls.Add(sessions);
            root.Controls.Add(sessionsBox, 0, 2);

            settingsBox.Dock = DockStyle.Fill;
            settingsBox.AutoSize = true;
            settingsBox.Padding = new Padding(8);
            settingsBox.Margin = new Padding(3, 8, 3, 3);
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var l in new[] { streamerLbl, sampleLbl, langLbl }) { l.AutoSize = true; l.Anchor = AnchorStyles.Left; l.Margin = new Padding(0, 6, 12, 0); }
            streamerBox.DropDownStyle = ComboBoxStyle.DropDownList;
            streamerBox.Width = 260;
            langBox.DropDownStyle = ComboBoxStyle.DropDownList;
            langBox.Width = 260;
            sampleBox.Minimum = 1;
            sampleBox.Maximum = 30;
            sampleBox.Width = 60;
            sampleNote.AutoSize = true;
            sampleNote.ForeColor = SystemColors.GrayText;
            sampleNote.Margin = new Padding(6, 6, 0, 0);
            var sampleRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            sampleRow.Controls.Add(sampleBox);
            sampleRow.Controls.Add(sampleNote);
            autostartBox.AutoSize = true;
            autostartBox.Margin = new Padding(0, 8, 0, 0);
            managedLbl.AutoSize = true;
            managedLbl.ForeColor = SystemColors.GrayText;
            managedLbl.Margin = new Padding(0, 8, 0, 0);
            grid.Controls.Add(streamerLbl, 0, 0); grid.Controls.Add(streamerBox, 1, 0);
            grid.Controls.Add(sampleLbl, 0, 1); grid.Controls.Add(sampleRow, 1, 1);
            grid.Controls.Add(langLbl, 0, 2); grid.Controls.Add(langBox, 1, 2);
            grid.Controls.Add(autostartBox, 0, 3); grid.SetColumnSpan(autostartBox, 2);
            grid.Controls.Add(managedLbl, 0, 4); grid.SetColumnSpan(managedLbl, 2);
            settingsBox.Controls.Add(grid);
            root.Controls.Add(settingsBox, 0, 3);
            streamerBox.SelectedIndexChanged += (s, e) => OnStreamer();
            sampleBox.ValueChanged += (s, e) => OnSample();
            langBox.SelectedIndexChanged += (s, e) => OnLanguage();
            autostartBox.CheckedChanged += (s, e) => OnAutostart();

            var foot = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = new Padding(3, 8, 3, 0) };
            foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var info = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Padding.Empty };
            version.AutoSize = true;
            version.ForeColor = SystemColors.GrayText;
            dataLink.AutoSize = true;
            dataLink.LinkClicked += (s, e) => TrayApp.OpenFolder(core.DataDir);
            info.Controls.Add(version);
            info.Controls.Add(dataLink);
            quitBtn.AutoSize = true;
            quitBtn.Padding = new Padding(6, 2, 6, 2);
            quitBtn.Anchor = AnchorStyles.Right;
            quitBtn.Click += (s, e) => tray.Quit();
            foot.Controls.Add(info, 0, 0);
            foot.Controls.Add(quitBtn, 1, 0);
            root.Controls.Add(foot, 0, 4);
        }

        /// <summary>Every text of the window, in the current language (called again when the language changes).</summary>
        public void ApplyTexts()
        {
            loading = true;
            Text = "VR Performance Logger";
            viewerBtn.Text = Texts.T("app.open_viewer");
            markBtn.Text = Texts.T("app.mark", "hotkey", cfg.Hotkey);
            folderBtn.Text = Texts.T("app.open_folder");
            sessionsBox.Text = Texts.T("app.sessions");
            string[] cols = { "app.col.start", "app.col.duration", "app.col.streamer", "app.col.fps", "app.col.incidents", "app.col.crashes" };
            int[] widths = { 140, 80, 130, 80, 80, 80 };
            for (int i = 0; i < cols.Length; i++) { sessions.Columns[i].Text = Texts.T(cols[i]); sessions.Columns[i].Width = widths[i]; }
            settingsBox.Text = Texts.T("app.settings");
            streamerLbl.Text = Texts.T("app.streamer");
            sampleLbl.Text = Texts.T("app.sample");
            sampleNote.Text = Texts.T("app.sample.note");
            langLbl.Text = Texts.T("app.language");
            autostartBox.Text = Texts.T("app.autostart");
            managedLbl.Text = cfg.ManagedBy.Length > 0 ? Texts.T("app.managed", "app", cfg.ManagedBy) : "";
            quitBtn.Text = Texts.T("app.quit");
            version.Text = "VR Performance Logger " + Core.Version;
            dataLink.Text = Texts.T("app.data", "path", core.DataDir);
            int si = streamerBox.SelectedIndex;
            streamerBox.Items.Clear();
            foreach (string id in StreamerIds) streamerBox.Items.Add(Texts.T("app.streamer." + id));
            streamerBox.SelectedIndex = si >= 0 ? si : 0;
            int li = langBox.SelectedIndex;
            langBox.Items.Clear();
            foreach (string l in Texts.Languages) langBox.Items.Add(l == "auto" ? Texts.T("app.language.auto") : Texts.NameOf(l));
            langBox.SelectedIndex = li >= 0 ? li : 0;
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
            autostartBox.Visible = cfg.ManagedBy.Length == 0;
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

        void OnSample()
        {
            if (loading) return;
            int sec = (int)sampleBox.Value;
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

        void RefreshState()
        {
            var s = core.CurrentSession;
            var st = core.Streamer;
            bool incident = (DateTime.Now - core.LastIncidentLocal).TotalMinutes < 10;
            Color c = s == null ? Color.FromArgb(150, 150, 150) : incident ? Color.FromArgb(240, 150, 30) : Color.FromArgb(40, 190, 80);
            if (c != dotColor) { dotColor = c; dot.Invalidate(); }
            string title;
            if (s == null) title = Texts.T("app.state.waiting");
            else
            {
                var d = DateTime.Now - s.Start;
                title = Texts.T("app.state.recording", "time", ((int)d.TotalHours).ToString("0") + ":" + d.Minutes.ToString("00") + ":" + d.Seconds.ToString("00"));
            }
            if (state.Text != title) state.Text = title;
            var parts = new List<string>();
            string sname = st == null || st.Id == "none" ? Texts.T("app.streamer.none") : st.Name;
            parts.Add(Texts.T("app.detail.streamer", "name", sname) + (cfg.Streamer == "auto" && st != null && st.Id != "none" ? " (" + Texts.T("app.detail.detected") + ")" : ""));
            var vr = core.OpenVr;
            if (vr != null && vr.Connected) parts.Add(Texts.T("app.detail.steamvr_on"));
            else if (s == null) parts.Add(Texts.T("app.detail.steamvr_off"));
            if (s != null && !double.IsNaN(core.LastPing)) parts.Add(Texts.T("app.detail.ping", "ms", Math.Round(core.LastPing).ToString("0")));
            if (s != null && s.Incidents > 0) parts.Add(Texts.T("app.detail.incidents", "n", s.Incidents));
            string dl = string.Join("  ·  ", parts);
            // NewLink sets the row interval from its own page (settings.ini); show what is in use.
            int now = core.SampleSecNow;
            string note = now != cfg.SampleSec && st != null && st.Id == "newlink" ? Texts.T("app.sample.newlink", "sec", now) : Texts.T("app.sample.note");
            if (sampleNote.Text != note) sampleNote.Text = note;
            if (detail.Text != dl) detail.Text = dl;
        }

        /// <summary>The last sessions from sessions.csv (newest first), plus the one being recorded.</summary>
        void RefreshSessions(bool force)
        {
            string file = Path.Combine(core.DataDir, "sessions.csv");
            DateTime stamp = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : DateTime.MinValue;
            string cur = core.CurrentSession != null ? core.CurrentSession.Id : null;
            if (!force && stamp == sessionsStamp && cur == sessionsCurrent) return;
            sessionsStamp = stamp;
            sessionsCurrent = cur;
            var rows = new List<ListViewItem>();
            if (core.CurrentSession != null)
            {
                var s = core.CurrentSession;
                var it = new ListViewItem(new[] { s.Start.ToString("yyyy-MM-dd HH:mm"), Texts.T("app.recording"), core.Streamer != null ? core.Streamer.Name : "", "", s.Incidents.ToString(), s.Crashes.ToString() });
                it.Tag = s.Id;
                it.Font = new Font(sessions.Font, FontStyle.Bold);
                rows.Add(it);
            }
            foreach (var r in SessionIndex.Read(file).Take(200))
            {
                Func<string, string> g = k => { string v; return r.TryGetValue(k, out v) ? v : ""; };
                if (g("id") == cur) continue;
                double min, fps;
                string start = g("start");
                DateTime t;
                if (DateTime.TryParse(start, CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) start = t.ToString("yyyy-MM-dd HH:mm");
                string dur = double.TryParse(g("duration_min"), NumberStyles.Float, CultureInfo.InvariantCulture, out min)
                    ? ((int)(min / 60)).ToString("0") + " h " + ((int)min % 60).ToString("00") : "";
                string f = g("vr_fps_mean").Length > 0 ? g("vr_fps_mean") : g("fps_mean");
                string fpsText = double.TryParse(f, NumberStyles.Float, CultureInfo.InvariantCulture, out fps) ? fps.ToString("0") : "";
                string sid = g("streamer");
                string sname = sid.Length == 0 ? "" : Texts.T("app.streamer." + sid);
                var it = new ListViewItem(new[] { start, dur, sname, fpsText, g("incidents"), g("process_crashes") });
                it.Tag = g("id");
                rows.Add(it);
            }
            string selected = sessions.SelectedItems.Count == 1 ? sessions.SelectedItems[0].Tag as string : null;
            sessions.BeginUpdate();
            sessions.Items.Clear();
            sessions.Items.AddRange(rows.ToArray());
            foreach (ListViewItem it in sessions.Items) if (selected != null && (it.Tag as string) == selected) it.Selected = true;
            if (sessions.Items.Count == 0) sessions.Items.Add(new ListViewItem(Texts.T("app.sessions.none")) { ForeColor = SystemColors.GrayText });
            sessions.EndUpdate();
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
            // The close button hides the window; the logger keeps recording from the notification area.
            if (e.CloseReason == CloseReason.UserClosing && !tray.Quitting)
            {
                e.Cancel = true;
                Hide();
                tray.HiddenOnce();
                return;
            }
            timer.Stop();
            base.OnFormClosing(e);
        }
    }

    /// <summary>Reads sessions.csv (written by Session.AppendIndex), newest session first.</summary>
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
