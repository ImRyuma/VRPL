using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Media;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace VRPerformanceLogger
{
    internal static class Program
    {
        sealed class Options
        {
            public bool SelfTest, Console, NoTray, OpenViewer, NoBrowser, ViewerOnly, Background, Stop;
            public int DurationSec, TestMarkSec;
            public string DataDir, HmdSample, Shot;

            public static Options Parse(string[] args)
            {
                var o = new Options();
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i].ToLowerInvariant();
                    if (a == "--selftest") o.SelfTest = true;
                    else if (a == "--console") { o.Console = true; o.NoTray = true; }
                    else if (a == "--notray") o.NoTray = true;
                    else if (a == "--duration" && i + 1 < args.Length) int.TryParse(args[++i], out o.DurationSec);
                    else if (a == "--test-mark" && i + 1 < args.Length) int.TryParse(args[++i], out o.TestMarkSec);
                    else if (a == "--data" && i + 1 < args.Length) o.DataDir = args[++i];
                    else if (a == "--hmd-sample" && i + 1 < args.Length) o.HmdSample = args[++i];
                    else if (a == "--open-viewer") o.OpenViewer = true;
                    else if (a == "--no-browser") o.NoBrowser = true;
                    else if (a == "--viewer") o.ViewerOnly = true;
                    else if (a == "--background") o.Background = true;
                    else if (a == "--stop") o.Stop = true;
                    else if (a == "--shot" && i + 1 < args.Length) o.Shot = args[++i];
                }
                return o;
            }
        }

        [STAThread]
        static int Main(string[] args)
        {
            Texts.SystemUi = CultureInfo.CurrentUICulture;   // before the invariant culture below hides Windows' language
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            var opt = Options.Parse(args);
            var cfg = Config.Load(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.ini"));
            if (opt.DataDir != null) cfg.DataDir = Path.GetFullPath(opt.DataDir);
            string moved = opt.DataDir == null && !opt.SelfTest ? Legacy.MoveOldData(cfg.DataDir) : null;
            Directory.CreateDirectory(cfg.DataDir);
            Log.Init(cfg.DataDir, opt.SelfTest ? "selftest.log" : opt.ViewerOnly ? "viewer.log" : "logger.log");
            if (moved != null) Log.Info(moved);
            string days = opt.SelfTest ? null : SessionStore.Migrate(cfg.DataDir);
            if (days != null) Log.Info(days);
            Log.ToConsole = opt.Console;
            if (opt.SelfTest) return SelfTest.Run(cfg, opt.HmdSample);
            if (opt.Stop) return StopRunning();
            cfg.LoadUser();
            Texts.Load(cfg.Language);
            if (opt.ViewerOnly) return RunViewer(cfg, opt);

            bool created;
            // One logger per data folder: a test run with --data records next to the installed logger, with its own signals.
            string suffix = opt.DataDir == null ? "" : "." + (cfg.DataDir.ToLowerInvariant().GetHashCode() & 0x7fffffff).ToString("x8");
            using (var mutex = new Mutex(true, @"Local\VRPerformanceLogger" + suffix, out created))
            {
                if (!created)
                {
                    Native.AllowSetForegroundWindow(-1);   // ASFW_ANY: the running logger may bring its window to the front
                    if (opt.OpenViewer)
                    {
                        // Ask the running logger to open its viewer (an app bundling the logger can use the same signal); the URL lands in viewer.url.
                        try
                        {
                            using (var ev = EventWaitHandle.OpenExisting((opt.NoBrowser ? TrayApp.StartViewerEvent : TrayApp.OpenViewerEvent) + suffix)) ev.Set();
                            return 0;
                        }
                        catch (Exception ex) { Log.Error("could not signal the running logger", ex); return 2; }
                    }
                    // Started again (Start menu, desktop shortcut): the running logger shows its window.
                    if (!opt.NoTray && !opt.Background)
                        try { using (var ev = EventWaitHandle.OpenExisting(TrayApp.ShowWindowEvent + suffix)) ev.Set(); return 0; }
                        catch (Exception ex) { Log.Error("could not signal the running logger", ex); }
                    return 1;
                }
                // Created before the slow start below, so a click on the shortcut meanwhile is not lost.
                var signals = new[] { TrayApp.OpenViewerEvent, TrayApp.StartViewerEvent, TrayApp.ShowWindowEvent }
                    .Select(n => new EventWaitHandle(false, EventResetMode.AutoReset, n + suffix)).ToArray();
                try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("unhandled exception", e.ExceptionObject as Exception);
                var core = new Core(cfg);
                core.Start();
                if (opt.NoTray)
                {
                    var sw = Stopwatch.StartNew();
                    bool marked = false;
                    while (!core.StopRequested && (opt.DurationSec <= 0 || sw.Elapsed.TotalSeconds < opt.DurationSec))
                    {
                        Thread.Sleep(250);
                        if (!marked && opt.TestMarkSec > 0 && sw.Elapsed.TotalSeconds >= opt.TestMarkSec) { core.Mark("test"); marked = true; }
                    }
                    core.Stop(core.StopRequested ? "stop requested" : "test duration reached", false);
                }
                else
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.ThreadException += (s, e) => Log.Error("UI thread exception", e.Exception);
                    // The window opens when a person starts the logger; not at logon (--background), not when another
                    // program starts it (managed_by), not when only the viewer was asked for.
                    bool window = opt.Shot != null || (!opt.Background && cfg.ManagedBy.Length == 0 && !opt.OpenViewer && opt.DurationSec <= 0);
                    var tray = new TrayApp(core, cfg, opt.DurationSec, window, signals) { ShotFile = opt.Shot };
                    if (opt.OpenViewer) tray.OpenViewer(!opt.NoBrowser, null);
                    Application.Run(tray);
                    core.Stop(tray.ExitReason, false);
                }
            }
            return 0;
        }

        /// <summary>
        /// --stop: asks the running logger and standalone viewers to quit (the logger closes its session first), and
        /// waits up to 30 s for their locks to go, as the installer does. 0 = they stopped or none was running.
        /// </summary>
        static int StopRunning()
        {
            try
            {
                try { using (var ev = EventWaitHandle.OpenExisting(@"Local\VRPerformanceLogger.Stop")) ev.Set(); }
                catch (WaitHandleCannotBeOpenedException) { return 0; }
                for (int i = 0; i < 60; i++)
                {
                    if (!Held(@"Local\VRPerformanceLogger") && !Held(ViewerLock)) return 0;
                    Thread.Sleep(500);
                }
                return 1;
            }
            catch (Exception ex) { Log.Error("stop failed", ex); return 2; }
        }

        /// <summary>Held by every standalone viewer, so that updates (installer, --stop) wait for it to quit.</summary>
        const string ViewerLock = @"Local\VRPerformanceLogger.Viewer";

        static bool Held(string name)
        {
            Mutex m;
            if (!Mutex.TryOpenExisting(name, out m)) return false;
            m.Dispose();
            return true;
        }

        /// <summary>
        /// Standalone viewer (--viewer): reads the recorded sessions without recording anything, so it can run next to
        /// the logger or without it (an app bundling the logger, such as NewLink, can start it to show its sessions). Exits 15 minutes after the page is closed.
        /// </summary>
        static int RunViewer(Config cfg, Options opt)
        {
            var server = new ViewerServer(cfg.DataDir, () => null);
            if (!server.Available) { Log.Warn("viewer files not found next to the logger"); return 3; }
            string urlFile = Path.Combine(cfg.DataDir, "viewer-standalone.url");
            try
            {
                using (new Mutex(false, ViewerLock))
                using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\VRPerformanceLogger.Stop"))
                {
                    string url = server.Open();
                    File.WriteAllText(urlFile, url);
                    if (!opt.NoBrowser) Process.Start(url);
                    WaitHandle.WaitAny(new WaitHandle[] { server.Stopped, stop });   // page closed for 15 min, or an update or --stop
                }
                return 0;
            }
            catch (Exception ex) { Log.Error("standalone viewer failed", ex); return 2; }
            finally
            {
                server.Dispose();
                try { File.Delete(urlFile); } catch { }
            }
        }
    }

    /// <summary>Notification-area icon: grey = waiting for SteamVR, green = recording, orange = incident in the last 10 minutes.</summary>
    internal sealed class TrayApp : ApplicationContext
    {
        readonly Core core;
        readonly Config cfg;
        readonly NotifyIcon icon;
        readonly HotkeyWindow hotkey;
        readonly System.Windows.Forms.Timer timer;
        readonly Icon[] icons;
        readonly DateTime started = DateTime.Now;
        readonly int durationSec;
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        Font boldMenu;
        MainWindow window;
        int shown = -1;
        bool toldHidden;
        public string ExitReason = "logger closed by the user";
        public bool Quitting;
        /// <summary>--shot: saves a picture of the window a few seconds after start, then quits (README, checks).</summary>
        public string ShotFile;
        public const string OpenViewerEvent = @"Local\VRPerformanceLogger.OpenViewer";
        public const string StartViewerEvent = @"Local\VRPerformanceLogger.StartViewer";
        public const string ShowWindowEvent = @"Local\VRPerformanceLogger.ShowWindow";
        readonly ViewerServer viewer;
        readonly EventWaitHandle openViewerSignal, startViewerSignal, showWindowSignal;

        public TrayApp(Core core, Config cfg, int durationSec, bool showWindow, EventWaitHandle[] signals)
        {
            this.core = core;
            this.cfg = cfg;
            this.durationSec = durationSec;
            icons = new[] { MakeIcon(Color.FromArgb(150, 150, 150)), MakeIcon(Color.FromArgb(40, 190, 80)), MakeIcon(Color.FromArgb(240, 150, 30)) };
            viewer = new ViewerServer(core.DataDir, () => core.CurrentSessionDir);
            openViewerSignal = signals[0];
            startViewerSignal = signals[1];
            showWindowSignal = signals[2];
            icon = new NotifyIcon { Icon = icons[0], Text = "VR Performance Logger", ContextMenuStrip = menu, Visible = true };
            ApplyTexts();
            icon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
            hotkey = new HotkeyWindow(core, cfg.Hotkey);
            timer = new System.Windows.Forms.Timer { Interval = 2000 };
            timer.Tick += OnTick;
            timer.Start();
            SystemEvents.SessionEnded += OnSessionEnded;
            if (showWindow) ShowWindow();
            else if (cfg.ManagedBy.Length == 0) icon.ShowBalloonTip(4000, "VR Performance Logger", Texts.T("app.tray.background"), ToolTipIcon.Info);
        }

        /// <summary>The tray menu in the current language (called again when the language changes).</summary>
        public void ApplyTexts()
        {
            var olds = menu.Items.Cast<ToolStripItem>().ToList();
            menu.Items.Clear();
            foreach (var old in olds) old.Dispose();
            var showItem = menu.Items.Add(Texts.T("app.tray.show"), null, (s, e) => ShowWindow());
            if (boldMenu == null) boldMenu = new Font(showItem.Font, FontStyle.Bold);
            showItem.Font = boldMenu;
            menu.Items.Add(Texts.T("app.open_viewer"), null, (s, e) => OpenViewer(true, null));
            menu.Items.Add(Texts.T("app.mark", "hotkey", cfg.Hotkey), null, (s, e) => { core.Mark("tray menu"); SystemSounds.Asterisk.Play(); });
            menu.Items.Add(Texts.T("app.open_folder"), null, (s, e) => OpenFolder(core.CurrentSessionDir ?? core.DataDir));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(Texts.T("app.quit"), null, (s, e) => Quit());
        }

        public void ShowWindow()
        {
            try
            {
                if (window == null || window.IsDisposed) window = new MainWindow(core, cfg, this);
                window.ShowFront();
            }
            catch (Exception ex) { Log.Error("window failed", ex); }
        }

        /// <summary>The window was closed (hidden): the first time, say that the logger keeps running.</summary>
        public void HiddenOnce()
        {
            if (toldHidden) return;
            toldHidden = true;
            icon.ShowBalloonTip(4000, "VR Performance Logger", Texts.T("app.tray.still_running"), ToolTipIcon.Info);
        }

        public void Quit()
        {
            Quitting = true;
            ExitThread();
        }

        void OnTick(object sender, EventArgs e)
        {
            int st = core.CurrentSessionDir == null ? 0 : 1;
            if ((DateTime.Now - core.LastIncidentLocal).TotalMinutes < 10) st = 2;
            if (st != shown) { icon.Icon = icons[st]; shown = st; }
            var s = core.CurrentSession;
            string text = "VR Performance Logger - " + (s == null ? Texts.T("app.state.waiting")
                        : Texts.T("app.tray.recording", "min", (int)(DateTime.Now - s.Start).TotalMinutes));
            icon.Text = text.Length > 63 ? text.Substring(0, 63) : text;
            if (openViewerSignal.WaitOne(0)) OpenViewer(true, null);
            if (startViewerSignal.WaitOne(0)) OpenViewer(false, null);
            if (showWindowSignal.WaitOne(0)) ShowWindow();
            if (ShotFile != null && (DateTime.Now - started).TotalSeconds >= 5 && window != null)
            {
                try
                {
                    // Both pages: <file>.png (live) and <file>-settings.png.
                    for (int page = 0; page < 2; page++)
                    {
                        window.ShowPage(page == 1);
                        window.Refresh();
                        using (var bmp = new Bitmap(window.Width, window.Height))
                        {
                            window.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                            bmp.Save(page == 0 ? ShotFile : Path.ChangeExtension(ShotFile, null) + "-settings.png", System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                }
                catch (Exception ex) { Log.Error("window picture failed", ex); }
                ExitReason = "window picture taken";
                Quit();
            }
            if (core.StopRequested) { ExitReason = "stop requested"; Quit(); }
            else if (durationSec > 0 && (DateTime.Now - started).TotalSeconds >= durationSec) { ExitReason = "test duration reached"; Quit(); }
        }

        /// <summary>Windows may end the process as soon as this returns: the session is closed here, not after the message loop.</summary>
        void OnSessionEnded(object sender, SessionEndedEventArgs e)
        {
            core.Stop(e.Reason == SessionEndReasons.SystemShutdown ? "Windows shutdown" : "Windows logoff", true);
            Quit();
        }

        /// <summary>
        /// Starts the viewer server on demand (nothing runs until then) and optionally opens it in the browser, on one
        /// session (its id) or the newest, in the window's language.
        /// </summary>
        public void OpenViewer(bool browser, string session)
        {
            try
            {
                if (!viewer.Available) { Log.Warn("viewer files not found next to the logger"); return; }
                string url = viewer.Open();
                File.WriteAllText(Path.Combine(core.DataDir, "viewer.url"), url);
                if (!browser) return;
                string sep = url.Contains("?") ? "&" : "?";
                Process.Start(url + sep + "lang=" + Uri.EscapeDataString(Texts.Lang) + (session != null ? "&s=" + Uri.EscapeDataString(session) : ""));
            }
            catch (Exception ex) { Log.Error("open viewer failed", ex); }
        }

        public static void OpenFolder(string dir)
        {
            try { Process.Start("explorer.exe", "\"" + dir + "\""); } catch (Exception ex) { Log.Error("open folder failed", ex); }
        }

        static Icon MakeIcon(Color c)
        {
            using (var bmp = new Bitmap(16, 16))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var b = new SolidBrush(c)) g.FillEllipse(b, 1, 1, 13, 13);
                    using (var p = new Pen(Color.FromArgb(70, 70, 70))) g.DrawEllipse(p, 1, 1, 13, 13);
                }
                IntPtr h = bmp.GetHicon();
                var ic = (Icon)Icon.FromHandle(h).Clone();
                Native.DestroyIcon(h);
                return ic;
            }
        }

        protected override void ExitThreadCore()
        {
            Quitting = true;
            SystemEvents.SessionEnded -= OnSessionEnded;
            timer.Stop();
            if (window != null && !window.IsDisposed) window.Close();
            hotkey.Dispose();
            viewer.Dispose();
            try { File.Delete(Path.Combine(core.DataDir, "viewer.url")); } catch { }
            icon.Visible = false;
            icon.Dispose();
            base.ExitThreadCore();
        }
    }

    /// <summary>Global hotkey that marks an issue; plays a sound, which the streamer sends to the headset.</summary>
    internal sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        const int WM_HOTKEY = 0x0312;
        readonly Core core;
        readonly bool registered;

        public HotkeyWindow(Core core, string spec)
        {
            this.core = core;
            CreateHandle(new CreateParams());
            uint mods, vk;
            if (!Parse(spec, out mods, out vk)) { Log.Warn("hotkey not understood: " + spec); return; }
            registered = Native.RegisterHotKey(Handle, 1, mods | 0x4000, vk);   // 0x4000 = MOD_NOREPEAT
            if (!registered) Log.Warn("hotkey " + spec + " is already used by another program");
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY) { core.Mark("hotkey"); SystemSounds.Asterisk.Play(); }
            base.WndProc(ref m);
        }

        static bool Parse(string spec, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            foreach (string part in (spec ?? "").Split('+').Select(p => p.Trim().ToLowerInvariant()))
            {
                if (part == "ctrl" || part == "control") mods |= 0x2;
                else if (part == "alt") mods |= 0x1;
                else if (part == "shift") mods |= 0x4;
                else if (part == "win") mods |= 0x8;
                else if (part.Length == 1 && char.IsLetterOrDigit(part[0])) vk = char.ToUpperInvariant(part[0]);
                else if (part.StartsWith("f") && part.Length <= 3) { int n; if (int.TryParse(part.Substring(1), out n) && n >= 1 && n <= 24) vk = (uint)(0x70 + n - 1); }
                else if (part == "pause") vk = 0x13;
                else if (part == "scrolllock") vk = 0x91;
                else if (part == "insert") vk = 0x2D;
            }
            return vk != 0;
        }

        public void Dispose()
        {
            if (registered) Native.UnregisterHotKey(Handle, 1);
            DestroyHandle();
        }
    }

    /// <summary>
    /// One-shot check of every data source, printed to stdout (VRPerformanceLogger.exe --selftest | more). The live
    /// part reports what this PC has right now; the "check" lines feed known samples to every parser and streamer
    /// source and compare the result. The exit code is the number of failed checks (0 = all passed).
    /// </summary>
    internal static class SelfTest
    {
        static int failed, passed;

        static string Dump(Dictionary<string, double> r)
        {
            return string.Join(", ", r.OrderBy(kv => kv.Key).Select(kv => kv.Key + "=" + Fmt.Num(kv.Value)));
        }

        static void Check(TextWriter o, string what, bool ok, string detail = null)
        {
            if (ok) passed++; else failed++;
            o.WriteLine("  check " + (ok ? "ok  " : "FAIL") + " " + what + (ok || detail == null ? "" : ": " + detail));
        }

        /// <summary>Every expected column has this value (within 0.01).</summary>
        static void Expect(TextWriter o, string what, Dictionary<string, double> r, params object[] kv)
        {
            var bad = new List<string>();
            for (int i = 0; i + 1 < kv.Length; i += 2)
            {
                string k = (string)kv[i];
                double want = Convert.ToDouble(kv[i + 1], CultureInfo.InvariantCulture), got;
                if (!r.TryGetValue(k, out got) || Math.Abs(got - want) > 0.01) bad.Add(k + "=" + (r.ContainsKey(k) ? Fmt.Num(got) : "(none)") + " (want " + Fmt.Num(want) + ")");
            }
            Check(o, what, bad.Count == 0, string.Join(", ", bad) + " | got " + Dump(r));
        }

        static Dictionary<string, double> Drain(Core core)
        {
            var r = new Dictionary<string, double>();
            core.Acc.DrainInto(r);
            return r;
        }

        public static int Run(Config cfg, string hmdSample)
        {
            var o = Console.Out;
            o.WriteLine("VR Performance Logger " + Core.Version + " self-test, " + Fmt.Ts(DateTime.Now) + ", data dir " + cfg.DataDir + ", streamer = " + cfg.Streamer);
            var core = new Core(cfg);
            Parsers.C = core;
            Live(o, core, cfg, hmdSample);
            o.WriteLine("checks with known samples:");
            Checks(o, core);
            o.WriteLine("result: " + passed + " checks passed, " + failed + " failed");
            o.Flush();
            return failed;
        }

        // ------------------------------------------------------------------ what this PC has right now
        static double Val(Dictionary<string, double> r, string k) { double v; return r.TryGetValue(k, out v) ? v : double.NaN; }

        static void Live(TextWriter o, Core core, Config cfg, string hmdSample)
        {
            var nv = new Nvml();
            bool ok = nv.Init();
            o.WriteLine("NVML: " + (ok ? nv.Name + ", driver " + nv.Driver + ", power limit " + Fmt.Num(nv.PowerLimitW) + " W, VRAM " + Fmt.Num(nv.VramTotalMB) + " MB" : "not available"));
            var g = new Dictionary<string, double>();
            nv.Sample(g);
            o.WriteLine("  " + Dump(g));
            var pu = nv.ProcessUtil();
            Thread.Sleep(500);
            pu = nv.ProcessUtil();
            o.WriteLine("  per-process GPU samples: " + pu.Count + (pu.Count > 0 ? " (" + string.Join(", ", pu.Take(6).Select(kv => kv.Key + ":sm" + kv.Value[0] + "/enc" + kv.Value[1])) + ")" : ""));

            var gs = new GpuSampler();
            o.WriteLine("WDDM GPUs (any vendor): " + gs.Describe());
            var gr = new Dictionary<string, double>();
            var gp = new Dictionary<int, double[]>();
            gs.LoadCounters();
            Thread.Sleep(3000);   // opened in the background
            gs.Sample(gr, gp, true);
            Thread.Sleep(1000);
            gr = new Dictionary<string, double>();
            gp = new Dictionary<int, double[]>();
            gs.Sample(gr, gp, true);
            o.WriteLine("  main GPU: " + Dump(gr));
            var cc = new CpuClock();
            Thread.Sleep(300);
            var cr = new Dictionary<string, double>();
            cc.Sample(cr);
            o.WriteLine("CPU clock: base " + Fmt.Num(cc.BaseMhz) + " MHz, now " + Dump(cr));

            var snap = ProcessSnapshot.Take();
            o.WriteLine("processes: " + snap.Count);
            var all = StreamerRegistry.All();
            foreach (var x in all) x.Bind(core);
            var names = new[] { "vrserver.exe", "vrcompositor.exe", "VRChat.exe" }.Concat(all.SelectMany(s => s.DetectProcesses.Select(n => n + ".exe")))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (string name in names)
                foreach (var p in snap.Where(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
                    o.WriteLine("  " + name + " pid " + p.Pid + ", cpu " + (p.CpuTime / 1e7).ToString("0.0") + " s, private " + p.PrivateBytes / 1048576 + " MB");
            var sys = new SystemSampler();
            sys.Sample(snap, 1, new Dictionary<string, double>(), pu);
            Thread.Sleep(1000);
            var snap2 = ProcessSnapshot.Take();
            var r2 = new Dictionary<string, double>();
            sys.Sample(snap2, 1.0, r2, pu);
            o.WriteLine("system over 1 s: " + Dump(r2));

            // SteamVR's frame timing, read as a background application (never starts SteamVR).
            bool vr = snap2.Any(p => string.Equals(p.Name, "vrserver.exe", StringComparison.OrdinalIgnoreCase));
            string hmdSystem = null;
            if (!vr) o.WriteLine("SteamVR frame timing: SteamVR not running");
            else if (cfg.OpenVr == "off") o.WriteLine("SteamVR frame timing: off in config.ini");
            else
            {
                using (var ov = new OpenVrBaseline())
                {
                    ov.Connect(core.SteamDir);
                    o.WriteLine("SteamVR frame timing: " + ov.Status + (ov.Connected ? ", headset driver " + ov.HmdSystem + ", " + ov.HmdMaker + " " + ov.HmdModel + ", " + Fmt.Num(ov.DisplayHz) + " Hz" : ""));
                    if (ov.Connected)
                    {
                        hmdSystem = ov.HmdSystem;
                        ov.Fill(new Dictionary<string, double>());
                        Thread.Sleep(1000);
                        var vrRow = new Dictionary<string, double>();
                        ov.Fill(vrRow);
                        o.WriteLine("  over 1 s: " + Dump(vrRow));
                        // Information only: a headset asleep shows no frames, and this PC's state must not fail the self-test.
                        o.WriteLine("  frames shown in 1 s: " + (vrRow.ContainsKey("vr_fps") ? Fmt.Num(vrRow["vr_fps"]) : "none (headset asleep?)"));
                    }
                }
            }

            var chosen = StreamerRegistry.Choose(cfg.Streamer, all, snap2, hmdSystem);
            o.WriteLine("streamer now (" + cfg.Streamer + "): " + chosen.Name);
            var peerName = chosen.HeadsetPeerExe;
            var peer = peerName != null ? snap2.FirstOrDefault(p => string.Equals(p.Name, peerName, StringComparison.OrdinalIgnoreCase)) : null;
            var ip = HeadsetFinder.FromProcess(peer != null ? peer.Pid : 0);
            o.WriteLine("headset IP from " + (peerName ?? "(no TCP peer for this streamer)") + ": " + (ip != null ? ip.ToString() : "none"));
            var net = new NetSampler();
            net.SelectFor(ip ?? IPAddress.Parse("8.8.8.8"));
            o.WriteLine("adapter: " + net.NicName + " / " + net.NicDescription + ", link " + Fmt.Num(net.LinkMbps) + " Mb/s");
            net.Sample(new Dictionary<string, double>(), 1);
            Thread.Sleep(1000);
            var n2 = new Dictionary<string, double>();
            net.Sample(n2, 1.0);
            o.WriteLine("  over 1 s: " + Dump(n2));
            if (ip != null)
            {
                var pg = new Ping();
                for (int i = 0; i < 3; i++) { var rr = pg.Send(ip, 500); o.WriteLine("  ping " + ip + ": " + rr.Status + " " + rr.RoundtripTime + " ms"); }
            }

            foreach (var s in core.Sources.Concat(all.SelectMany(x => x.Logs)))
            {
                int lines = s.ParseTail(512 * 1024);
                o.WriteLine("log " + s.Id + ": " + (s.CurrentPath ?? "(not found)") + (lines >= 0 ? ", parsed " + lines + " lines" : ", unreadable"));
            }
            o.WriteLine("  metrics found in logs: " + Dump(Drain(core)));
            o.WriteLine("  state found in logs: " + core.DumpState());
            var evs = core.DrainEventsForTest();
            o.WriteLine("  events from logs: " + evs.Count);
            foreach (var e in evs.Select(e => Fmt.Trunc(e, 230)).Take(20)) o.WriteLine("    " + e);

            var sw = new SettingsWatcher(core);
            var steam = sw.Current("steamvr");
            o.WriteLine("SteamVR settings kept: " + (steam == null ? "none" : steam.Count + " keys"));
            try
            {
                using (var rd = new EventLogReader(new EventLogQuery("System", PathType.LogName, "*[System[(Level=2)]]") { ReverseDirection = true }))
                {
                    var rec = rd.ReadEvent();
                    o.WriteLine("event log: last System error " + (rec != null ? rec.TimeCreated + " " + rec.ProviderName + "/" + rec.Id : "none"));
                }
            }
            catch (Exception ex) { o.WriteLine("event log: " + ex.Message); }
            foreach (string d in DumpWatcher.Folders().Concat(all.SelectMany(x => x.CrashFolders)))
                o.WriteLine("crash folder " + (Directory.Exists(d) ? "present: " : "absent:  ") + d);
            o.WriteLine("adb (optional, for developers): " + (File.Exists(cfg.AdbPath) ? cfg.AdbPath : "not found"));
            var nls = all.OfType<NewLinkStreamer>().First();
            var nr = new Dictionary<string, double>();
            nls.Live.Fill(nr, DateTime.UtcNow);
            nls.Driver.Fill(nr, DateTime.UtcNow);
            o.WriteLine("NewLink live values: " + (nls.Live.Active || nls.Driver.Active ? Dump(nr) : "none right now"));
            if (hmdSample != null && File.Exists(hmdSample))
            {
                int c = 0;
                foreach (string l in File.ReadLines(hmdSample).Take(5)) { core.OnHmdLine(l); c++; }
                o.WriteLine("headset sample (" + c + " lines): " + Dump(Drain(core)) + " | " + core.DumpState());
            }
            Drain(core);
            core.DrainEventsForTest();
        }

        // ------------------------------------------------------------------ known samples
        static void Checks(TextWriter o, Core core)
        {
            // Columns: unique, and the ones of 1.3.0 unchanged and in the same order (old sessions and the viewer).
            string[] v13 =
            {
                "span_s", "streaming", "drv_fps", "drv_fps_min", "drv_fps_avg", "dashboard", "dash_open", "pose_rec", "pose_gap_ms", "sync_fail",
                "enc_avg100_ms", "enc_lat_ms", "frame_kb", "enc_cfg_w", "enc_cfg_kbps", "enc_cfg_fps", "enc_cfg_codec", "getframe_slow", "task_delay_ms",
                "audio_ovf", "svc_err", "drv_err", "drv_enc_fps", "drv_kbps", "enc_wait", "enc_skip_busy", "enc_skip_net", "net_queue_ms", "drv_rtt_ms",
                "hmd_kbps", "hmd_fps", "hmd_total_ms", "hmd_render_ms", "hmd_encode_ms", "hmd_decode_ms", "hmd_transport_ms", "hmd_slack_ms", "hmd_replaced",
                "hmd_rssi", "hmd_tx_link", "hmd_rx_link", "hmd_freq", "hmd_temp_c", "hmd_batt_temp_c", "hmd_batt", "hmd_charging", "hmd_load",
                "hmd_thermal", "hmd_app_fps", "hmd_stale", "hmd_tear", "hmd_cpu_lvl", "hmd_gpu_lvl", "hmd_cpu_pct", "hmd_gpu_pct", "hmd_ctl_left", "hmd_ctl_right",
                "batt_hmd", "batt_left", "batt_right", "ping_avg", "ping_max", "ping_loss", "net_tx_mbps", "net_rx_mbps", "net_err", "tcp_retrans", "udp_tx_pps",
                "udp_rx_err", "gpu_util", "gpu_mem_util", "enc_util", "dec_util", "nvenc_sess", "nvenc_fps", "nvenc_lat_us", "gpu_temp", "gpu_w",
                "gpu_clk", "mem_clk", "vram_mb", "pstate", "throttle", "gpu_fan_rpm", "gpu_pwr_pct", "gpu_shared_mb", "gpu_vendor",
                "cpu", "cpu_mhz", "ram_free_mb", "commit_pct", "ac_power", "vrchat_cpu", "vrchat_mb", "vrchat_gpu", "vrserver_cpu", "vrserver_mb",
                "vrcomp_cpu", "vrcomp_mb", "vrcomp_gpu", "vrserver_enc", "other_enc", "vrc_players", "vrc_err", "vrs_spam"
            };
            Check(o, "metrics columns are unique", Columns.Names.Distinct().Count() == Columns.Names.Length);
            Check(o, "the 1.3.0 columns come first, unchanged", Columns.Names.Take(v13.Length).SequenceEqual(v13),
                  string.Join(",", Columns.Names.Take(v13.Length).Where((c, i) => c != v13[i])));

            // sessions: one folder per day; a session of an older version moves into it and keeps its id
            string sd = Path.Combine(Path.GetTempPath(), "vrpl_selftest_sessions_" + Process.GetCurrentProcess().Id);
            string flat = Path.Combine(sd, "sessions", "20261205_143005"), day = Path.Combine(sd, "sessions", "2026-12-05", "14-30-05");
            Directory.CreateDirectory(flat);
            File.WriteAllText(Path.Combine(flat, "session.json"), "{}");
            Directory.CreateDirectory(Path.Combine(sd, "sessions", "2026-12-04", "23-59-59"));
            SessionStore.Migrate(sd);
            var stored = SessionStore.All(sd);
            Check(o, "sessions move to day folders and keep their id", !Directory.Exists(flat) && File.Exists(Path.Combine(day, "session.json"))
                  && SessionStore.DirOf(sd, "20261205_143005") == day && stored.Count == 2 && stored[0].Key == "20261204_235959"
                  && stored[1].Key == "20261205_143005" && stored[1].Value == day && SessionStore.IdOf(new DateTime(2026, 12, 5, 14, 30, 5)) == "20261205_143005",
                  string.Join(";", stored.Select(p => p.Key + "=" + p.Value)));
            Directory.Delete(day, true);
            SessionStore.RemoveEmptyDay(day);
            Check(o, "an empty day folder is removed", !Directory.Exists(Path.GetDirectoryName(day)) && Directory.Exists(Path.Combine(sd, "sessions", "2026-12-04")));
            Directory.Delete(sd, true);

            // config.ini
            string ini = Path.Combine(Path.GetTempPath(), "vrpl_selftest_" + Process.GetCurrentProcess().Id + ".ini");
            File.WriteAllText(ini, "streamer = ALVR\nopenvr = off\nalvr_port = 8099\nretention_days = 0\nmax_total_mb = 0\n");
            var c1 = Config.Load(ini);
            File.WriteAllText(ini, "streamer = unknown\n");
            var c2 = Config.Load(ini);
            File.Delete(ini);
            Check(o, "a disk budget of 0 means no limit", c1.RetentionDays == int.MaxValue && c1.MaxTotalMB == int.MaxValue);
            Check(o, "config.ini streamer, openvr, alvr_port", c1.Streamer == "alvr" && c1.OpenVr == "off" && c1.AlvrPort == 8099 && c2.Streamer == "auto",
                  c1.Streamer + "/" + c1.OpenVr + "/" + c1.AlvrPort + "/" + c2.Streamer);

            // user.ini: the window's settings win over config.ini, and only those keys are read from it
            string ud = Path.Combine(Path.GetTempPath(), "vrpl_selftest_user_" + Process.GetCurrentProcess().Id);
            var u1 = new Config { DataDir = ud, Streamer = "pico", SampleSec = 7, Language = "ja", Collect = "custom", CollectItems = new[] { "cpu", "logs" } };
            u1.SaveUser();
            File.AppendAllText(u1.UserFile, "ping_hz = 9\n");
            var follow = new Config { DataDir = ud };
            follow.LoadUser();
            File.WriteAllText(u1.UserFile, File.ReadAllText(u1.UserFile).Replace("collect = custom", "collect = essential").Replace("sample_sec = 7", "sample_sec = 9"));
            follow.LoadCollect();
            bool switched = follow.CollectKey == "essential" && follow.SampleSec == 7;
            File.WriteAllText(u1.UserFile, File.ReadAllText(u1.UserFile).Replace("collect = essential", "collect = custom").Replace("sample_sec = 9", "sample_sec = 7"));
            follow.LoadCollect();
            Check(o, "a mode that another program writes in user.ini is followed, and the custom list survives", switched && follow.CollectKey == "custom:cpu,logs", follow.CollectKey);
            var u2 = new Config { DataDir = ud };
            u2.LoadUser();
            Directory.Delete(ud, true);
            Check(o, "user.ini round trip, other keys ignored", u2.Streamer == "pico" && u2.SampleSec == 7 && u2.Language == "ja" && u2.PingHz == 1 && u2.Collect == "custom" && string.Join(",", u2.CollectItems) == "cpu,logs",
                  u2.Streamer + "/" + u2.SampleSec + "/" + u2.Language + "/" + u2.PingHz);
            var csvCells = SessionIndex.Split("a,\"b,c\",\"say \"\"hi\"\"\",,e");
            Check(o, "sessions.csv line split", csvCells.Count == 5 && csvCells[1] == "b,c" && csvCells[2] == "say \"hi\"" && csvCells[3] == "" && csvCells[4] == "e",
                  string.Join("|", csvCells));
            Texts.Load("fr");
            string fr = Texts.T("app.quit");
            Texts.Load("en");
            Check(o, "window texts load (fr), missing key falls back to the key", fr == "Quitter" && Texts.T("app.no_such_key") == "app.no_such_key", fr);

            // streamer choice
            var all = StreamerRegistry.All();
            foreach (var x in all) x.Bind(core);
            // NewLink streaming on this PC right now wins over any driver name: these checks leave it out.
            var noLive = all.Where(s => s.Id != "newlink").ToArray();
            Check(o, "auto picks Steam Link from the headset's driver name", StreamerRegistry.Choose("auto", noLive, new List<ProcInfo>(), "vrlink").Id == "steamlink");
            Check(o, "auto picks ALVR from the headset's driver name", StreamerRegistry.Choose("auto", noLive, new List<ProcInfo>(), "ALVR").Id == "alvr");
            Check(o, "auto picks NewLink from the headset's driver name", StreamerRegistry.Choose("auto", all, new List<ProcInfo>(), "newlink").Id == "newlink");
            Check(o, "a fixed streamer wins over detection", StreamerRegistry.Choose("vd", all, new List<ProcInfo>(), "newlink").Id == "vd");
            Check(o, "auto with a Virtual Desktop process picks it",
                  StreamerRegistry.Choose("auto", all.Where(s => s.Id != "newlink").ToArray(), new List<ProcInfo> { new ProcInfo { Name = "VirtualDesktop.Streamer.exe" } }, null).Id == "vd");
            Check(o, "auto with nothing known picks none",
                  StreamerRegistry.Choose("auto", all.Where(s => s.Id != "newlink").ToArray(), new List<ProcInfo>(), "lighthouse").Id == "none");

            // NewLink
            var nl = all.OfType<NewLinkStreamer>().First();
            string model;
            var hs = nl.Live.Parse("{\"t\":1,\"source\":\"newlink-app\",\"model\":\"Test HMD\",\"battery\":{\"percent\":76,\"charging\":true,\"tempC\":31.2},"
                + "\"thermalStatus\":2,\"streaming\":true,\"wifi\":{\"mhz\":5180,\"band\":\"5 GHz\",\"rssiDbm\":-52,\"txMbps\":1201,\"rxMbps\":864},"
                + "\"displayHz\":90,\"fpsShown\":88.6,\"decodeMs\":3.21,\"networkMbps\":81.2,\"slackP05Ms\":4.5,\"framesReceived\":90,\"framesReplaced\":2}", out model);
            Expect(o, "NewLink headset app values", hs, "hmd_batt", 76, "hmd_charging", 1, "hmd_thermal", 2, "hmd_rssi", -52, "hmd_fps", 88.6, "hmd_kbps", 81200, "hmd_replaced", 2);
            bool dstream;
            var dr = nl.Driver.Parse("{\"streaming\":1,\"presented_fps\":90.0,\"encoded_fps\":89.0,\"encode_ms_avg\":4.10,\"encode_ms_max\":7.20,\"frame_kb\":104.5,"
                + "\"sent_kbps\":148000,\"target_kbps\":150000,\"waited\":3,\"skipped_busy\":0,\"skipped_network\":1,\"queue_ms\":0.0,\"rtt_ms\":3.40,"
                + "\"render_px\":2208,\"encode_px\":1632,\"fps\":90,\"codec\":\"hevc\",\"foveated\":1}", out dstream);
            // NewLink's OpenXR runtime: the driver's format plus the game; a session while a game runs on it
            string rf = Path.Combine(Path.GetTempPath(), "vrpl_selftest_runtime_" + Process.GetCurrentProcess().Id + ".json");
            File.WriteAllText(rf, "{\"source\":\"openxr\",\"game\":\"Phasmophobia\",\"streaming\":1,\"presented_fps\":89.0,\"encoded_fps\":89.0,"
                + "\"encode_ms_avg\":3.00,\"encode_ms_max\":5.00,\"frame_kb\":60.0,\"sent_kbps\":95000,\"target_kbps\":100000,\"render_px\":2208,"
                + "\"encode_px\":2208,\"fps\":90,\"codec\":\"hevc\"}");
            var rt = new DriverLive(rf);
            var rrow = new Dictionary<string, double>();
            bool rfill = rt.Fill(rrow, DateTime.UtcNow);
            Check(o, "NewLink runtime values and game", rfill && rt.Streaming && rt.Game == "Phasmophobia" && Val(rrow, "drv_fps") == 89 && Val(rrow, "enc_cfg_w") == 2208,
                  rt.Game + " " + string.Join(",", rrow.Select(kv => kv.Key + "=" + kv.Value)));
            File.WriteAllText(rf, "{\"source\":\"openxr\",\"game\":\"\",\"streaming\":0,\"fps\":90}");
            File.SetLastWriteTimeUtc(rf, DateTime.UtcNow.AddSeconds(1));   // a new file, even within the same clock tick
            rt.Refresh(DateTime.UtcNow);
            Check(o, "NewLink runtime without a game holds no session", rt.Game == null && !rt.Streaming);
            File.Delete(rf);
            Expect(o, "NewLink driver values", dr, "drv_fps", 90, "drv_enc_fps", 89, "enc_avg100_ms", 4.1, "enc_cfg_kbps", 75000, "enc_cfg_codec", 2, "drv_rtt_ms", 3.4, "enc_skip_net", 1);
            var steam = new SortedDictionary<string, string> { { "driver_newlink.eyeSize", "1632" }, { "driver_newlink.bitrateKbps", "75000" }, { "driver_newlink.codec", "hevc" } };
            var cells = new Dictionary<string, string>();
            nl.IndexCells(steam, cells);
            Check(o, "NewLink settings in sessions.csv", cells["resolution"] == "1632" && cells["bitrate_mbps"] == "150" && cells["codec"] == "hevc",
                  string.Join(", ", cells.Select(kv => kv.Key + "=" + kv.Value)));

            var parsed = NewLinkStreamer.ParseSettings("refreshRate=90\r\neyeSize=2208\nmicDevice=Line = 1\n");
            Check(o, "NewLink's settings file", parsed["eyeSize"] == "2208" && parsed["refreshRate"] == "90" && parsed["micDevice"] == "Line = 1");

            // PICO Connect (log formats of PICO Connect 10.6.6 / Streaming Service 2.2.4.4)
            var pico = all.OfType<PicoStreamer>().First();
            pico.Attach(core);
            var svc = pico.Logs[0];
            pico.PsServer(svc, "[2026-11-21 05:48:47.865] [PSS] [debug] [12024|50060]video_stream_encoder.cpp:202 OnFrame: 0 1462000 32818586 (x)");
            pico.PsServer(svc, "[2026-11-21 05:48:47.871] [PSS] [debug] [12024|50060]video_stream_encoder.cpp:230 OnEncodedFrame: 0 1462000 32818592 (x)");
            pico.PsServer(svc, "[2026-11-21 05:48:47.872] [PSS] [debug] [12024|50060]video_sender.cpp:88 SendEncodedImage: layer= 0, index= 1462000, size= 102400");
            pico.PsServer(svc, "[2026-11-21 05:48:47.873] [PSS] [info] [12024|50060]encoder.cpp:12 CalculateAverageEncodeTime: average encode time(100 frames): 5");
            pico.PsServer(svc, "[2026-11-21 05:48:47.874] [PSS] [error] [12024|50060]session.cpp:40 OnPeerError: connection reset");
            pico.Driver(pico.Logs[1], "[2026-11-21 05:48:48.001] [PSS] [info] [3000|3001]driver.cpp:10 PostPresent: current actual fps: 89.5 history average fps: 90.0");
            pico.Driver(pico.Logs[1], "[2026-11-21 05:48:48.002] [PSS] [warning] [3000|3001]pose.cpp:20 UpdatePose: enter pose recovery mode, since last: 312ms");
            var pr = Drain(core);
            Expect(o, "PICO service and driver logs", pr, "enc_lat_ms", 6, "frame_kb", 100, "enc_avg100_ms", 5, "svc_err", 1, "drv_fps", 89.5, "drv_fps_avg", 90, "pose_rec", 1, "pose_gap_ms", 312);

            // VRChat log: avatars loaded and downloaded
            var vrcLog = core.Sources.First(x => x.Id == "vrchat");
            Parsers.VrChat(vrcLog, "2026.12.18 21:27:28 Debug      -  [Behaviour] Avatar is Ready, Initializing");
            Parsers.VrChat(vrcLog, "2026.12.18 21:27:32 Debug      -  [Behaviour] Avatar is Ready, Initializing");
            Parsers.VrChat(vrcLog, "2026.12.18 21:28:49 Debug      -  [AssetBundleDownloadManager] Download for avatar (Worn:0 Dist:8.57) (29.6 MB) started 0 seconds and completed 2 seconds after queueing.");
            Expect(o, "VRChat avatars loaded and downloaded", Drain(core), "vrc_avatar_loads", 2, "vrc_avatar_dl_mb", 29.6);
            Check(o, "VRChat raw copy keeps world changes, drops players and the headset serial",
                  Parsers.VrChatRaw("2026.12.18 21:28:49 Debug      -  [Behaviour] Entering Room: Test World")
                  && !Parsers.VrChatRaw("2026.12.18 21:28:49 Debug      -  [Behaviour] Switching Someone to avatar Fox")
                  && !Parsers.VrChatRaw("2026.12.18 21:28:49 Debug      -  [Behaviour] Initialized PlayerAPI \"Someone\" is remote")
                  && !Parsers.VrChatRaw("2026.12.18 21:28:49 Debug      -  <b>[SteamVR]</b> Initialized. Connected to x : SERIAL")
                  && Parsers.VrChatRaw("2026.12.18 21:28:49 Debug      -  [AssetBundleDownloadManager] Starting download of Avatar @ 10 MB, 0 still queued."));
            Parsers.VrChat(vrcLog, "2026.12.18 21:30:00 Debug      -  VRCApplication: HandleApplicationQuit at 241.401");
            Check(o, "VRChat quit line gives an event", core.DrainEventsForTest().Any(e => e.Contains("\"kind\":\"quit\"")));
            // VRChat crash: the avatar still being built when it stopped comes first, with its author and who wore it
            foreach (string l in new[] {
                "2026.12.18 22:00:00 Debug      -  [Behaviour] Switching Someone to avatar Fox",
                "2026.12.18 22:00:01 Debug      -  [AssetBundleDownloadManager] Starting download of Avatar @ 117 MB, 0 still queued.",
                "2026.12.18 22:00:02 Debug      -  [AssetBundleDownloadManager] [112] Unpacking Avatar (Fox by Maker)",
                "2026.12.18 22:00:04 Debug      -  [Behaviour] Avatar has 1 colliders. These will add an additional performance cost when active and no mirrors/cameras are active.",
                "2026.12.18 22:00:04 Debug      -  [Behaviour] CacheComponents: ParticleSystems 9, AudioSources 7",
                "2026.12.18 22:00:04 Debug      -  [Behaviour] Avatar is Ready, Initializing",
                "2026.12.18 22:00:30 Debug      -  [Behaviour] Switching Other to avatar Crasher (by me)",
                "2026.12.18 22:00:31 Debug      -  [AssetBundleDownloadManager] [113] Unpacking Avatar (Crasher (by me) by Bad Maker)",
                "2026.12.18 22:00:32 Debug      -  [Behaviour] Loading avatar for Joiner",   // a stand-in: its figures are not the crasher's
                "2026.12.18 22:00:32 Debug      -  [Behaviour] CacheComponents: ParticleSystems 1, AudioSources 0" })
                Parsers.VrChat(vrcLog, l);
            Drain(core);
            core.DrainEventsForTest();
            string rep = Parsers.ReportAvatarSuspects(new DateTime(2026, 12, 18, 22, 0, 35), "crashed: test");
            Check(o, "VRChat crash names the avatar still being built, its author and wearer, then the others",
                  rep != null && rep.StartsWith("Avatar \"Crasher (by me)\" by Bad Maker, worn by Other, loaded 4 s before (still being built)")
                  && rep.Contains("\"Fox\" by Maker, worn by Someone, loaded 33 s before (117 MB, 9 particle systems, 7 audio sources, 1 colliders)")
                  && core.DrainEventsForTest().Any(e => e.Contains("\"kind\":\"avatar_suspect\"") && e.Contains("\"wearer\":\"Other\"")), rep);
            // The same crash after a hang: VRChat wrote nothing for 3 minutes, then Windows closed it
            rep = Parsers.ReportAvatarSuspects(new DateTime(2026, 12, 18, 22, 3, 40), "crashed: test");
            Check(o, "after a hang, the avatars are counted from VRChat's last line", rep != null && rep.StartsWith("Avatar \"Crasher (by me)\" by Bad Maker"), rep);
            core.DrainEventsForTest();
            string nowTs = DateTime.Now.ToString("yyyy.MM.dd HH:mm:ss");
            core.OnProcessExit("VRChat", 1, true, 0xFFFFFFFFL, TimeSpan.FromMinutes(5));
            Parsers.VrChat(vrcLog, nowTs + " Debug      -  VRCApplication: HandleApplicationQuit at 241.401");   // read after the exit was seen
            core.RunPending(DateTime.UtcNow.AddSeconds(4));
            bool quiet = !core.DrainEventsForTest().Any(e => e.Contains("avatar_suspect")) && !core.IncidentQueued("exit_vrchat");
            core.OnProcessExit("vrserver", 2, true, 1, TimeSpan.FromMinutes(5));
            quiet &= !core.IncidentQueued("exit_vrserver");
            core.OnProcessExit("vrserver", 2, true, 0xFFFFFFFFL, TimeSpan.FromMinutes(5));
            Check(o, "a normal close of VRChat or SteamVR is no incident, a killed SteamVR is one", quiet && core.IncidentQueued("exit_vrserver"));
            Parsers.LearnPlayers("2026.12.18 21:28:00 Debug      -  [Behaviour] OnPlayerJoined Some One (usr_0123abcd-0000)\r\n2026.12.18 21:28:00 Debug      -  [Behaviour] OnPlayerJoined Debug\n");
            Check(o, "VRChat raw copy drops the lines a world writes with a player's name",
                  !Parsers.VrChatRaw("2026.12.18 21:28:49 Debug      -  Owner set to Some One")
                  && !Parsers.VrChatRaw("2026.12.18 21:28:49 Debug      -  [AssetBundleDownloadManager] [112] Unpacking Avatar (Fox by Maker)")
                  && Parsers.VrChatRaw("2026.12.18 21:28:49 Debug      -  Owner set to Some Oneself"));
            Check(o, "VRChat closing cleanly is told apart from a crash", Parsers.VrChatQuitSince(new DateTime(2026, 12, 18, 21, 29, 0)));

            // Freeze causes, from one second of values. Order: fps, usual; throughput, usual; pings lost, slowest; pose gap; pictures held
            // back, queue; game GPU ms, usual, worst; GPU %, usual; encode ms, usual; just after a GPU freeze.
            double no = double.NaN;
            Func<KeyValuePair<string, string>?, string> say = f => f == null ? "none" : f.Value.Key + ": " + f.Value.Value;
            Action<string, KeyValuePair<string, string>?, string> freeze = (what, f, want) => Check(o, what, say(f).StartsWith(want), say(f));
            freeze("a GPU overload is reported as one, the encoder and the throughput as its consequences",
                Core.FreezeCause(8, 72, 14.85, 60, 0, 3, no, 0, 0, 133, 16, 135, 100, 38, 149, 9, false),
                "gpu: GPU overload: the game's GPU time per frame rose from 16 to 133 ms, GPU at 100 %. Then: encoding slowed from 9 to 149 ms per frame; stream throughput fell");
            freeze("a GPU load jump with a steady picture is no freeze", Core.FreezeCause(35, 36, 60, 60, 0, 3, no, 0, 0, no, no, no, 100, 40, no, no, false), "none");
            freeze("a GPU load jump with fewer pictures is a GPU freeze", Core.FreezeCause(18, 36, 60, 60, 0, 3, no, 0, 0, no, no, no, 100, 40, no, no, false), "gpu: GPU overload: GPU load jumped");
            freeze("a slow encoder on a full GPU is a GPU freeze", Core.FreezeCause(20, 36, 60, 60, 0, 3, no, 0, 0, 20, 18, 25, 97, 90, 80, 9, false), "gpu: GPU overload: GPU at 97 %");
            freeze("an encoder stall without GPU load is an encoder freeze", Core.FreezeCause(20, 72, 60, 60, 0, 3, no, 0, 0, 12, 12, 15, 40, 40, 80, 9, false), "encoder: ");
            freeze("fewer pictures and less throughput with good pings is the game, not the network",
                Core.FreezeCause(10, 72, 5, 80, 0, 3, no, 0, 0, 12, 12, 15, 40, 40, 9, 9, false), "game: ");
            freeze("fewer pictures, less throughput and slow pings is the network", Core.FreezeCause(20, 72, 5, 80, 0, 180, no, 0, 0, 12, 12, 15, 40, 40, 9, 9, false), "network: Network: ping peaked");
            freeze("a steady second is no freeze", Core.FreezeCause(72, 72, 60, 60, 0, 3, no, 0, 0, 12, 12, 15, 40, 40, 9, 9, false), "none");
            freeze("a throughput drop alone is no freeze", Core.FreezeCause(72, 72, 5, 60, 0, 3, no, 0, 0, 12, 12, 15, 40, 40, 9, 9, false), "none");
            freeze("two lost pings among good ones are no freeze", Core.FreezeCause(72, 72, 60, 60, 2, 4, no, 0, 0, 12, 12, 15, 40, 40, 9, 9, false), "none");
            freeze("a second without any ping answer is a Wi-Fi or headset freeze", Core.FreezeCause(72, 72, 5, 80, 2, no, no, 0, 0, 12, 12, 15, 40, 40, 9, 9, false), "headset: ");
            freeze("one very slow GPU frame that costs pictures is a GPU stutter", Core.FreezeCause(50, 72, 60, 60, 0, 3, no, 0, 0, 16, 16, 459, 40, 40, 9, 9, false),
                "gpu: GPU overload: one frame took 459 ms on the GPU (usually 16 ms)");
            freeze("a game that starts is no freeze", Core.FreezeCause(1, 2, 5, 80, 0, 3, no, 0, 0, 300, 1, 400, 100, 10, 112, 0, false), "none");
            freeze("an encoder stall right after a GPU overload stays a GPU freeze", Core.FreezeCause(20, 72, 60, 60, 0, 3, no, 0, 0, 12, 12, 15, 40, 40, 80, 9, true), "gpu: After a GPU overload: ");
            // GPU held back. Order: throttle reasons, power limit in force, highest accepted. From a laptop in balanced, then in performance mode.
            Check(o, "a low power limit, heat and a hardware slowdown hold the GPU back",
                  Core.GpuLimit(4, 62, 140) == "power" && Core.GpuLimit(1028, 62, 140) == "power" && Core.GpuLimit(36, 109, 140) == "heat" && Core.GpuLimit(0x88, no, no) == "hardware");
            Check(o, "a GPU at its normal power limit, idle or unknown is not held back",
                  Core.GpuLimit(4, 115, 140) == null && Core.GpuLimit(4, 320, 400) == null && Core.GpuLimit(1025, 62, 140) == null && Core.GpuLimit(no, 62, 140) == null
                  && Core.GpuLimit(4, no, 140) == null && Core.GpuLimit(4, 62, no) == null);
            Check(o, "too slow needs lost pictures and a busy GPU, at any headset rate", Core.GpuTooSlow(10.4, 78, 90) && Core.GpuTooSlow(12, 60, 72) && !Core.GpuTooSlow(10.4, 90, 90)
                  && !Core.GpuTooSlow(6, 40, 90) && !Core.GpuTooSlow(10.4, 71, 72) && !Core.GpuTooSlow(no, 40, 90) && !Core.GpuTooSlow(20, 40, no));
            Check(o, "a game whose thread is slower than the GPU and the headset's rate is limited by the processor", Core.CpuTooSlow(Core.CpuMs(74, 27), 14, 37, 90)
                  && !Core.CpuTooSlow(Core.CpuMs(74, 27), 25, 37, 90) && !Core.CpuTooSlow(Core.CpuMs(74, 11.1), 5, 90, 90) && !Core.CpuTooSlow(Core.CpuMs(20, 22.2), 5, 45, 90)
                  && !Core.CpuTooSlow(Core.CpuMs(no, 27), 14, 37, 90) && !Core.CpuTooSlow(Core.CpuMs(100, 0), 14, 0, 90));
            string limited = Core.CpuLimitedMessage(20, 90, 12, "a.exe 9 %");
            Check(o, "the processor's message names the other programs only when they matter", limited.EndsWith("20 ms per picture, the headset leaves 11.1 ms")
                  && Core.CpuLimitedMessage(20, 90, 35, "a.exe 30 %").EndsWith("11.1 ms. Other programs use 35 %: a.exe 30 %"), limited);
            Check(o, "a processor 20 % under its usual speed is held back, 4 % is not", Core.CpuHeld(3619, 5217) && Core.CpuHeld(3792, 4740) && !Core.CpuHeld(4550, 4740) && !Core.CpuHeld(3619, 0) && !Core.CpuHeld(no, 4740));
            string stateFile = Path.Combine(Path.GetTempPath(), "vrpl_selftest_state_" + Process.GetCurrentProcess().Id + ".ini");
            Core.SaveState(stateFile, "headset_ip", "10.0.0.2"); Core.SaveState(stateFile, "usual_cpu_mhz", "4740"); Core.SaveState(stateFile, "headset_ip", "10.0.0.3");
            Check(o, "state.ini keeps each value", Core.LoadState(stateFile, "headset_ip") == "10.0.0.3" && Core.LoadState(stateFile, "usual_cpu_mhz") == "4740" && Core.LoadState(stateFile, "x") == "");
            File.Delete(stateFile);
            int me = Process.GetCurrentProcess().Id;
            ProcessSnapshot.WatchPid = me;
            var load = new SystemSampler();
            load.Sample(ProcessSnapshot.Take(), 1, new Dictionary<string, double>(), null);
            var busy = Stopwatch.StartNew();
            while (busy.ElapsedMilliseconds < 400) { }
            var loadRow = new Dictionary<string, double>();
            load.Sample(ProcessSnapshot.Take(), busy.Elapsed.TotalSeconds, loadRow, null);
            ProcessSnapshot.WatchPid = 0;
            var between = new Dictionary<string, double>();
            load.Sample(null, 1, between, null);
            Check(o, "between two lists of programs, the last values are repeated", between["game_thread"] == loadRow["game_thread"] && between["other_cpu"] == loadRow["other_cpu"]);
            busy.Restart();
            while (busy.ElapsedMilliseconds < 400) { }
            ProcessSnapshot.WatchPid = me;
            var after = new Dictionary<string, double>();
            load.Sample(ProcessSnapshot.Take(), busy.Elapsed.TotalSeconds, after, null);
            ProcessSnapshot.WatchPid = 0;
            Check(o, "a list covers the seconds since the last one", after["game_thread"] > 20 && after["game_thread"] < 45, Fmt.Num(after["game_thread"]));
            Check(o, "a thread that never waits reads about 100 % of a processor", loadRow["game_thread"] > 70 && loadRow["game_thread"] < 115 && loadRow["other_cpu"] > 0 && loadRow["other_cpu"] <= 100,
                  Fmt.Num(loadRow["game_thread"]) + " / " + Fmt.Num(loadRow["other_cpu"]) + " " + load.TopOthers);
            var listed = Measures.Items.SelectMany(i => i.Columns).Where(c => c != "logs" && c != "programs").Concat(Measures.Always).ToList();
            Check(o, "every column belongs to one item of the collected data", listed.Count == listed.Distinct().Count() && new HashSet<string>(listed).SetEquals(Columns.Names),
                  string.Join(",", Columns.Names.Except(listed).Concat(listed.Except(Columns.Names))));
            Measures.Use(Measures.Of("essential", null));
            bool alerts = new[] { "drv_fps", "vr_app_gpu_ms", "vr_app_gpu_ms_max", "vr_frame_ms", "gpu_util", "throttle", "enc_avg100_ms", "ping_loss", "ping_max", "net_tx_mbps", "net_queue_ms",
                                  "enc_skip_net", "pose_gap_ms", "commit_pct", "ram_free_mb", "vram_mb", "gpu_temp" }.All(c => !Measures.Off.Contains(c));
            var some = Columns.Line(DateTime.Now, new Dictionary<string, double> { { "drv_fps", 90 }, { "cpu_mhz", 4000 } }).Split(',');
            Check(o, "essential keeps what the freeze alerts read and leaves the rest empty", alerts && !Measures.Programs && !Measures.On("logs")
                  && some[2 + Array.IndexOf(Columns.Names, "drv_fps")] == "90" && some[2 + Array.IndexOf(Columns.Names, "cpu_mhz")] == "" && some[2 + Array.IndexOf(Columns.Names, "vrc_err")] == "");
            Measures.Use(Measures.Of("custom", new[] { "cpu", "unknown" }));
            Check(o, "custom collects only its items", Measures.On("cpu") && !Measures.On("gpu_util") && !Measures.AnyOf("gpu") && !Measures.Headset && Measures.Off.Contains("vr_app_gpu_ms"));
            Measures.Use(Measures.Of("full", null));
            Check(o, "full collects everything", Measures.Off.Count == 0 && Measures.Programs && Measures.Headset);
            var secs = new Queue<int>();
            Check(o, "held back is told after 3 minutes, not before", Enumerable.Range(0, 179).All(i => !Core.HeldLong(secs, i % 3 == 0 ? 2 : 1)) && Core.HeldLong(secs, 1));
            secs.Clear();
            Check(o, "a limit met half of the time, or that costs few pictures, is not told",
                  Enumerable.Range(0, 600).All(i => !Core.HeldLong(secs, i % 2 * 2)) && Enumerable.Range(0, 600).All(i => !Core.HeldLong(secs, i < 180 ? 0 : i % 5 == 0 ? 2 : 1)));
            Check(o, "the held back message names the limit", Core.GpuHeldMessage("power", 62.3, 140, 54) == "GPU limited to 62 W of the 140 W it accepts. Check the PC's performance mode and its charger"
                  && Core.GpuHeldMessage("heat", 109, 140, 87).Contains("temperature (87 C)."), Core.GpuHeldMessage("power", 62.3, 140, 54));
            var t0 = new DateTime(2026, 12, 19, 3, 10, 36, DateTimeKind.Utc);
            Check(o, "freeze seconds within 5 s make one alert, a later one a new alert",
                  Core.SameFreeze(t0, t0.AddSeconds(1)) && Core.SameFreeze(t0, t0.AddSeconds(5.02)) && !Core.SameFreeze(t0, t0.AddSeconds(8))
                  && !Core.SameFreeze(DateTime.MinValue, t0));
            Check(o, "PICO lines with the serial, an id or a token are left out", PicoStreamer.HasIds("connect PA0000TEST0000001 ok") && PicoStreamer.HasIds("x token: 12")
                  && PicoStreamer.Clean("lost PA0000TEST0000001") == "lost <serial>" && PicoStreamer.Clean("token=1 PA0000TEST0000001") == null
                  && PicoStreamer.HasIds("\"device_id\":1") && !PicoStreamer.HasIds("OnPeerError: connection reset"));
            Check(o, "frame rates stay per second after a late tick", OpenVrBaseline.Rate(90, 1.0003, 128, 0, 1) == 90 && OpenVrBaseline.Rate(180, 2, 256, 0, 2) == 90
                  && OpenVrBaseline.Rate(128, 8.1, 128, 10, 10 + 127 / 90.0) == 90 && OpenVrBaseline.Rate(0, 1, 128, 0, 0) == 0);
            Check(o, "only LAN addresses are taken for the headset", new[] { "192.168.1.9", "10.0.0.2", "172.20.0.4", "169.254.1.1" }.All(a => HeadsetFinder.IsLan(IPAddress.Parse(a)))
                  && !new[] { "8.8.8.8", "172.32.0.1", "127.0.0.1" }.Any(a => HeadsetFinder.IsLan(IPAddress.Parse(a))));
            Check(o, "PICO streaming follows its driver's frame rate", pico.IsStreaming(pr) == true);
            pico.PsServer(svc, "[2026-11-21 05:48:49.000] [PSS] [info] [12024|50060]encoder.cpp:99 SetEncoderParam: codec_config codec_type= 2,codec_mode= 0,w= 1472,h= 1472,bps= 76800,fps= 90,color_format= 0,bitrate_mode= 2,slice_enabled= 0");
            Check(o, "PICO encoder settings", core.GetState("enc_cfg_w", 0) == 1472 && core.GetState("enc_cfg_kbps", 0) == 76800 && core.GetState("enc_cfg_codec", 0) == 2, core.DumpState());
            pico.PicoApp(pico.Logs[2], "[Nov-20-2026 22:23:24.790] [info]  receive json event, type: DeviceBatteryVolumesEvent, data: [{\"battery_percent\":81,\"device_type\":\"kDeviceTypeHead\"},{\"battery_percent\":64,\"side\":\"kSideLeft\"}]");
            Check(o, "PICO Connect batteries", core.GetState("batt_hmd", 0) == 81 && core.GetState("batt_left", 0) == 64, core.DumpState());
            pico.HmdLine("11-21 05:48:50.000  1000  2000 I PSS     : TryToSendStatics: send streaming statics {video_stream_stats { bitrate_kbps: 25940 frame_rate: 72 total_delay: 40 game_render_time_cost: 8 encode_time_cost: 6 decode_time_cost: 5 transport_delay: 10 width: 1920 height: 1920 } use_wire_network_flag: false}");
            Expect(o, "PICO headset statistics over adb", Drain(core), "hmd_kbps", 25940, "hmd_fps", 72, "hmd_total_ms", 40, "hmd_decode_ms", 5, "hmd_transport_ms", 10);
            pico.Detach();

            // ALVR (event JSON of ALVR's dashboard WebSocket)
            var alvr = all.OfType<AlvrStreamer>().First();
            alvr.Bind(core);   // no Attach: that would connect to a running ALVR
            alvr.OnMessage("{\"timestamp\":\"05:48:50.100\",\"event_type\":{\"id\":\"GraphStatistics\",\"data\":{\"total_pipeline_latency_s\":0.042,\"game_time_s\":0.008,"
                + "\"server_compositor_s\":0.001,\"encoder_s\":0.005,\"network_s\":0.012,\"decoder_s\":0.004,\"decoder_queue_s\":0.001,\"client_compositor_s\":0.002,"
                + "\"vsync_queue_s\":0.006,\"client_fps\":71.5,\"server_fps\":72.0,\"bitrate_directives\":{\"requested_bitrate_bps\":30000000},\"throughput_bps\":50000000,\"bitrate_bps\":30000000}}}");
            alvr.OnMessage("{\"timestamp\":\"05:48:50.110\",\"event_type\":{\"id\":\"GraphStatistics\",\"data\":{\"total_pipeline_latency_s\":0.044,\"game_time_s\":0.008,"
                + "\"encoder_s\":0.007,\"network_s\":0.012,\"decoder_s\":0.004,\"client_fps\":72.5,\"server_fps\":72.0,\"bitrate_bps\":30000000}}}");
            alvr.OnMessage("{\"timestamp\":\"05:48:50.500\",\"event_type\":{\"id\":\"StatisticsSummary\",\"data\":{\"video_packets_total\":1,\"video_packets_per_sec\":1,"
                + "\"video_mbytes_total\":1,\"video_mbits_per_sec\":29.5,\"total_latency_ms\":43.0,\"network_latency_ms\":12.0,\"encode_latency_ms\":6.0,"
                + "\"decode_latency_ms\":4.0,\"client_fps\":72,\"server_fps\":72,\"battery_hmd\":55,\"hmd_plugged\":false}}}");
            alvr.OnMessage("{\"timestamp\":\"05:48:51.000\",\"event_type\":{\"id\":\"Log\",\"data\":{\"severity\":\"Error\",\"content\":\"Encoder failed\"}}}");
            var ar = Drain(core);
            Expect(o, "ALVR statistics", ar, "hmd_total_ms", 43, "hmd_encode_ms", 6, "hmd_transport_ms", 12, "hmd_fps", 72, "drv_fps", 72, "drv_kbps", 30000, "drv_err", 1);
            Check(o, "ALVR streaming follows its statistics", alvr.IsStreaming(ar) == true);
            var ae = core.DrainEventsForTest();
            Check(o, "ALVR errors become events", ae.Any(e => e.Contains("Encoder failed")), string.Join(" | ", ae));

            // Steam Link's driver log (SteamVR's format)
            var sl = all.OfType<SteamLinkStreamer>().First();
            Parsers.SteamLink(sl.Logs[0], "Sun Nov 29 2026 15:34:50.443 [Error] - SVLDataLink: link lost");
            Parsers.SteamLink(sl.Logs[0], "Sun Nov 29 2026 15:34:50.444 [Info] - SVLDriver::Init()");
            var se = core.DrainEventsForTest();
            Expect(o, "Steam Link driver errors", Drain(core), "drv_err", 1);
            Check(o, "Steam Link warnings become events, info lines do not", se.Count == 1 && se[0].Contains("link lost"), string.Join(" | ", se));

            // metrics rows over several seconds: averages, sums, peaks and the worst frame rate
            var ag = new MetricsAggregator { SampleSec = 3 };
            Dictionary<string, double> agRow = null;
            double[] fps = { 90, 60, 89 };
            for (int i = 0; i < 3; i++)
                agRow = ag.Add(DateTime.Now, new Dictionary<string, double> { { "drv_fps", fps[i] }, { "pose_rec", 1 }, { "ping_max", 10 * (i + 1) }, { "throttle", 1 << i },
                                                                              { "vr_reproj", 2 }, { "vr_app_gpu_ms_max", i } });
            Expect(o, "3 s metrics row", agRow ?? new Dictionary<string, double>(), "drv_fps", 79.667, "drv_fps_min", 60, "ping_max", 30, "pose_rec", 3, "span_s", 3, "throttle", 7,
                   "vr_reproj", 6, "vr_app_gpu_ms_max", 2);
            ag.Add(DateTime.Now, new Dictionary<string, double> { { "span_s", 1 } });
            agRow = ag.Add(new DateTime(2026, 12, 25, 1, 58, 5), new Dictionary<string, double> { { "span_s", 8 } });
            Check(o, "a row held up by a blocked PC covers its real time", agRow != null && agRow["span_s"] == 9 && Core.Span(8.2) == 8 && Core.Span(1.02) == 1 && Core.Span(30000) == 1);
            ag.Add(new DateTime(2026, 12, 25, 1, 58, 5), new Dictionary<string, double> { { "span_s", 8 } });
            Check(o, "and starts when the block began", ag.LastStart == new DateTime(2026, 12, 25, 1, 57, 58), Fmt.Ts(ag.LastStart));
            var still = nl.Live.Parse("{\"streaming\":true,\"fpsShown\":null}", out model);
            Check(o, "a headset that shows no picture reads 0 fps", still["hmd_fps"] == 0 && !nl.Live.Parse("{\"streaming\":true}", out model).ContainsKey("hmd_fps")
                  && !nl.Live.Parse("{\"streaming\":false,\"fpsShown\":null}", out model).ContainsKey("hmd_fps"));
            var stall = new KeyValuePair<string, string>("game", "Game or PC: frame rate fell from 90 to 9, with no sign of a GPU, encoder or network problem");
            Check(o, "a driver fault or a full memory is told before what followed", Core.PcCause(stall, true, 99).Value == "Display driver failed. Then: frame rate fell from 90 to 9"
                  && Core.PcCause(stall, false, 98.4).Key == "memory" && Core.PcCause(stall, false, 98.4).Value == "PC memory full (98 % reserved). Then: frame rate fell from 90 to 9"
                  && Core.PcCause(stall, false, 90).Key == "game" && Core.PcCause(stall, false, no).Key == "game");
            Check(o, "exit code 0xC0000409 is a crash", ExitCodes.IsCrash(0xC0000409));

            // A session cut by a crash: closed once, with a sessions.csv row from its files
            string cutData = Path.Combine(Path.GetTempPath(), "vrpl_selftest_cut_" + Process.GetCurrentProcess().Id), cut = Path.Combine(cutData, "s");
            Directory.CreateDirectory(Path.Combine(cut, "incidents", "20261219_170000_freeze_suspect"));
            File.WriteAllText(Path.Combine(cut, "session.json"), "{\n  \"id\": \"20261219_165500\",\n  \"start\": \"2026-12-19 16:55:00.000\",\n  \"status\": \"recording\",\n"
                + "  \"static\": {\"streamer\":{\"id\":\"newlink\",\"name\":\"NewLink\"}}\n}\n");
            File.WriteAllText(Path.Combine(cut, "metrics.csv"), "time,ms,drv_fps,vr_fps\n2026-12-19 16:55:05,1,90,89\n2026-12-19 17:05:00,2,60,59\n");
            File.WriteAllText(Path.Combine(cut, "events.jsonl"), "{\"t\":\"x\",\"src\":\"detector\",\"kind\":\"freeze_suspect\",\"lvl\":\"warning\"}\n"
                + "{\"t\":\"x\",\"src\":\"process\",\"kind\":\"exit\",\"lvl\":\"error\"}\n");
            File.SetLastWriteTime(Path.Combine(cut, "metrics.csv"), new DateTime(2026, 12, 19, 16, 55, 0));   // a killed logger's files keep their creation date
            bool closed = Session.CloseInterrupted(cutData, cut), again = Session.CloseInterrupted(cutData, cut);
            var cutRow = SessionIndex.Read(Path.Combine(cutData, "sessions.csv")).FirstOrDefault() ?? new Dictionary<string, string>();
            Func<string, string> cv = k => cutRow.ContainsKey(k) ? cutRow[k] : "";
            Check(o, "a session cut by a crash is closed once, with its length, streamer, frame rate, freezes, incidents and crashes",
                  closed && !again && File.ReadAllText(Path.Combine(cut, "session.json")).Contains("\"status\": \"interrupted\"")
                  && cv("id") == "20261219_165500" && cv("duration_min") == "10" && cv("streamer") == "newlink" && cv("fps_mean") == "75" && cv("vr_fps_mean") == "74"
                  && cv("freeze_suspects") == "1" && cv("incidents") == "1" && cv("process_crashes") == "1",
                  string.Join(", ", cutRow.Where(kv => kv.Value.Length > 0).Select(kv => kv.Key + "=" + kv.Value)));
            try { Directory.Delete(cutData, true); } catch { }
        }
    }
}
