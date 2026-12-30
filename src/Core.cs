using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace VRPerformanceLogger
{
    /// <summary>
    /// The recording engine: one tick per second on its own thread. A session starts when vrserver.exe
    /// (SteamVR) appears and ends when it has been gone for a short grace period. What streams to the headset is read
    /// by one StreamerSource (config.ini "streamer"); SteamVR's own frame timing (OpenVrBaseline) is read for all.
    /// </summary>
    internal sealed class Core
    {
        public const string Version = "2.4.0";

        static readonly HashSet<string> KeyProcs = new HashSet<string>
        {
            "vrserver", "vrcompositor", "vrmonitor", "vrchat"
        };
        static readonly string[] KeyExeNames =
        {
            "vrchat.exe", "vrserver.exe", "vrcompositor.exe", "vrmonitor.exe", "vrdashboard.exe", "vrwebhelper.exe"
        };
        // Event log providers of the display drivers: NVIDIA, AMD (current and older), Intel (DCH and legacy).
        static readonly HashSet<string> GpuDriverProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "nvlddmkm", "amdkmdag", "amdwddmg", "atikmdag", "amdkmdap", "igfx", "igfxn", "igfxnd", "igfxCUIService"
        };

        sealed class Pending { public DateTime DueUtc; public Action Run; }
        bool sessionByRuntime;   // the session runs for a game on the streamer's own OpenXR runtime, not for SteamVR

        public readonly Config Cfg;
        public readonly string DataDir;
        public readonly Acc Acc = new Acc();
        public readonly List<LogSource> Sources = new List<LogSource>();
        public readonly string SteamDir;

        readonly Dictionary<string, double> state = new Dictionary<string, double>();
        readonly Dictionary<string, KeyValuePair<DateTime, double>> fresh = new Dictionary<string, KeyValuePair<DateTime, double>>();
        readonly ConcurrentQueue<Action> inbox = new ConcurrentQueue<Action>();
        readonly ConcurrentQueue<string> eventQueue = new ConcurrentQueue<string>();
        readonly ConcurrentQueue<string> hmdRaw = new ConcurrentQueue<string>();
        readonly RateLimiter limiter = new RateLimiter();
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly SystemSampler sys = new SystemSampler();
        readonly NetSampler net = new NetSampler();
        readonly Nvml nvml = new Nvml();
        GpuSampler gpu;
        volatile CpuClock cpuClock;
        readonly MetricsAggregator agg = new MetricsAggregator();
        readonly StreamerSource[] streamers = StreamerRegistry.All();
        volatile StreamerSource streamer;
        readonly OpenVrBaseline openvr = new OpenVrBaseline();
        DateTime lastStreamerCheckUtc = DateTime.MinValue, vrSinceUtc = DateTime.MinValue;
        List<ProcInfo> lastSnap;
        string encoderConfig;   // last encoder settings reported by the streamer (an event when they change)
        readonly Pinger pinger;
        readonly ProcessWatcher procs;
        readonly SettingsWatcher settings;
        readonly EventWatchers evw;
        readonly DumpWatcher dumps;
        readonly AdbCollector adb;
        readonly Queue<string> eventRing = new Queue<string>();
        readonly Queue<string> metricRing = new Queue<string>();
        readonly List<Pending> pending = new List<Pending>();
        readonly Dictionary<string, DateTime> lastIncident = new Dictionary<string, DateTime>();
        /// <summary>The last 10 seconds of the values the freeze detector compares against (UsualThenAdd).</summary>
        readonly Dictionary<string, Queue<double>> usual = new Dictionary<string, Queue<double>>();
        DateTime lastGpuFreezeUtc = DateTime.MinValue, lastFreezeUtc = DateTime.MinValue;
        DateTime lastShownUtc = DateTime.MinValue, lastPingUtc = DateTime.MinValue;   // last picture shown by SteamVR, last ping answered
        /// <summary>States already alerted (GPU hot, RAM low, VRAM full), until they end.</summary>
        readonly HashSet<string> lasting = new HashSet<string>();
        /// <summary>When each of them was told last in this session.</summary>
        readonly Dictionary<string, DateTime> lastingTold = new Dictionary<string, DateTime>();
        /// <summary>The last error of the display driver in Windows' event log.</summary>
        DateTime driverFaultUtc = DateTime.MinValue;
        /// <summary>The steps of a tick: the slowest one is named when the recording was held up (LateTick).</summary>
        readonly Stopwatch stepWatch = new Stopwatch();
        string slowStep = "";
        double slowStepMs;
        /// <summary>The last 3 minutes, one entry per streaming second: 0 the GPU is free, 1 a limit holds it, 2 and it is too slow (HeldLong).</summary>
        readonly Queue<int> gpuHeld = new Queue<int>();
        /// <summary>The same for the processor: 2 = the game's busiest thread is too slow, 0 = it is not.</summary>
        readonly Queue<int> cpuHeld = new Queue<int>();
        /// <summary>The same for the processor's speed: 1 = 20 % or more under its usual one, 2 = and pictures are lost.</summary>
        readonly Queue<int> cpuLow = new Queue<int>();
        /// <summary>The processor's speed in the last 3 minutes, and the best 3 minutes of this PC (MHz, kept in state.ini).</summary>
        readonly Queue<double> cpuSpeed = new Queue<double>();
        double usualMhz = double.NaN;
        readonly object tickLock = new object();

        Session session;
        Thread thread;
        volatile bool stopping;
        EventWaitHandle stopSignal;
        DateTime lastTickUtc = DateTime.MinValue, vrGoneSinceUtc = DateTime.MinValue, lastHeadsetUtc = DateTime.MinValue;
        /// <summary>When the running programs were listed last, the settings files looked at, and SteamVR's server seen in that list.</summary>
        DateTime lastSnapUtc = DateTime.MinValue, lastSettingsUtc = DateTime.MinValue;
        bool vrRunning;
        double silentPings;
        readonly ManualResetEvent wake = new ManualResetEvent(false);
        DateTime lastProcListUtc = DateTime.MinValue, lastRetentionUtc = DateTime.MinValue;
        long ticks;
        bool firstTick = true;
        DateTime noSessionBeforeUtc = DateTime.MinValue;
        volatile IPAddress headsetIp;

        public volatile string CurrentSessionDir;
        public volatile bool StopRequested;
        public DateTime LastIncidentLocal = DateTime.MinValue;
        /// <summary>The last second's values while recording (never changed once published; the window's tiles), else null.</summary>
        public volatile Dictionary<string, double> LastRow;
        /// <summary>The last freeze alert of this run: when, and its message (cause first).</summary>
        public volatile string LastFreezeText;
        public DateTime LastFreezeLocal = DateTime.MinValue;
        /// <summary>The last "GPU held back" or "limited by the processor" alert of this run: its title's key, its message and when.</summary>
        public volatile string PcAlertText;
        public volatile string PcAlertKey;
        public DateTime PcAlertLocal = DateTime.MinValue;

        public Core(Config cfg)
        {
            Cfg = cfg;
            DataDir = cfg.DataDir;
            SteamDir = FindSteam();
            pinger = new Pinger(cfg.PingHz);
            procs = new ProcessWatcher(this, cfg.Watch);
            settings = new SettingsWatcher(this);
            evw = new EventWatchers(this);
            // Every streamer's crash folder is watched: "auto" may pick any of them, and the window can change the setting.
            dumps = new DumpWatcher(this, streamers.SelectMany(x => x.CrashFolders));
            if (cfg.Adb != "off") adb = new AdbCollector(this, cfg.AdbPath, cfg.AdbWifi);

            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Sources.Add(new LogSource("vrserver", Path.Combine(SteamDir, @"logs\vrserver.txt"), Parsers.SteamVr) { KeepRaw = Parsers.SteamRaw });
            Sources.Add(new LogSource("vrcompositor", Path.Combine(SteamDir, @"logs\vrcompositor.txt"), Parsers.SteamVr));
            Sources.Add(new LogSource("vrchat", Path.Combine(profile, @"AppData\LocalLow\VRChat\VRChat"), "output_log_*.txt", Parsers.VrChat)
            {
                KeepRaw = Parsers.VrChatRaw
            });
        }

        public static string FindSteam()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    string p = k != null ? k.GetValue("SteamPath") as string : null;
                    if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) return Path.GetFullPath(p.Replace('/', '\\'));
                }
            }
            catch { }
            return @"C:\Program Files (x86)\Steam";
        }

        public IPAddress HeadsetIp { get { return headsetIp; } }
        public StreamerSource Streamer { get { return streamer; } }
        public SettingsWatcher Settings { get { return settings; } }
        public OpenVrBaseline OpenVr { get { return openvr; } }
        /// <summary>The session being recorded, or null (read by the window).</summary>
        public Session CurrentSession { get { return session; } }
        /// <summary>Seconds per metrics row in use (config, window or NewLink).</summary>
        public int SampleSecNow { get { return agg.SampleSec; } }

        /// <summary>The window changed the streamer setting: applies now, on the core thread.</summary>
        public void SetStreamerSetting(string id)
        {
            Post(() =>
            {
                Cfg.Streamer = id;
                lastStreamerCheckUtc = DateTime.MinValue;
                if (id != "auto") SelectStreamer(StreamerRegistry.Choose(id, streamers, null, null), "window");
                else Log.Info("streamer setting: auto");
            });
        }

        /// <summary>The window changed the row interval: applies now, without cutting the session.</summary>
        public void SetSampleSecSetting(int sec)
        {
            Post(() => { Cfg.SampleSec = sec; SetSampleSec(sec, "window"); });
        }

        /// <summary>The window changed what is collected: applies now, without cutting the session.</summary>
        public void SetCollectSetting(string mode, string[] items)
        {
            Post(() =>
            {
                Cfg.Collect = mode;
                Cfg.CollectItems = items;
                ChangeCollect();
            });
        }

        void ChangeCollect()
        {
            UseCollect();
            Emit("logger", "collect", "info", "collected data: " + Cfg.Collect, null, 10, null, "mode", Cfg.Collect, "not_collected", NotCollected());
            if (session == null) return;
            foreach (var src in Sources) src.Raw = RawFor(session, src.Id);
            RefreshStatic(session);
        }

        DateTime userFileStamp;
        string collectInUse;

        /// <summary>user.ini changed, by the window or by another program: its mode applies now. Only the file's date is looked at otherwise.</summary>
        void CheckUserFile()
        {
            DateTime stamp = File.GetLastWriteTimeUtc(Cfg.UserFile);
            if (stamp == userFileStamp) return;
            try { Cfg.LoadCollect(); }
            catch (IOException) { return; }   // being written: read at the next tick
            userFileStamp = stamp;
            if (Cfg.CollectKey != collectInUse) ChangeCollect();
        }

        void UseCollect()
        {
            collectInUse = Cfg.CollectKey;
            Measures.Use(Measures.Of(Cfg.Collect, Cfg.CollectItems));
            Log.Info("collected data: " + Cfg.Collect);
        }

        static string[] NotCollected() { return Measures.Items.Where(i => !Measures.On(i.Id)).Select(i => i.Id).ToArray(); }

        /// <summary>The copy of a log's lines, null when the user does not want them.</summary>
        static StreamWriter RawFor(Session s, string id) { return Measures.On("logs") ? s.RawWriter(id) : null; }

        // ------------------------------------------------------------------ streamer source

        /// <summary>Makes another streamer source the active one: its logs, settings files and process roles.</summary>
        public void SelectStreamer(StreamerSource next, string why)
        {
            var old = streamer;
            if (next == null || next == old) return;
            if (old != null)
            {
                try { old.Detach(); } catch (Exception ex) { Log.Error("streamer detach failed: " + old.Id, ex); }
                foreach (var l in old.Logs) { Sources.Remove(l); l.Raw = null; }
                foreach (var f in old.SettingsFiles) settings.Remove(f.Key);
            }
            streamer = next;
            // What the old streamer reported (battery, encoder settings...) must not fill the new one's rows.
            if (old != null) lock (state) foreach (var k in state.Keys.Where(k => !k.StartsWith("vrc_", StringComparison.Ordinal)).ToList()) state.Remove(k);
            try { next.Attach(this); } catch (Exception ex) { Log.Error("streamer attach failed: " + next.Id, ex); }
            foreach (var f in next.SettingsFiles) settings.Add(f.Key, f.Value);
            settings.Check();
            foreach (var l in next.Logs)
            {
                l.SkipToEnd();   // what it wrote while not followed is not "now"
                Sources.Add(l);
                if (session != null) l.Raw = RawFor(session, l.Id);
            }
            sys.StreamerExe = next.PcExe;
            sys.EncoderExes = next.EncoderExes;
            encoderConfig = null;
            Log.Info("streamer: " + next.Name + " (" + why + ")");
            if (old == null && next.Id == "none" && Cfg.Streamer == "auto") return;   // nothing to tell before anything streams
            Emit("logger", "streamer", "info", "streamer: " + next.Name + " (" + why + ")", null, 10, null, "streamer", next.Id, "was", old != null ? old.Id : null);
            if (session != null)
            {
                session.StreamerId = next.Id;
                foreach (var f in next.SettingsFiles)
                    session.WriteSnapshot(f.Key + "_settings.json", settings.RawText(f.Key));
                if (old != null) next.OnSessionStart(true);
                RefreshStatic(session);
            }
        }

        void ChooseStreamer(List<ProcInfo> snap, DateTime utc, bool vr)
        {
            // SteamVR just closed: what still runs in the background did not stream this session.
            if (Cfg.Streamer == "auto" && streamer != null && session != null && !vr) return;
            if (streamer != null && (utc - lastStreamerCheckUtc).TotalSeconds < 5) return;
            lastStreamerCheckUtc = utc;
            var next = StreamerRegistry.Choose(Cfg.Streamer, streamers, snap, openvr.Connected ? openvr.HmdSystem : null);
            if (next == streamer) return;
            // While SteamVR runs, "auto" does not fall back to none just because the streamer's process blinked.
            if (Cfg.Streamer == "auto" && next.Id == "none" && streamer != null && session != null) return;
            SelectStreamer(next, Cfg.Streamer == "auto" ? "detected" : "config.ini");
        }

        /// <summary>A row interval set by a streamer (NewLink's settings.ini); applies without a restart.</summary>
        public void SetSampleSec(int sec, string by)
        {
            if (sec == agg.SampleSec) return;
            int was = agg.SampleSec;
            if (session != null) WriteAggregated(session, agg.Flush());
            agg.SampleSec = sec;
            Log.Info("metrics rows every " + agg.SampleSec + " s (was " + was + ", set by " + by + ")");
            Emit("logger", "sample_interval", "info", "metrics rows every " + agg.SampleSec + " s", null, 10, null, "sample_sec", agg.SampleSec, "by", by);
        }

        void RefreshStatic(Session s)
        {
            if (s == null) return;
            try
            {
                s.StaticJson = CollectStatic(s.MidSession);
                s.WriteSessionJson(null, null);
            }
            catch (Exception ex) { Log.ErrorOnce("static", "session.json refresh failed", ex); }
        }

        // ------------------------------------------------------------------ lifecycle

        public void Start()
        {
            Parsers.C = this;
            Log.Info("VR Performance Logger " + Version + " starting, data in " + DataDir + ", Steam in " + SteamDir);
            try { stopSignal = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\VRPerformanceLogger.Stop"); }
            catch (Exception ex) { Log.Error("stop signal unavailable", ex); }
            Log.Info(nvml.Init() ? "NVML: " + nvml.Name + ", driver " + nvml.Driver : "NVML not available (no NVIDIA GPU or driver)");
            try { gpu = new GpuSampler(); Log.Info("GPUs: " + gpu.Describe()); }
            catch (Exception ex) { Log.Error("GPU detection failed", ex); }
            // Windows' performance counters take 1 to 4 s to open: nothing waits for them.
            if (gpu != null && !nvml.Ok) gpu.LoadCounters();
            ThreadPool.QueueUserWorkItem(x => { try { cpuClock = new CpuClock(); } catch (Exception ex) { Log.Error("CPU clock counter failed", ex); } });
            agg.SampleSec = Cfg.SampleSec;
            Log.Info("metrics rows every " + agg.SampleSec + " s");
            UseCollect();
            IPAddress ip;
            if (Cfg.HeadsetIp != "auto" && IPAddress.TryParse(Cfg.HeadsetIp, out ip)) headsetIp = ip;
            else headsetIp = LoadHeadsetIp();
            pinger.Target = headsetIp;
            pinger.Start();
            if (Cfg.Streamer != "auto") SelectStreamer(StreamerRegistry.Choose(Cfg.Streamer, streamers, null, null), "config.ini");
            evw.Start();
            dumps.Start();
            if (adb != null) adb.Start();
            thread = new Thread(Loop) { IsBackground = true, Name = "core" };
            thread.Start();
        }

        public void Stop(string reason, bool quick)
        {
            if (stopping) return;
            stopping = true;
            wake.Set();
            try { if (thread != null) thread.Join(5000); } catch { }
            pinger.Stop();
            if (adb != null) adb.Stop();
            evw.Dispose();
            dumps.Dispose();
            // A tick stuck in SteamVR or a driver must not keep the program from quitting: the next start closes the session.
            if (Monitor.TryEnter(tickLock, 5000))
            {
                try
                {
                    if (session != null) EndSession(DateTime.Now, reason, quick);
                    FlushEvents();
                    if (streamer != null) { try { streamer.Detach(); } catch { } }
                    openvr.Dispose();
                }
                finally { Monitor.Exit(tickLock); }
            }
            else Log.Warn("the recording loop does not answer: the session is left as it is");
            Log.Info("stopped (" + reason + ")");
        }

        void Loop()
        {
            var sw = Stopwatch.StartNew();
            long next = 0;
            while (!stopping)
            {
                try { Tick(); }
                catch (Exception ex) { Log.ErrorOnce("tick", "tick failed", ex); }
                next += session != null ? 1000 : 5000;   // nothing to measure outside a session: only wait for SteamVR
                long wait = next - sw.ElapsedMilliseconds;
                if (wait <= 0) next = sw.ElapsedMilliseconds;
                else if (stopSignal != null && !StopRequested) WaitHandle.WaitAny(new WaitHandle[] { wake, stopSignal }, (int)wait);
                else wake.WaitOne((int)wait);
            }
        }

        // ------------------------------------------------------------------ the tick: every second in a session, else every 5
        // Only what shows a short freeze and costs little is read every second: SteamVR's frame timings (it keeps 1.4 s of them), the
        // GPU, the network and the streamer's live values. The list of programs (half of the tick's cost) and the logs, whose
        // lines carry their time, are read every 5 seconds.

        void Tick()
        {
            lock (tickLock)
            {
                if (stopping) return;
                if (stopSignal != null && stopSignal.WaitOne(0)) StopRequested = true;   // first: a failing write below must not hide it
                DateTime now = DateTime.Now, utc = DateTime.UtcNow;
                double dt = lastTickUtc == DateTime.MinValue ? 1.0 : (utc - lastTickUtc).TotalSeconds;
                lastTickUtc = utc;
                ticks++;
                if (dt >= 3 && session != null)
                    Emit("logger", "late_tick", "warning", "recording held up for " + Fmt.Num(Math.Round(dt, 1)) + " s; slowest step: " + slowStep + " (" + Fmt.Num(Math.Round(slowStepMs)) + " ms)",
                         null, 60, null, "seconds", Math.Round(dt, 1), "step", slowStep, "step_ms", Math.Round(slowStepMs));
                slowStep = ""; slowStepMs = 0;
                stepWatch.Restart();

                Action a;
                while (inbox.TryDequeue(out a))
                {
                    try { a(); } catch (Exception ex) { Log.ErrorOnce("inbox", "posted action failed", ex); }
                }

                try { CheckUserFile(); } catch (Exception ex) { Log.ErrorOnce("user.ini", "user.ini not read", ex); }

                List<ProcInfo> snap = null;
                bool slow = session == null || (utc - lastSnapUtc).TotalSeconds >= (Measures.Programs ? 4.5 : 9.5);   // 5 or 10 s, ticks are a few ms late
                if (slow)
                {
                    lastSnapUtc = utc;
                    try { snap = ProcessSnapshot.Take(); }
                    catch (Exception ex) { Log.ErrorOnce("snap", "process snapshot failed", ex); }
                }
                if (snap != null)
                {
                    procs.Update(snap);
                    vrRunning = snap.Any(p => string.Equals(p.Name, "vrserver.exe", StringComparison.OrdinalIgnoreCase));
                    lastSnap = snap;
                }
                bool vr = vrRunning;
                Step("processes");

                // SteamVR's frame timing: connect once SteamVR has had a few seconds to start (never starts it).
                if (vr)
                {
                    if (vrSinceUtc == DateTime.MinValue) vrSinceUtc = utc;
                    if (Cfg.OpenVr != "off" && !openvr.Connected && (utc - vrSinceUtc).TotalSeconds >= 5 && openvr.Connect(SteamDir))
                    {
                        Emit("openvr", "connected", "info", "SteamVR frame timing connected; headset driver " + (openvr.HmdSystem ?? "?") + ", "
                             + (openvr.HmdMaker ?? "?") + " " + (openvr.HmdModel ?? "?"), null, 10, null,
                             "hmd_system", openvr.HmdSystem, "hmd_model", openvr.HmdModel, "hmd_maker", openvr.HmdMaker, "display_hz", openvr.DisplayHz);
                        lastStreamerCheckUtc = DateTime.MinValue;   // the headset's driver may tell the streamer now
                        RefreshStatic(session);
                    }
                }
                else
                {
                    vrSinceUtc = DateTime.MinValue;
                    openvr.Disconnect();
                }
                ChooseStreamer(lastSnap, utc, vr);
                Step("SteamVR connection");

                // VR without SteamVR: a game on the streamer's own OpenXR runtime (NewLink's Library) is recorded too.
                bool xr = false;
                try { xr = !vr && streamer != null && streamer.HoldsSession(utc); }
                catch (Exception ex) { Log.ErrorOnce("streamer.holds", "streamer session check failed", ex); }
                if (vr || xr)
                {
                    vrGoneSinceUtc = DateTime.MinValue;
                    sessionByRuntime = xr;
                    if (session == null && utc >= noSessionBeforeUtc) StartSession(now, firstTick, lastSnap);
                }
                else if (session != null)
                {
                    if (vrGoneSinceUtc == DateTime.MinValue) vrGoneSinceUtc = utc;
                    else if ((utc - vrGoneSinceUtc).TotalSeconds >= Cfg.SessionEndGraceSec)
                        EndSession(now, sessionByRuntime ? "OpenXR game closed" : "SteamVR closed", false);
                }
                firstTick = false;
                // NewLink reports what adb would tell, and starting adb.exe cost more than all the rest: only on request with it.
                if (adb != null) adb.Active = session != null && Measures.Headset && streamer != null && (Cfg.Adb == "on" || streamer.Id != "newlink");
                Step("session start or end");

                try { streamer.Tick(utc); } catch (Exception ex) { Log.ErrorOnce("streamer.tick", "streamer tick failed", ex); }
                if ((utc - lastHeadsetUtc).TotalSeconds >= 10) { lastHeadsetUtc = utc; UpdateHeadset(); }

                foreach (var s in Sources)
                {
                    if (!slow && !streamer.Logs.Contains(s)) continue;   // a streamer's log holds its frame rate or encode time
                    try { s.Poll(); } catch (Exception ex) { Log.ErrorOnce("poll:" + s.Id, "log poll failed: " + s.Id, ex); }
                }
                string hl;
                try { while (hmdRaw.TryDequeue(out hl)) if (session != null && Measures.On("logs")) session.RawWriter("hmd").WriteLine(hl); }
                catch (Exception ex) { Log.ErrorOnce("hmdraw", "headset log write failed", ex); while (hmdRaw.TryDequeue(out hl)) { } }
                Step("logs");

                if ((utc - lastSettingsUtc).TotalSeconds >= 9.5) { lastSettingsUtc = utc; settings.Check(); }

                var row = new Dictionary<string, double>();
                Acc.DrainInto(row);   // always drained, so counters do not pile up between sessions
                if (session != null)
                {
                    try { Record(row, snap, now, utc, dt); }
                    catch (Exception ex) { Log.ErrorOnce("record", "recording this second failed", ex); }
                }
                else
                {
                    sys.Sample(snap, dt, new Dictionary<string, double>(), null);   // keeps CPU deltas warm
                    pinger.Drain(new Dictionary<string, double>());
                }

                FlushEvents();
                RunPending(utc);
                if (session != null && ticks % 5 == 0) session.Flush();
                Step("incidents and files");
                // Not while recording: it reads every session's folder, seconds during which nothing would be recorded.
                if (session == null && (utc - lastRetentionUtc).TotalHours >= 24)   // and after each session
                {
                    lastRetentionUtc = utc;
                    try { Retention.Run(DataDir, Cfg.RetentionDays, Cfg.MaxTotalMB); }
                    catch (Exception ex) { Log.ErrorOnce("retention", "retention failed", ex); }
                }
            }
        }

        /// <summary>Ends a step of the tick: the longest one is kept for LateTick's event.</summary>
        void Step(string name)
        {
            double ms = stepWatch.Elapsed.TotalMilliseconds;
            stepWatch.Restart();
            if (ms > slowStepMs) { slowStepMs = ms; slowStep = name; }
        }

        /// <summary>The whole seconds that a sample covers: more than one after a late tick, but not a PC that slept.</summary>
        internal static int Span(double dt) { return dt >= 1.5 && dt < 60 ? (int)Math.Round(dt) : 1; }

        /// <summary>One second of a session: every sampler into the row, then metrics.csv, the statistics and the detectors.</summary>
        void Record(Dictionary<string, double> row, List<ProcInfo> snap, DateTime now, DateTime utc, double dt)
        {
            Step("settings");
            bool ofGpu = Measures.AnyOf("gpu"), programsGpu = Measures.ProgramsGpu;
            var gpuByPid = snap != null && programsGpu ? nvml.ProcessUtil() : new Dictionary<int, double[]>();   // since the last call; only used with the programs
            Step("NVML processes");
            if (gpu != null && (ofGpu || programsGpu)) gpu.Sample(row, gpuByPid, nvml.NoLoad);   // before NVML, which overwrites what it measures too; fills gpuByPid off NVIDIA
            Step("Windows GPU data");
            if (cpuClock != null && Measures.On("cpu_mhz")) cpuClock.Sample(row);
            sys.Sample(Measures.Programs ? snap : null, dt, row, gpuByPid);
            if (Measures.On("other_cpu") && sys.OtherEncoders.Length > 0)
                Emit("detector", "encoder_shared", "warning", "other programs use the GPU video encoder: " + string.Join(", ", sys.OtherEncoders),
                     null, 1, null, "processes", sys.OtherEncoders);
            Step("CPU and memory");
            if (ofGpu) nvml.Sample(row);
            Step("NVML");
            if (Measures.On("net_tx_mbps")) net.Sample(row, dt);
            pinger.Drain(row);
            lock (state) foreach (var kv in state) if (!row.ContainsKey(kv.Key)) row[kv.Key] = kv.Value;
            lock (fresh) foreach (var kv in fresh) if ((utc - kv.Value.Key).TotalSeconds < 70 && !row.ContainsKey(kv.Key)) row[kv.Key] = kv.Value.Value;
            try { streamer.Fill(row, utc); } catch (Exception ex) { Log.ErrorOnce("streamer.fill", "streamer values failed", ex); }
            Step("network and streamer");
            if (!openvr.Fill(row))
            {
                Emit("openvr", "quit", "info", "SteamVR asked its applications to quit: frame timing closed", null, 10, null);
                vrSinceUtc = utc.AddSeconds(60);   // no reconnecting to a SteamVR that is shutting down (reset once vrserver is gone)
            }
            Step("SteamVR frame timing");
            EncoderConfigEvent(row);
            // The streamer tells whether pictures go to the headset; without that, frames SteamVR's compositor shows.
            bool? said = null;
            try { said = streamer.IsStreaming(row); } catch (Exception ex) { Log.ErrorOnce("streamer.streaming", "streamer state failed", ex); }
            // A picture that stands still for a few seconds is a freeze, not the end of the stream (unless the headset was taken off).
            double shownByCompositor;
            bool timed = row.TryGetValue("vr_fps", out shownByCompositor);
            if (shownByCompositor > 0) lastShownUtc = utc;
            row["streaming"] = (said ?? (timed && !openvr.Standby && (utc - lastShownUtc).TotalSeconds <= 10)) ? 1 : 0;
            pinger.Enabled = row["streaming"] == 1 && Measures.On("ping_avg");
            foreach (string c in Measures.Off) row.Remove(c);   // the alerts only see what the user wants collected
            row["span_s"] = Span(dt);
            string line = Columns.Line(now, row);
            session.Observe(row);
            Ring(metricRing, line, 180);   // incidents keep the 1 s detail whatever sample_sec is
            WriteAggregated(session, agg.Add(now, row));
            Detect(row);
            LastRow = row;
            if (snap == null) return;
            var game = snap.FirstOrDefault(p => p.Pid != 0 && p.Pid == openvr.ScenePid)
                       ?? snap.FirstOrDefault(p => string.Equals(p.Name, "VRChat.exe", StringComparison.OrdinalIgnoreCase));
            ProcessSnapshot.WatchPid = game != null && Measures.On("game_thread") ? game.Pid : 0;   // its threads are read from the next list on
            if (Measures.On("programs") && (utc - lastProcListUtc).TotalMinutes >= 15)
            {
                lastProcListUtc = utc;
                session.WriteSnapshot("processes_" + now.ToString("HHmmss", Fmt.Inv) + ".txt", ProcessList(snap));
            }
        }

        /// <summary>Writes a combined row, time-stamped at the middle of the seconds it covers.</summary>
        void WriteAggregated(Session s, Dictionary<string, double> row)
        {
            if (s == null || row == null) return;
            double span;
            row.TryGetValue("span_s", out span);
            s.WriteMetricsLine(Columns.Line(agg.LastStart.AddSeconds(Math.Max(0, span - 1) / 2.0), row));
        }

        // ------------------------------------------------------------------ sessions

        void StartSession(DateTime now, bool mid, List<ProcInfo> snap)
        {
            Session s = null;
            try
            {
                s = new Session(DataDir, now, mid) { StreamerId = streamer != null ? streamer.Id : "" };
                agg.Reset();
                settings.Check();
                s.SteamAtStart = settings.Current("steamvr");
                s.WriteSnapshot("steamvr.vrsettings", settings.RawText("steamvr"));
                if (streamer != null)
                    foreach (var f in streamer.SettingsFiles) s.WriteSnapshot(f.Key + "_settings.json", settings.RawText(f.Key));
                if (Measures.On("programs")) s.WriteSnapshot("processes_start.txt", ProcessList(snap));
                UpdateHeadset();
                s.StaticJson = CollectStatic(mid);
                s.WriteSessionJson(null, null);
                // The players already met first, so that the raw copy leaves their names out.
                string vrcText = null;
                var vrc = Sources.FirstOrDefault(x => x.Id == "vrchat");
                try { if (vrc != null) vrcText = vrc.ReadTail(16 << 20); }
                catch (Exception ex) { Log.ErrorOnce("vrcreplay", "VRChat log replay failed", ex); }
                Parsers.LearnPlayers(vrcText);
                foreach (var src in Sources)
                {
                    var w = RawFor(s, src.Id);
                    if (w == null) { src.Raw = null; continue; }
                    string ctx = null;
                    try { ctx = src.ReadTailFiltered(256 * 1024); } catch { }
                    if (!string.IsNullOrEmpty(ctx))
                    {
                        w.WriteLine("#### context: up to 256 KB written before the recording started ####");
                        w.Write(ctx);
                        w.WriteLine("#### recording starts " + Fmt.Ts(now) + " ####");
                    }
                    src.Raw = w;
                }
                session = s;
                CurrentSessionDir = s.Dir;
                if (snap != null && snap.Any(p => string.Equals(p.Name, "VRChat.exe", StringComparison.OrdinalIgnoreCase))) Parsers.ReplayVrChat(vrcText);
                try { if (streamer != null) streamer.OnSessionStart(mid); }
                catch (Exception ex) { Log.ErrorOnce("streamer.start", "streamer session start failed", ex); }
                RefreshStatic(s);   // with the settings the streamer just read
                net.Reset();
                usual.Clear();
                lasting.Clear();
                lastingTold.Clear();
                gpuHeld.Clear();
                cpuHeld.Clear();
                cpuLow.Clear();
                cpuSpeed.Clear();
                encoderConfig = null;   // every session tells its encoder settings
                Emit("logger", "session_start", "info", sessionByRuntime ? (mid ? "recording started while an OpenXR game was already running" : "OpenXR game started, recording")
                     : mid ? "recording started while SteamVR was already running" : "SteamVR started, recording",
                     null, 60, null, "dir", s.Dir, "logger_version", Version);
                Log.Info("session started: " + s.Dir);
            }
            catch (Exception ex)
            {
                Log.Error("session start failed", ex);
                foreach (var src in Sources) src.Raw = null;
                session = null;
                LastRow = null;
                CurrentSessionDir = null;
                if (s != null) s.Abandon();
                noSessionBeforeUtc = DateTime.UtcNow.AddSeconds(30);   // a full disk: not one empty session folder per second
            }
        }

        void EndSession(DateTime now, string reason, bool quick)
        {
            var s = session;
            if (s == null) return;
            Emit("logger", "session_end", "info", "recording stopped: " + reason, null, 60, null, "duration_min", Math.Round((now - s.Start).TotalMinutes, 1));
            FlushEvents();
            foreach (var src in Sources) src.Raw = null;
            pinger.Enabled = false;
            lastRetentionUtc = DateTime.MinValue;
            WriteAggregated(s, agg.Flush());
            if (streamer != null)
            {
                s.StreamerId = streamer.Id;
                try { streamer.IndexCells(s.SteamAtStart, s.StreamerCells); } catch (Exception ex) { Log.ErrorOnce("streamer.index", "streamer settings failed", ex); }
            }
            try { s.StaticJson = CollectStatic(s.MidSession); } catch { }
            metricRing.Clear();   // an incident between sessions must not show this session's seconds
            session = null;
            LastRow = null;
            CurrentSessionDir = null;
            try { s.Close(now, reason, DataDir, quick); }
            catch (Exception ex) { Log.Error("session close failed", ex); }
            Log.Info("session ended (" + reason + "): " + s.Dir);
        }

        // ------------------------------------------------------------------ events

        public void Emit(string src, string kind, string level, string msg, string loc, int perMinute, string logTs, params object[] extra)
        {
            int suppressed;
            if (!limiter.Allow(src + "|" + kind, perMinute, clock.ElapsedMilliseconds, out suppressed)) return;
            var kv = new List<object>(20) { "t", Fmt.Ts(DateTime.Now), "src", src, "kind", kind, "lvl", level, "msg", Fmt.Trunc(msg, 2000), "loc", loc, "lt", logTs };
            if (suppressed > 0) { kv.Add("suppressed"); kv.Add(suppressed); }
            if (extra != null) kv.AddRange(extra);
            eventQueue.Enqueue(Json.Obj(kv.ToArray()));
        }

        void FlushEvents()
        {
            List<string> background = null;
            string e;
            while (eventQueue.TryDequeue(out e))
            {
                Ring(eventRing, e, 200);
                if (session != null) { try { session.WriteEvent(e); } catch (Exception ex) { Log.ErrorOnce("events", "events.jsonl write failed", ex); } }
                else (background ?? (background = new List<string>())).Add(e);
            }
            if (background == null) return;
            try
            {
                string dir = Path.Combine(DataDir, "background");
                Directory.CreateDirectory(dir);
                File.AppendAllLines(Path.Combine(dir, "events_" + DateTime.Now.ToString("yyyyMMdd", Fmt.Inv) + ".jsonl"), background, new UTF8Encoding(false));
            }
            catch (Exception ex) { Log.ErrorOnce("bg", "background events write failed", ex); }
        }

        static void Ring(Queue<string> q, string item, int max)
        {
            q.Enqueue(item);
            while (q.Count > max) q.Dequeue();
        }

        public void Post(Action a) { inbox.Enqueue(a); }

        public void After(double seconds, Action a) { pending.Add(new Pending { DueUtc = DateTime.UtcNow.AddSeconds(seconds), Run = a }); }

        internal void RunPending(DateTime utc)
        {
            if (pending.Count == 0) return;
            var due = pending.Where(p => p.DueUtc <= utc).ToList();
            foreach (var p in due)
            {
                pending.Remove(p);
                try { p.Run(); } catch (Exception ex) { Log.ErrorOnce("pending", "delayed action failed", ex); }
            }
        }

        // ------------------------------------------------------------------ state shared with parsers

        public void SetState(string k, double v) { lock (state) state[k] = v; }

        public double GetState(string k, double def)
        {
            lock (state) { double v; return state.TryGetValue(k, out v) ? v : def; }
        }

        public void SetFresh(string k, double v)
        {
            if (double.IsNaN(v)) return;
            lock (fresh) fresh[k] = new KeyValuePair<DateTime, double>(DateTime.UtcNow, v);
        }

        public string DumpState()
        {
            lock (state) return string.Join(", ", state.Select(kv => kv.Key + "=" + Fmt.Num(kv.Value)));
        }

        public List<string> DrainEventsForTest()
        {
            var l = new List<string>();
            string e;
            while (eventQueue.TryDequeue(out e)) l.Add(e);
            return l;
        }

        public void OnWorld(string world)
        {
            var s = session;
            if (s != null && s.LastWorld != world) { s.Worlds.Add(world); s.LastWorld = world; }
        }

        public void OnHmdLine(string line)
        {
            hmdRaw.Enqueue(line);
            Parsers.HmdLine(line, streamer);
        }

        // ------------------------------------------------------------------ watchers callbacks

        public void OnProcessStart(string name, int pid, bool main, string parentName, int parentPid)
        {
            Emit("process", "start", "info", name + " started", null, 120, null, "name", name, "pid", pid, "main", main, "parent", parentName, "parent_pid", parentPid);
            if (session != null && streamer != null) streamer.OnProcessStart(name, main);
        }

        public void OnProcessExit(string name, int pid, bool main, long? code, TimeSpan life, DateTime? at = null)
        {
            bool crash = ExitCodes.IsCrash(code);
            Emit("process", "exit", crash ? "error" : "info", name + " exited: " + ExitCodes.Describe(code), null, 120, null,
                 "name", name, "pid", pid, "main", main, "code", ExitCodes.Hex(code), "lifetime_s", Math.Round(life.TotalSeconds));
            if (stopping) return;
            if (crash && session != null) session.Crashes++;
            string key = name.ToLowerInvariant();
            if (key == "vrchat" && main)
            {
                lock (state) state.Remove("vrc_players");
                DateTime exitAt = at ?? DateTime.Now;
                // Its last log lines are read first: VRChat ends with code -1 even when it closes normally, only its quit line
                // tells. A crash, or a close without that line (killed after a freeze): which avatar was loading?
                After(3, () =>
                {
                    if (!crash && Parsers.VrChatQuitSince(exitAt.AddSeconds(-120))) return;
                    Parsers.ReportAvatarSuspects(exitAt, crash ? "crashed: " + ExitCodes.Describe(code) : "closed without quitting");
                    if (!crash && code.HasValue && code.Value != 0) QueueIncident("exit_vrchat", ExitDetail(name, pid, main, code, life), 2);
                });
                if (!crash) return;
            }
            var st = streamer;
            bool streamerProc = st != null && st.KeyProcesses.Contains(key);
            if (!(KeyProcs.Contains(key) || streamerProc) || (!main && !crash)) return;
            string detail = ExitDetail(name, pid, main, code, life);
            if (crash) { QueueIncident("crash_" + Fmt.SafeName(key), detail, 5); return; }
            if (streamerProc && st.OnProcessExit(key, main, code, detail)) return;
            // SteamVR's own processes end with code 1 when SteamVR is closed normally, with -1 when SteamVR kills them.
            if (code.HasValue && code.Value != 0 && !(code.Value == 1 && KeyProcs.Contains(key))) QueueIncident("exit_" + Fmt.SafeName(key), detail, 5);
        }

        static string ExitDetail(string name, int pid, bool main, long? code, TimeSpan life)
        {
            return Json.Obj("process", name, "pid", pid, "main", main, "exit_code", ExitCodes.Hex(code), "meaning", ExitCodes.Describe(code),
                            "lifetime_s", Math.Round(life.TotalSeconds));
        }

        /// <summary>Called on an event-log thread.</summary>
        public void OnWindowsEvent(string log, string provider, int id, string lvl, string msg, DateTime? time)
        {
            Emit("windows", provider + "/" + id, lvl, msg, log, 10, time.HasValue ? Fmt.Ts(time.Value) : null);
            string lower = msg.ToLowerInvariant();
            string kind = null;
            if (log == "Application" && (id == 1000 || id == 1001 || id == 1002))
            {
                var st = streamer;
                foreach (string n in KeyExeNames.Concat(st != null ? st.KeyProcesses.Select(x => x + ".exe") : new string[0]))
                    if (lower.Contains(n)) { kind = (id == 1002 ? "hang_" : "app_error_") + Fmt.SafeName(n.Replace(".exe", "")); break; }
            }
            else if (GpuDriverProviders.Contains(provider) || (provider == "Display" && id == 4101))
            {
                kind = "gpu_driver_reset";
                if (lvl == "error" || lvl == "critical" || id == 4101) Post(() => driverFaultUtc = DateTime.UtcNow);
            }
            else if (provider.IndexOf("WHEA", StringComparison.OrdinalIgnoreCase) >= 0) kind = "hardware_error";
            else if (provider == "Microsoft-Windows-Kernel-Power" && id == 41) kind = "unexpected_reboot";
            if (kind == null) return;
            string k = kind;
            string detail = Json.Obj("log", log, "provider", provider, "id", id, "message", Fmt.Trunc(msg, 1500));
            Post(() => QueueIncident(k, detail, 3));
        }

        public void OnCrashFile(string path)
        {
            long size = -1;
            try { size = new FileInfo(path).Length; } catch { }
            Emit("crashdump", "new_file", "error", "new crash file: " + path, null, 30, null, "path", path, "size", size);
            if (path.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".mdmp", StringComparison.OrdinalIgnoreCase))
                QueueIncident("crash_dump", Json.Obj("path", path, "size", size), 5);
        }

        public void OnSettingsChanged(string id, List<string> changes, string text)
        {
            Emit("settings", id + "_changed", "info", Fmt.Trunc(string.Join("; ", changes.Take(40)), 1900), null, 30, null, "changes", changes);
            if (session == null) return;
            session.SettingsChanges++;
            session.WriteSnapshot(id == "steamvr" ? "steamvr_" + DateTime.Now.ToString("HHmmss") + ".vrsettings"
                                                  : id + "_settings_" + DateTime.Now.ToString("HHmmss") + ".json", text);
        }

        /// <summary>From the tray menu or the hotkey (UI thread).</summary>
        public void Mark(string source)
        {
            Post(() =>
            {
                Emit("user", "mark", "warning", "issue marked by the user (" + source + ")", null, 600, null);
                QueueIncident("user_mark", Json.Obj("source", source), 3);
            });
        }

        /// <summary>An event when the streamer encodes with other settings (size, frame rate, codec).</summary>
        void EncoderConfigEvent(Dictionary<string, double> row)
        {
            double w, fps, codec, kbps;
            if (!row.TryGetValue("enc_cfg_w", out w) || !row.TryGetValue("enc_cfg_fps", out fps) || !row.TryGetValue("enc_cfg_codec", out codec)) return;
            string cfg = w + "/" + fps + "/" + codec;
            if (cfg == encoderConfig) return;
            encoderConfig = cfg;
            usual.Clear();   // another rate on purpose (90 to 45 with space warp) is no freeze
            row.TryGetValue("enc_cfg_kbps", out kbps);
            Emit(streamer != null ? streamer.Id : "streamer", "encoder_config", "info", "eye stream encoder: " + (codec == 2 ? "HEVC" : codec == 1 ? "H.264" : codec == 3 ? "AV1" : "codec " + codec)
                 + " " + w + "x" + w + ", " + fps + " fps, " + Fmt.Num(kbps) + " kb/s per eye", null, 30, null,
                 "width", w, "fps", fps, "codec", codec, "kbps_per_eye", kbps);
        }

        // ------------------------------------------------------------------ detectors and incidents

        /// <summary>Median of the last 10 seconds of k (NaN until 6 are known), then adds this second's value.</summary>
        double UsualThenAdd(string k, double v)
        {
            Queue<double> q;
            if (!usual.TryGetValue(k, out q)) usual[k] = q = new Queue<double>();
            double med = q.Count >= 6 ? Stats.Median(q) : double.NaN;
            if (!double.IsNaN(v)) { q.Enqueue(v); while (q.Count > 10) q.Dequeue(); }
            return med;
        }

        /// <summary>A freeze second within 5 s of the previous one belongs to the same freeze: one alert per freeze (ticks are a few ms late).</summary>
        internal static bool SameFreeze(DateTime lastUtc, DateTime nowUtc) { return (nowUtc - lastUtc).TotalSeconds < 5.5; }

        void Detect(Dictionary<string, double> row)
        {
            // The lowest of the streamer's frame rate and the one SteamVR's compositor shows (any streamer).
            double fps = Get(row, "drv_fps"), shown = Get(row, "vr_fps");
            if (double.IsNaN(fps) || shown < fps) fps = shown;
            double tx = Get(row, "net_tx_mbps"), loss = Get(row, "ping_loss"), pmax = Get(row, "ping_max"), gap = Get(row, "pose_gap_ms");
            double appGpu = Get(row, "vr_app_gpu_ms"), appGpuMax = Get(row, "vr_app_gpu_ms_max"), gpuUtil = Get(row, "gpu_util"), enc = Get(row, "enc_avg100_ms");
            // The game's own rate: with its menu open, SteamVR counts 90 pictures a second for a game that draws 50.
            double frameMs = Get(row, "vr_frame_ms"), gameFps = frameMs > 0 && 1000 / frameMs < fps ? 1000 / frameMs : fps;
            double skipNet = Get(row, "enc_skip_net"), queue = Get(row, "net_queue_ms");
            // A headset that never answers pings (blocked, or another address) proves nothing by not answering.
            if (pmax >= 0) lastPingUtc = DateTime.UtcNow;
            else if ((DateTime.UtcNow - lastPingUtc).TotalSeconds > 10) loss = 0;
            // Silence adds up over the seconds: at one ping per second, two lost in a row are a headset that does not answer.
            silentPings = pmax >= 0 || !(loss > 0) ? 0 : silentPings + loss;
            // What is usual starts with the stream: SteamVR alone runs at another rate, and a stream's first second is not whole.
            if (Get(row, "streaming") != 1) usual.Clear();
            double fpsUsual = UsualThenAdd("fps", fps), txUsual = UsualThenAdd("tx", tx), appGpuUsual = UsualThenAdd("app_gpu", appGpu);
            double gpuUsual = UsualThenAdd("gpu", gpuUtil), encUsual = UsualThenAdd("enc", enc);
            if (Get(row, "streaming") == 1)
            {
                bool gpuRecent = (DateTime.UtcNow - lastGpuFreezeUtc).TotalSeconds <= 5;
                var fc = FreezeCause(fps, fpsUsual, tx, txUsual, Math.Max(loss, silentPings), pmax, gap, skipNet, queue, appGpu, appGpuUsual, appGpuMax, gpuUtil, gpuUsual, enc, encUsual, gpuRecent);
                if (fc != null)
                {
                    var f = fc.Value;
                    if (f.Key == "gpu") lastGpuFreezeUtc = DateTime.UtcNow;
                    bool sameFreeze = SameFreeze(lastFreezeUtc, DateTime.UtcNow);
                    lastFreezeUtc = DateTime.UtcNow;
                    if (!sameFreeze)
                    {
                        lastSnapUtc = DateTime.MinValue;   // the next tick lists the programs: did SteamVR or the game just close?
                        DateTime at = DateTime.Now;
                        double commit = Get(row, "commit_pct");
                        object[] why = { "net_tx_mbps", tx, "tx_median_10s", txUsual, "ping_loss", loss, "ping_max", pmax,
                                                 "pose_gap_ms", gap, "drv_fps", fps, "fps_usual", fpsUsual, "app_gpu_ms", appGpu, "app_gpu_ms_usual", appGpuUsual,
                                                 "gpu_util", gpuUtil, "enc_ms", enc, "enc_ms_usual", encUsual, "commit_pct", commit };
                        // Told one tick later: a game or SteamVR that closes also stops sending pictures. NewLink's live file only
                        // goes stale after 4 s, so without another sign than the pictures, wait until it would have.
                        After(f.Key == "game" ? 4.5 : 0.5, () =>
                        {
                            var last = LastRow;
                            if (session == null || vrGoneSinceUtc != DateTime.MinValue || vrSinceUtc > DateTime.UtcNow || last == null || Get(last, "streaming") != 1) return;
                            // Told now: Windows may log the driver's error a little after the freeze.
                            var told = PcCause(f, (DateTime.UtcNow - driverFaultUtc).TotalSeconds < 20, commit);
                            why = new object[] { "cause", told.Key }.Concat(why).ToArray();
                            Emit("detector", "freeze_suspect", "warning", told.Value, null, 12, Fmt.Ts(at), why);
                            session.FreezeSuspects++;
                            LastFreezeLocal = at;
                            LastFreezeText = told.Value;
                            QueueIncident("freeze_suspect", Json.Obj(new object[] { "why", told.Value }.Concat(why).ToArray()), 4);
                        });
                    }
                }
                if (pmax >= 60)
                {
                    if (session != null) session.PingSpikes++;
                    Emit("detector", "ping_spike", "warning", "ping peaked at " + Fmt.Num(pmax) + " ms", null, 6, null, "ping_max", pmax, "ping_loss", loss);
                }
            }
            double t = Get(row, "gpu_temp");
            double hot = gpu != null && gpu.Main != null && !double.IsNaN(gpu.Main.TempWarnC) ? Math.Min(87, gpu.Main.TempWarnC) : 87;
            Lasting("gpu_hot", t >= hot, t < hot - 3, "GPU at " + Fmt.Num(t) + " C");
            if (Get(row, "streaming") != 1) { gpuHeld.Clear(); cpuHeld.Clear(); cpuLow.Clear(); cpuSpeed.Clear(); }
            else
            {
                string limit = GpuLimit(Get(row, "throttle"), nvml.PowerLimitW, nvml.MaxPowerW);
                bool slow = GpuTooSlow(appGpu, gameFps, Get(row, "vr_hz"));
                // Once per session: a limit that comes and goes (temperature) would repeat the same advice.
                if (HeldLong(gpuHeld, limit == null ? 0 : slow ? 2 : 1) && limit != null && lasting.Add("gpu_held"))
                {
                    string text = GpuHeldMessage(limit, nvml.PowerLimitW, nvml.MaxPowerW, t);
                    Emit("detector", "gpu_held", "warning", text, null, 2, null, "limit", limit, "power_limit_w", nvml.PowerLimitW, "power_max_w", nvml.MaxPowerW,
                         "gpu_w", Get(row, "gpu_w"), "gpu_temp", t, "gpu_clk", Get(row, "gpu_clk"), "app_gpu_ms", appGpu, "throttle", Get(row, "throttle"));
                    PcAlert("app.gpu_held", text);
                }
                double thread = Get(row, "game_thread"), other = Get(row, "other_cpu"), mhz = Get(row, "cpu_mhz"), hz = Get(row, "vr_hz");
                double cpuMs = CpuMs(thread, frameMs);
                bool cpuSlow = CpuTooSlow(cpuMs, appGpu, gameFps, hz);
                if (HeldLong(cpuHeld, cpuSlow ? 2 : 0) && cpuSlow && lasting.Add("cpu_limited"))
                {
                    string text = CpuLimitedMessage(cpuMs, hz, other, sys.TopOthers);
                    Emit("detector", "cpu_limited", "warning", text, null, 2, null, "game_thread", thread, "thread_ms", cpuMs, "app_gpu_ms", appGpu, "frame_ms", frameMs,
                         "cpu_mhz", mhz, "other_cpu", other, "others", sys.TopOthers);
                    PcAlert("app.cpu_limited", text);
                }
                CpuSpeed(row, mhz, gameFps < 0.9 * hz);
                Lasting("cpu_shared", other >= 30, other < 20, "other programs use " + Fmt.Num(Math.Round(other)) + " % of the processor: " + sys.TopOthers);
            }
            double ram = Get(row, "ram_free_mb");
            double reserved = Get(row, "commit_pct");
            Lasting("memory_full", reserved >= FullCommitPct, reserved < FullCommitPct - 5, "PC memory full: programs reserved " + Fmt.Num(Math.Round(reserved)) + " % of the RAM and page file");
            Lasting("ram_low", ram < 1500, ram > 2500, "free RAM " + Fmt.Num(ram) + " MB");
            double vram = Get(row, "vram_mb");
            double vramTotal = !double.IsNaN(nvml.VramTotalMB) ? nvml.VramTotalMB
                             : gpu != null && gpu.Main != null && !gpu.Main.Integrated && gpu.Main.DedicatedMB > 0 ? gpu.Main.DedicatedMB : double.NaN;
            Lasting("vram_full", vram > 0.95 * vramTotal, vram < 0.9 * vramTotal, "VRAM " + Fmt.Num(vram) + " of " + Fmt.Num(Math.Round(vramTotal)) + " MB");
        }

        /// <summary>
        /// The limit that holds the GPU back now, as its driver tells it (no clock, which differs per GPU): "heat", "hardware"
        /// or "power"; null = none. NVML reasons: temperature 0x20 and 0x40, hardware slowdown 0x8, power brake 0x80, power
        /// limit 0x4. Reaching the power limit is normal at full load, so it only counts under 60 % of what the GPU accepts:
        /// a laptop was measured at 82 % in its performance mode and 44 % in its balanced one.
        /// </summary>
        internal static string GpuLimit(double throttle, double limitW, double maxW)
        {
            long r = throttle > 0 ? (long)throttle : 0;
            return (r & 0x60) != 0 ? "heat" : (r & 0x88) != 0 ? "hardware" : (r & 0x4) != 0 && limitW < 0.6 * maxW ? "power" : null;
        }

        /// <summary>Pictures are lost and the GPU is why: the game takes over 80 % of a picture's time on it (SteamVR and the encoder need the rest).</summary>
        internal static bool GpuTooSlow(double appGpuMs, double fps, double hz) { return appGpuMs > 800 / hz && fps < 0.9 * hz; }

        /// <summary>
        /// A processor held back by a power or heat limit. Windows does not tell the limit, so its speed is compared with the best
        /// 3 minutes this PC had in VR. The user's threshold is 20 %: a balanced mode took only 4 % off a laptop, which costs nothing.
        /// shortcut: the best speed never goes down, a slower processor put in the same PC needs state.ini deleted.
        /// </summary>
        void CpuSpeed(Dictionary<string, double> row, double mhz, bool lost)
        {
            if (!(mhz > 0)) return;
            if (double.IsNaN(usualMhz) && !(Fmt.TryD(LoadState(StateFile, "usual_cpu_mhz"), out usualMhz) && usualMhz > 0)) usualMhz = 0;
            cpuSpeed.Enqueue(mhz);
            while (cpuSpeed.Count > 180) cpuSpeed.Dequeue();
            double median = cpuSpeed.Count == 180 && ticks % 30 == 0 ? Stats.Median(cpuSpeed) : 0;
            if (median > usualMhz * 1.01) { usualMhz = median; SaveState(StateFile, "usual_cpu_mhz", Fmt.Num(Math.Round(median))); }
            bool low = CpuHeld(mhz, usualMhz);
            if (!HeldLong(cpuLow, low ? lost ? 2 : 1 : 0) || !low || !lasting.Add("cpu_held")) return;
            string text = "Processor at " + Fmt.Num(Math.Round(mhz)) + " MHz, " + Fmt.Num(Math.Round(100 - 100 * mhz / usualMhz)) + " % under its usual " + Fmt.Num(Math.Round(usualMhz))
                        + ". Check the PC's performance mode, its charger and its cooling";
            Emit("detector", "cpu_held", "warning", text, null, 2, null, "cpu_mhz", mhz, "usual_mhz", usualMhz, "game_thread", Get(row, "game_thread"), "cpu", Get(row, "cpu"));
            PcAlert("app.cpu_held", text);
        }

        internal static bool CpuHeld(double mhz, double usualMhz) { return mhz <= 0.8 * usualMhz; }

        void PcAlert(string key, string text)
        {
            PcAlertLocal = DateTime.Now;
            PcAlertKey = key;
            PcAlertText = text;
        }

        /// <summary>Processor time of the game's busiest thread for one picture, from its load and the time between two pictures.</summary>
        internal static double CpuMs(double threadPct, double frameMs) { return frameMs > 0 ? threadPct * frameMs / 100 : double.NaN; }

        /// <summary>
        /// Pictures are lost and the processor is why: the game's busiest thread needs over 80 % of a picture's time, and longer than
        /// the GPU. No clock: a laptop's lower mode took only 4 % off it, and a thread at its limit looks the same at any speed.
        /// </summary>
        internal static bool CpuTooSlow(double cpuMs, double appGpuMs, double fps, double hz) { return cpuMs > 800 / hz && cpuMs > appGpuMs && fps < 0.9 * hz; }

        internal static string CpuLimitedMessage(double cpuMs, double hz, double other, string others)
        {
            return "The game is limited by the processor: one of its threads needs " + Fmt.Num(Math.Round(cpuMs)) + " ms per picture, the headset leaves " + Fmt.Num(Math.Round(1000 / hz, 1)) + " ms"
                 + (other >= 20 ? ". Other programs use " + Fmt.Num(Math.Round(other)) + " %: " + others : "");
        }

        /// <summary>Adds a second (0 free, 1 held, 2 held and too slow); true when 80 % of the last 3 minutes were held and a quarter too slow.</summary>
        internal static bool HeldLong(Queue<int> seconds, int now)
        {
            seconds.Enqueue(now);
            while (seconds.Count > 180) seconds.Dequeue();
            return seconds.Count == 180 && seconds.Count(x => x > 0) >= 144 && seconds.Count(x => x == 2) >= 45;
        }

        internal static string GpuHeldMessage(string limit, double limitW, double maxW, double temp)
        {
            return limit == "heat" ? "GPU slowed down by its temperature" + (double.IsNaN(temp) ? "" : " (" + Fmt.Num(temp) + " C)") + ". Check the PC's cooling"
                 : limit == "hardware" ? "GPU slowed down by its hardware protection. Check the charger or power supply, and the cooling"
                 : "GPU limited to " + Fmt.Num(Math.Round(limitW)) + " W of the " + Fmt.Num(Math.Round(maxW)) + " W it accepts. Check the PC's performance mode and its charger";
        }

        const double FullCommitPct = 95;

        /// <summary>A freeze whose cause lies under what the detector saw: the display driver failed, or Windows has no memory left.</summary>
        internal static KeyValuePair<string, string> PcCause(KeyValuePair<string, string> freeze, bool driverFault, double commitPct)
        {
            if (!driverFault && !(commitPct >= FullCommitPct)) return freeze;
            string seen = freeze.Value.Substring(freeze.Value.IndexOf(": ") + 2).Replace(NoSign, "");
            return driverFault ? new KeyValuePair<string, string>("gpu", "Display driver failed. Then: " + seen)
                               : new KeyValuePair<string, string>("memory", "PC memory full (" + Fmt.Num(Math.Round(commitPct)) + " % reserved). Then: " + seen);
        }

        const string NoSign = ", with no sign of a GPU, encoder or network problem";

        /// <summary>One event when a state begins, the next one only after it ended, and 10 minutes later at the earliest: a temperature swings.</summary>
        void Lasting(string kind, bool on, bool ended, string msg)
        {
            DateTime told;
            if (on)
            {
                if (!lasting.Add(kind) || (lastingTold.TryGetValue(kind, out told) && (DateTime.UtcNow - told).TotalMinutes < 10)) return;
                lastingTold[kind] = DateTime.UtcNow;
                Emit("detector", kind, "warning", msg, null, 2, null);
            }
            else if (ended) lasting.Remove(kind);
        }

        /// <summary>
        /// A freeze suspect from one second of values and their usual level (median of the 10 seconds before), or null. A freeze
        /// is seen on the picture: the frame rate must fall, or the headset stop answering. Key: the most likely cause (gpu,
        /// encoder, headset, network, game). Value: the message, cause first, then what followed from it. A GPU overload
        /// starves the encoder, and fewer pictures mean less throughput: neither is told as an encoder or a network freeze.
        /// </summary>
        internal static KeyValuePair<string, string>? FreezeCause(double fps, double fpsUsual, double tx, double txUsual, double loss, double pmax, double gap,
            double skipNet, double queue, double appGpu, double appGpuUsual, double appGpuMax, double gpuUtil, double gpuUsual, double enc, double encUsual, bool gpuRecent)
        {
            // Under 15 the game starts, loads, or is still in the freeze already told.
            double left = fpsUsual >= 15 ? fps / fpsUsual : double.NaN;
            bool slow = left < 0.6;
            var effects = new List<string>();
            string encWhy = encUsual > 0 && enc >= 40 && enc >= 3 * encUsual
                ? "encoding slowed from " + Fmt.Num(Math.Round(encUsual)) + " to " + Fmt.Num(Math.Round(enc)) + " ms per frame" : null;
            string gpuWhy = null, netWhy = null, headsetWhy = null;
            if (slow && appGpu >= 50 && appGpu >= 3 * appGpuUsual)
                gpuWhy = "the game's GPU time per frame rose from " + Fmt.Num(Math.Round(appGpuUsual)) + " to " + Fmt.Num(Math.Round(appGpu)) + " ms";
            else if (left < 0.8 && appGpuMax >= 250 && !(appGpuMax < 10 * appGpuUsual))
                gpuWhy = "one frame took " + Fmt.Num(Math.Round(appGpuMax)) + " ms on the GPU"
                       + (double.IsNaN(appGpuUsual) ? "" : " (usually " + Fmt.Num(Math.Round(appGpuUsual)) + " ms)");
            else if (slow && gpuUtil >= 98 && gpuUsual <= 75)
                gpuWhy = "GPU load jumped from " + Fmt.Num(Math.Round(gpuUsual)) + " to " + Fmt.Num(Math.Round(gpuUtil)) + " %";
            else if ((left < 0.5 && gpuUtil >= 98) || (slow && encWhy != null && gpuUtil >= 95))
                gpuWhy = "GPU at " + Fmt.Num(Math.Round(gpuUtil)) + " %";
            if (gpuWhy != null && gpuUtil >= 98 && !gpuWhy.StartsWith("GPU")) gpuWhy += ", GPU at " + Fmt.Num(Math.Round(gpuUtil)) + " %";
            if (loss >= 2 && double.IsNaN(pmax)) headsetWhy = "the headset answered no ping for a second";
            if (gap >= 250) headsetWhy = (headsetWhy != null ? headsetWhy + ", " : "") + "headset pose updates stalled for " + Fmt.Num(gap) + " ms";
            // Fewer pictures make less throughput: only the network's own signs accuse it.
            if (loss >= 1 && headsetWhy == null) netWhy = Fmt.Num(loss) + " ping(s) lost";
            else if (pmax >= 60) netWhy = "ping peaked at " + Fmt.Num(pmax) + " ms";
            else if (skipNet >= 1) netWhy = "the network held back " + Fmt.Num(skipNet) + " picture(s)";
            else if (queue >= 50) netWhy = Fmt.Num(Math.Round(queue)) + " ms of video waited for the network";
            string txWhy = txUsual > 20 && tx < 0.5 * txUsual
                ? "stream throughput fell from " + Fmt.Num(Math.Round(txUsual)) + " to " + Fmt.Num(Math.Round(tx, 1)) + " Mb/s" : null;
            string fpsWhy = slow ? "frame rate fell from " + Fmt.Num(Math.Round(fpsUsual)) + " to " + Fmt.Num(Math.Round(fps)) : null;

            string cause, first;
            if (gpuWhy != null) { cause = "gpu"; first = "GPU overload: " + gpuWhy; if (encWhy != null) effects.Add(encWhy); }
            else if (slow && encWhy != null) { cause = "encoder"; first = "Encoder stall: " + encWhy; }
            else if (headsetWhy != null) { cause = "headset"; first = "Wi-Fi or headset: " + headsetWhy; }
            else if (slow && netWhy != null && txWhy != null) { cause = "network"; first = "Network: " + netWhy; }
            else if (left < 0.25) { cause = "game"; first = "Game or PC: " + fpsWhy + NoSign; fpsWhy = null; }
            else return null;
            // The encoder and the stream take a few seconds to recover from a GPU overload: still the same freeze.
            if (gpuRecent && cause != "gpu" && cause != "headset") { cause = "gpu"; first = "After a GPU overload: " + (fpsWhy ?? first.Substring(first.IndexOf(": ") + 2)); fpsWhy = null; }
            if (headsetWhy != null && cause != "headset") effects.Add(headsetWhy);
            if (txWhy != null) effects.Add(txWhy);
            if (fpsWhy != null) effects.Add(fpsWhy);
            return new KeyValuePair<string, string>(cause, first + (effects.Count > 0 ? ". Then: " + string.Join("; ", effects) : ""));
        }

        static double Get(Dictionary<string, double> r, string k)
        {
            double v;
            return r.TryGetValue(k, out v) ? v : double.NaN;
        }

        public void QueueIncident(string kind, string detail, int delaySec)
        {
            DateTime now = DateTime.Now, utc = DateTime.UtcNow;   // UTC for the gap: no hour blocked when the clocks go back
            int gap = kind == "user_mark" ? 10 : 120;
            DateTime last;
            if (lastIncident.TryGetValue(kind, out last) && (utc - last).TotalSeconds < gap) return;
            // Freezes stop first, so that a crash late in a long session still gets its folder.
            if (session != null && session.Incidents >= (kind == "freeze_suspect" ? 40 : 80) && kind != "user_mark") return;
            lastIncident[kind] = utc;
            After(delaySec, () => CaptureIncident(kind, detail, now));
        }

        internal bool IncidentQueued(string kind) { return lastIncident.ContainsKey(kind); }   // self-test

        void CaptureIncident(string kind, string detail, DateTime trigger)
        {
            try
            {
                DateTime now = DateTime.Now;
                string baseDir = session != null ? Path.Combine(session.Dir, "incidents") : Path.Combine(DataDir, "background", "incidents");
                string dir = Path.Combine(baseDir, trigger.ToString("yyyyMMdd_HHmmss", Fmt.Inv) + "_" + Fmt.SafeName(kind));
                Directory.CreateDirectory(session == null ? Path.Combine(dir, "logs") : dir);
                FlushEvents();
                var utf8 = new UTF8Encoding(false);
                File.WriteAllText(Path.Combine(dir, "info.json"), Json.Obj(
                    "kind", kind, "trigger_time", Fmt.Ts(trigger), "captured", Fmt.Ts(now), "detail", new JsonRaw(detail ?? "null"),
                    "session", session != null ? session.Id : null, "headset_ip", headsetIp != null ? headsetIp.ToString() : null,
                    "logger_version", Version) + "\n", utf8);
                File.WriteAllLines(Path.Combine(dir, "events_tail.jsonl"), eventRing.ToArray(), utf8);
                File.WriteAllLines(Path.Combine(dir, "metrics_tail.csv"), new[] { Columns.Header() }.Concat(metricRing), utf8);
                // In a session, raw\ already holds these lines (unless the user wants none): not read and written again while the PC struggles.
                if (session == null) foreach (var s in Sources)
                {
                    string tail = null;
                    try { tail = s.ReadTailFiltered(300 * 1024); } catch { }
                    if (!string.IsNullOrEmpty(tail)) File.WriteAllText(Path.Combine(dir, "logs", s.Id + ".log"), tail, utf8);
                }
                if (session != null) session.Incidents++;
                LastIncidentLocal = now;
                Emit("logger", "incident", "warning", "incident captured: " + kind, null, 30, null, "dir", dir);
                Log.Info("incident " + kind + " -> " + dir);
            }
            catch (Exception ex) { Log.Error("incident capture failed", ex); }
        }

        // ------------------------------------------------------------------ headset, static info, helpers

        void UpdateHeadset()
        {
            IPAddress found = null;
            string peer = streamer != null ? streamer.HeadsetPeerExe : null;
            var pp = peer != null && lastSnap != null ? lastSnap.FirstOrDefault(p => string.Equals(p.Name, peer, StringComparison.OrdinalIgnoreCase)) : null;
            try { found = HeadsetFinder.FromProcess(pp != null ? pp.Pid : 0); }
            catch (Exception ex) { Log.ErrorOnce("tcp", "TCP table read failed", ex); }
            if (found == null && Cfg.HeadsetIp != "auto") IPAddress.TryParse(Cfg.HeadsetIp, out found);
            if (found != null && !found.Equals(headsetIp))
            {
                headsetIp = found;
                Emit("logger", "headset_ip", "info", "headset at " + found, null, 10, null);
                SaveHeadsetIp(found);
            }
            pinger.Target = headsetIp;
            if (net.SelectFor(headsetIp ?? IPAddress.Parse("8.8.8.8")))
                Emit("logger", "nic", "info", "network adapter " + net.NicName + " (" + net.NicDescription + ", " + Fmt.Num(net.LinkMbps) + " Mb/s)", null, 10, null);
        }

        string StateFile { get { return Path.Combine(DataDir, "state.ini"); } }

        IPAddress LoadHeadsetIp()
        {
            IPAddress ip;
            return IPAddress.TryParse(LoadState(StateFile, "headset_ip"), out ip) && HeadsetFinder.IsLan(ip) ? ip : null;
        }

        void SaveHeadsetIp(IPAddress ip) { SaveState(StateFile, "headset_ip", ip.ToString()); }

        /// <summary>A value kept from one run to the next, "" when unknown.</summary>
        internal static string LoadState(string file, string key)
        {
            try { return File.ReadAllLines(file).Where(l => l.StartsWith(key + "=")).Select(l => l.Substring(key.Length + 1).Trim()).FirstOrDefault() ?? ""; }
            catch (Exception) { return ""; }   // no file yet
        }

        internal static void SaveState(string file, string key, string value)
        {
            try
            {
                var lines = File.Exists(file) ? File.ReadAllLines(file).Where(l => !l.StartsWith(key + "=")).ToList() : new List<string>();
                lines.Add(key + "=" + value);
                File.WriteAllLines(file, lines);
            }
            catch (Exception ex) { Log.ErrorOnce("state", "state.ini not saved", ex); }
        }

        string CollectStatic(bool mid)
        {
            var o = new List<object>();
            try
            {
                const string nt = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
                string build = RegStr(Registry.LocalMachine, nt, "CurrentBuild");
                string product = RegStr(Registry.LocalMachine, nt, "ProductName");
                int buildNo;
                if (int.TryParse(build, out buildNo) && buildNo >= 22000) product = product.Replace("Windows 10", "Windows 11"); // ProductName was never updated
                string os = (product + " " + RegStr(Registry.LocalMachine, nt, "DisplayVersion") + " build " + build + "."
                             + RegStr(Registry.LocalMachine, nt, "UBR")).Trim();
                string cpu = RegStr(Registry.LocalMachine, @"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString").Trim();
                var ms = new Native.MEMORYSTATUSEX();
                ms.dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.MEMORYSTATUSEX));
                double ramGb = Native.GlobalMemoryStatusEx(ref ms) ? Math.Round(ms.ullTotalPhys / 1073741824.0, 1) : double.NaN;
                string hags = RegStr(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode");
                string gameMode = RegStr(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled");
                string scheme = RegStr(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes", "ActivePowerScheme");
                o.Add("machine");
                o.Add(new JsonRaw(Json.Obj("os", os, "cpu", cpu, "logical_cpus", Environment.ProcessorCount, "ram_gb", ramGb,
                    "gpu", nvml.Ok ? nvml.Name : (gpu != null && gpu.Main != null ? gpu.Main.Name : null),
                    "gpu_driver", nvml.Ok ? nvml.Driver : (gpu != null && gpu.Main != null ? gpu.Main.Driver : null),
                    "gpu_vendor", gpu != null && gpu.Main != null ? gpu.Main.Vendor : (nvml.Ok ? "nvidia" : null),
                    "gpu_power_limit_w", nvml.PowerLimitW,
                    "vram_mb", !double.IsNaN(nvml.VramTotalMB) ? nvml.VramTotalMB : (gpu != null && gpu.Main != null ? Math.Round(gpu.Main.DedicatedMB) : double.NaN),
                    "gpus", gpu == null ? null : gpu.Adapters.Select(a => (object)new JsonRaw(Json.Obj("name", a.Name, "vendor", a.Vendor,
                        "vendor_id", "0x" + a.VendorId.ToString("X4"), "device_id", "0x" + a.DeviceId.ToString("X4"), "integrated", a.Integrated,
                        "dedicated_mb", Math.Round(a.DedicatedMB), "shared_mb", Math.Round(a.SharedMB), "driver", a.Driver,
                        "temp_warning_c", a.TempWarnC))).ToList(),
                    "cpu_base_mhz", cpuClock != null ? cpuClock.BaseMhz : double.NaN,
                    "metrics_sample_sec", agg.SampleSec, "collect", Cfg.Collect, "not_collected", NotCollected(),
                    "nic", net.NicName, "nic_description", net.NicDescription, "nic_link_mbps", net.LinkMbps,
                    "hags_HwSchMode", hags, "game_mode", gameMode, "power_scheme", SchemeName(scheme))));

                var st = streamer;
                var steamSettings = settings.Current("steamvr");
                string extra = null, summary = null;
                if (st != null)
                {
                    try { extra = st.StaticFields(steamSettings); summary = st.StreamSummary(steamSettings); }
                    catch (Exception ex) { Log.ErrorOnce("streamer.static", "streamer static info failed", ex); }
                }
                string so = Json.Obj("id", st != null ? st.Id : "none", "name", st != null ? st.Name : "none", "setting", Cfg.Streamer, "stream", summary,
                    "hmd_system", openvr.HmdSystem, "hmd_maker", openvr.HmdMaker, "hmd_model", openvr.HmdModel, "display_hz", openvr.DisplayHz,
                    "openvr", Cfg.OpenVr == "off" ? "off" : openvr.Status);
                if (!string.IsNullOrEmpty(extra)) so = so.Substring(0, so.Length - 1) + "," + extra + "}";
                o.Add("streamer");
                o.Add(new JsonRaw(so));
                o.Add("steamvr");
                o.Add(new JsonRaw(Json.Obj("version", FirstLine(Path.Combine(SteamDir, @"steamapps\common\SteamVR\bin\version.txt")),
                    "settings", settings.Current("steamvr"))));
                o.Add("headset_ip"); o.Add(headsetIp != null ? headsetIp.ToString() : null);
                o.Add("watched_processes"); o.Add(procs.Running());
                o.Add("adb"); o.Add(adb != null ? adb.Status : "off");
            }
            catch (Exception ex) { Log.Error("static info failed", ex); }
            return Json.Obj(o.ToArray());
        }

        static string SchemeName(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            switch (guid.ToLowerInvariant())
            {
                case "381b4222-f694-41f0-9685-ff5bb260df2e": return "Balanced (" + guid + ")";
                case "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c": return "High performance (" + guid + ")";
                case "a1841308-3541-4fab-bc81-f71556f20b4a": return "Power saver (" + guid + ")";
                case "e9a42b02-d5df-448d-aa00-03f14749eb61": return "Ultimate performance (" + guid + ")";
            }
            return guid;
        }

        static string RegStr(RegistryKey root, string path, string name)
        {
            try
            {
                using (var k = root.OpenSubKey(path))
                {
                    object v = k != null ? k.GetValue(name) : null;
                    return v == null ? "" : Convert.ToString(v, Fmt.Inv);
                }
            }
            catch { return ""; }
        }

        static string FirstLine(string path)
        {
            try { return File.Exists(path) ? (File.ReadLines(path).FirstOrDefault() ?? "").Trim() : null; }
            catch { return null; }
        }

        static string ProcessList(List<ProcInfo> snap)
        {
            if (snap == null) return "";
            var sb = new StringBuilder("pid\tparent\tname\tcpu_s\tworking_set_mb\tprivate_mb\thandles\tthreads\n");
            foreach (var p in snap.OrderByDescending(x => x.PrivateBytes))
                sb.Append(p.Pid).Append('\t').Append(p.ParentPid).Append('\t').Append(p.Name).Append('\t')
                  .Append((p.CpuTime / 1e7).ToString("0.0", Fmt.Inv)).Append('\t').Append(p.WorkingSet / 1048576).Append('\t')
                  .Append(p.PrivateBytes / 1048576).Append('\t').Append(p.Handles).Append('\t').Append(p.Threads).Append('\n');
            return sb.ToString();
        }
    }
}
