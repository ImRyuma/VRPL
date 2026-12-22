using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace VRPerformanceLogger
{
    /// <summary>
    /// PICO Connect (PICO's own PC streaming app). Only the log, settings and version files PICO Connect and its
    /// Streaming Service write are read: nothing of PICO (binary, SDK, asset) is used or shipped.
    /// Formats were taken from PICO Connect 10.6.6 / Streaming Service 2.2.4.4:
    /// - C:\Program Files\Streaming Service\ps_server.log: encode time, frame size, encoder settings, service errors;
    /// - %APPDATA%\PICO Connect\openvr_driver\driver_pico.log (PICO's SteamVR driver): frame rate, pose recoveries,
    ///   dashboard, sync failures;
    /// - %APPDATA%\PICO Connect\logs\pico_connect*.log: headset and controller batteries, app lifecycle;
    /// - pico_connect_sdk.log and openvr_app\PICOConnect.log: warnings and errors;
    /// - over adb (optional), PICO's headset streaming app statistics ("TryToSendStatics").
    /// </summary>
    internal sealed class PicoStreamer : StreamerSource
    {
        const RegexOptions O = RegexOptions.Compiled | RegexOptions.CultureInvariant;
        public const string ServiceDir = @"C:\Program Files\Streaming Service";
        static readonly string Roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        static readonly string AppDir = Path.Combine(Roaming, "PICO Connect");
        public static readonly string SettingsFile = Path.Combine(AppDir, "settings.json");

        // [2026-11-21 05:48:47.865] [PSS] [debug] [12024|50060]video_stream_encoder.cpp:202 OnFrame: 0 1462000 32818586 (...)
        static readonly Regex Pss = new Regex(@"^\[(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})\] \[PSS\] \[(?<lvl>\w+)\] \[\d+\|\d+\](?<src>\S+?:\d+) (?<fn>.+?): (?<msg>.*)$", O);
        static readonly Regex FrameRx = new Regex(@"^(?<layer>\d+) (?<index>\d+) (?<ts>\d+) ", O);
        static readonly Regex SizeRx = new Regex(@"layer= (?<layer>\d+), index= (?<index>\d+), size= (?<size>\d+)", O);
        static readonly Regex AvgEncRx = new Regex(@"\):\s*(?<ms>\d+)", O);
        static readonly Regex TaskDelayRx = new Regex(@"task queue: (?<q>\S+) unexpected delay exec: (?<ms>\d+)ms", O);
        static readonly Regex FpsRx = new Regex(@"current actual fps: (?<cur>[\d.]+)\s*history average fps: (?<avg>[\d.]+)", O);
        static readonly Regex GapRx = new Regex(@"since last: (?<ms>\d+)ms", O);
        static readonly Regex Lifecycle = new Regex(@"ConnectClient|DriverClient|PeerClient|[Ss]treaming|Session|disconnect|Disconnect|Reconnect|reconnect|AsyncError|connected|Connected", O);
        static readonly HashSet<string> PsNoise = new HashSet<string>
        {
            "GetDevices", "OnDefaultDeviceChanged", "NotifyDefaultAudioDeviceChanged", "SetCertainParams", "SetLocalConfig",
            "AddMediaDataCallback", "SetLayersSharedTexture", "CreateSharedTexture"
        };
        // SetEncoderParam: codec_config codec_type= 2,codec_mode= 0,w= 1472,h= 1472,bps= 76800,fps= 90,color_format= 0,bitrate_mode= 2,slice_enabled= 0
        static readonly Regex EncCfgRx = new Regex(@"codec_type= (?<codec>\d+),codec_mode= \d+,w= (?<w>\d+),h= (?<h>\d+),bps= (?<kbps>\d+),fps= (?<fps>\d+).*?slice_enabled= (?<slice>\d+)", O);
        // [Nov-20-2026 22:23:24.790] [info]  on app close event
        static readonly Regex AppRx = new Regex(@"^\[(?<ts>[A-Za-z]{3}-\d{2}-\d{4} \d{2}:\d{2}:\d{2}\.\d{3})\] \[(?<lvl>\w+)\]\s+(?<msg>.*)$", O);
        static readonly Regex TrackRx = new Regex(@"^report tracking data, key: (?<key>\w+)", O);
        static readonly Regex JsonObjRx = new Regex(@"\{[^{}]*\}", O);
        static readonly Regex BattPctRx = new Regex(@"""battery_percent"":(?<p>\d+)", O);
        // logcat: ... TryToSendStatics: send streaming statics {... video_stream_stats { bitrate_kbps: 25940 frame_rate: 37 ... } ...}
        static readonly Regex StreamStatsRx = new Regex(@"bitrate_kbps: (?<kbps>\d+) frame_rate: (?<fps>\d+) total_delay: (?<total>\d+) game_render_time_cost: (?<render>\d+) encode_time_cost: (?<enc>\d+) decode_time_cost: (?<dec>\d+) transport_delay: (?<tr>\d+) width: (?<w>\d+) height: (?<h>\d+)(?: video_codec_type: (?<codec>\w+))?", O);
        static readonly Regex WireRx = new Regex(@"use_wire_network_flag: (?<v>\w+)", O);

        readonly Dictionary<string, long> frameStart = new Dictionary<string, long>();
        DateTime lastDriverFpsUtc = DateTime.MinValue, closingUtc = DateTime.MinValue;
        public int AppStarts;

        public PicoStreamer()
        {
            Logs.Add(new LogSource("ps_server", Path.Combine(ServiceDir, "ps_server.log"), PsServer) { KeepRaw = l => !l.Contains("] [PSS] [debug] ") && !HasIds(l) });
            Logs.Add(new LogSource("driver", Path.Combine(AppDir, @"openvr_driver\driver_pico.log"), Driver) { KeepRaw = l => !HasIds(l) });
            Logs.Add(new LogSource("pico_app", Path.Combine(AppDir, "logs"), "pico_connect*.log", PicoApp)
            {
                Accept = n => !n.StartsWith("pico_connect_", StringComparison.OrdinalIgnoreCase),
                // Multi-line JSON (account, PC and device ids) and lines that carry the device id or serial stay out of the copy.
                KeepRaw = l => l.StartsWith("[") && !HasIds(l)
            });
            Logs.Add(new LogSource("pico_sdk", Path.Combine(AppDir, @"logs\pico_connect_sdk.log"), Warnings) { KeepRaw = l => !l.Contains("] [PSS] [debug] ") && !HasIds(l) });
            Logs.Add(new LogSource("overlay", Path.Combine(AppDir, @"openvr_app\PICOConnect.log"), Warnings) { KeepRaw = l => !l.Contains("EventHandle: Get EventHandle") });
        }

        public override string Id { get { return "pico"; } }
        public override string Name { get { return "PICO Connect"; } }
        public override string[] DetectProcesses { get { return new[] { "PICO Connect", "ps_server" }; } }
        public override string[] HmdSystemHints { get { return new[] { "pico" }; } }
        public override string[] KeyProcesses { get { return new[] { "pico connect", "ps_server", "ps_service_launcher", "pico_setting" }; } }
        public override string[] EncoderExes { get { return new[] { "ps_server.exe" }; } }
        public override string PcExe { get { return "ps_server.exe"; } }
        public override string HeadsetPeerExe { get { return "ps_server.exe"; } }
        public override string LogcatTags { get { return "PSS:I PicoConn:W PssPicoConnect:W "; } }
        public override KeyValuePair<string, string>[] SettingsFiles
        {
            get { return new[] { new KeyValuePair<string, string>("pico", SettingsFile) }; }
        }
        public override string[] CrashFolders
        {
            get
            {
                return new[]
                {
                    Path.Combine(AppDir, @"logs\crash"), Path.Combine(AppDir, "tt_crash_reporter_dump"),
                    Path.Combine(Path.GetTempPath(), "PICO Connect"), Path.Combine(ServiceDir, "crash")
                };
            }
        }

        public override void Attach(Core core)
        {
            base.Attach(core);
            AppStarts = 0;
        }

        public override bool? IsStreaming(Dictionary<string, double> row)
        {
            if (lastDriverFpsUtc == DateTime.MinValue) return null;   // driver_pico.log not written: SteamVR's frames decide
            return (DateTime.UtcNow - lastDriverFpsUtc).TotalSeconds < 3;
        }

        static readonly Regex SerialRx = new Regex(@"\bPA[0-9A-Z]{15}\b", O);

        /// <summary>The line carries an account, PC or device id, a connection token or the headset's serial.</summary>
        internal static bool HasIds(string l)
        {
            return HasKeys(l) || SerialRx.IsMatch(l);
        }

        static bool HasKeys(string l)
        {
            return l.Contains("device_id") || l.Contains("vr_sn") || l.Contains("user_id") || l.Replace("GetSystemToken", "").IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>The message without the headset's serial (connections name it); null when it carries another id.</summary>
        internal static string Clean(string msg) { return HasKeys(msg) ? null : SerialRx.Replace(msg, "<serial>"); }

        /// <summary>Sets the encoder state from the service log when recording starts mid-session.</summary>
        public override void OnSessionStart(bool mid)
        {
            AppStarts = 0;
            if (!mid) C.SetState("dashboard", 0);   // a dashboard left open when SteamVR closed
            var svc = Logs[0];
            try { ReplayEncoder(svc.ReadTail(8 << 20)); }
            catch (Exception ex) { Log.ErrorOnce("encreplay", "encoder config replay failed", ex); }
        }

        public override void OnProcessStart(string name, bool main)
        {
            if (!main) return;
            if (name.Equals("PICO Connect", StringComparison.OrdinalIgnoreCase)) AppStarts++;
        }

        public override bool OnProcessExit(string key, bool main, long? code, string detail)
        {
            if (key == "pico connect")
            {
                DateTime exitUtc = DateTime.UtcNow;
                C.After(6, () =>
                {
                    double sinceClose = (exitUtc - closingUtc).TotalSeconds;
                    bool normal = closingUtc != DateTime.MinValue && sinceClose < 90 && sinceClose > -10 && (!code.HasValue || code.Value == 0);
                    if (normal) { C.Emit("detector", "pico_app_closed", "info", "PICO Connect closed normally", null, 10, null); return; }
                    C.Emit("detector", "pico_app_abrupt_exit", "error", "PICO Connect exited without its normal shutdown sequence", null, 10, null, "exit_code", ExitCodes.Hex(code));
                    C.QueueIncident("pico_app_exit", detail, 0);
                });
                return true;
            }
            if (key == "ps_server" || key == "ps_service_launcher") { C.QueueIncident("service_exit", detail, 5); return true; }
            return false;
        }

        public override string StaticFields(SortedDictionary<string, string> steam)
        {
            string appVer = FirstLine(Path.Combine(AppDir, "version.txt"));
            string svcVer = null;
            try
            {
                string svcFile = Path.Combine(ServiceDir, "version.txt");
                if (File.Exists(svcFile))
                    foreach (string l in File.ReadAllLines(svcFile))
                        if (l.StartsWith("version:")) svcVer = l.Substring(8).Trim();
            }
            catch { }
            return Json.Fields("app_version", appVer, "service_version", svcVer, "settings", C.Settings.Current("pico"));
        }

        public override string StreamSummary(SortedDictionary<string, string> steam)
        {
            var p = C.Settings.Current("pico");
            string res = Get(p, "game.resolution");
            if (res == "") return null;
            string br = Get(p, "game.bitrate." + res), codec = Get(p, "game.codec");
            return res + (br != "" ? " \u00b7 " + br + " Mb/s" : "") + (codec != "" ? " \u00b7 " + codec : "");
        }

        public override void IndexCells(SortedDictionary<string, string> steam, Dictionary<string, string> cells)
        {
            var p = C.Settings.Current("pico");
            string res = Get(p, "game.resolution");
            cells["resolution"] = res;
            cells["bitrate_mbps"] = Get(p, "game.bitrate." + res);
            cells["codec"] = Get(p, "game.codec");
            cells["auto_bitrate"] = Get(p, "game.autoBitrate");
            cells["asw"] = Get(p, "game.asw");
            cells["frame_buffer"] = Get(p, "game.frameBuffer");
            cells["sharpen"] = Get(p, "game.sharpenRate");
            cells["super_res"] = Get(p, "game.superResolution");
            cells["color_mode"] = Get(p, "game.colorMode");
            cells["quic"] = Get(p, "lab.quic");
            cells["hand_tracking"] = Get(p, "game.handTracking");
            cells["pico_app_starts"] = AppStarts.ToString();
        }

        static string FirstLine(string path)
        {
            try { return File.Exists(path) ? (File.ReadAllLines(path).Length > 0 ? File.ReadAllLines(path)[0].Trim() : "") : null; }
            catch { return null; }
        }

        // ---------------------------------------------------------------- Streaming Service (ps_server.log)
        public void PsServer(LogSource s, string line)
        {
            var m = Pss.Match(line);
            if (!m.Success) return;
            string lvl = m.Groups["lvl"].Value, fn = m.Groups["fn"].Value, msg = m.Groups["msg"].Value;
            Match f;
            switch (fn)
            {
                case "OnFrame":
                    f = FrameRx.Match(msg);
                    if (f.Success)
                        lock (frameStart)
                        {
                            if (frameStart.Count > 64) frameStart.Clear();
                            frameStart[f.Groups["layer"].Value + ":" + f.Groups["index"].Value] = long.Parse(f.Groups["ts"].Value);
                        }
                    return;
                case "OnEncodedFrame":
                    f = FrameRx.Match(msg);
                    if (f.Success)
                    {
                        long t0;
                        string key = f.Groups["layer"].Value + ":" + f.Groups["index"].Value;
                        lock (frameStart)
                        {
                            if (frameStart.TryGetValue(key, out t0))
                            {
                                frameStart.Remove(key);
                                C.Acc.Max("enc_lat_ms", long.Parse(f.Groups["ts"].Value) - t0);
                            }
                        }
                    }
                    return;
                case "SendEncodedImage":
                    f = SizeRx.Match(msg);
                    if (f.Success) C.Acc.Avg("frame_kb", double.Parse(f.Groups["size"].Value) / 1024.0);
                    return;
                case "CalculateAverageEncodeTime":
                    f = AvgEncRx.Match(msg);
                    if (f.Success) C.Acc.Max("enc_avg100_ms", double.Parse(f.Groups["ms"].Value));
                    return;
                case "EncodeFrame":
                    if (msg.Contains("took too long")) { C.Acc.Add("getframe_slow", 1); return; }
                    break;
                case "CheckTaskDeplay":
                    f = TaskDelayRx.Match(msg);
                    if (f.Success) C.Acc.Max("task_delay_ms", double.Parse(f.Groups["ms"].Value));
                    break;
                case "OnAudioData":
                    if (msg.Contains("out of range")) { C.Acc.Add("audio_ovf", 1); return; }
                    break;
                case "SetEncoderParam":
                    EncoderConfig(msg);
                    return;
            }
            if (lvl == "error" || lvl == "critical") C.Acc.Add("svc_err", 1);
            if (lvl == "debug" || lvl == "trace") return;
            if (PsNoise.Contains(fn)) return;
            if ((msg = Clean(msg)) == null) return;
            bool lifecycle = Lifecycle.IsMatch(fn) || Lifecycle.IsMatch(msg);
            C.Emit("ps_server", fn, lvl, msg, m.Groups["src"].Value, lifecycle ? 120 : 10, m.Groups["ts"].Value);
        }

        /// <summary>What the PC encoder applies to the VR eye streams (square); desktop and overlay streams are skipped.</summary>
        void EncoderConfig(string msg)
        {
            var f = EncCfgRx.Match(msg);
            if (!f.Success || f.Groups["w"].Value != f.Groups["h"].Value) return;
            C.SetState("enc_cfg_w", double.Parse(f.Groups["w"].Value));
            C.SetState("enc_cfg_kbps", double.Parse(f.Groups["kbps"].Value));
            C.SetState("enc_cfg_fps", double.Parse(f.Groups["fps"].Value));
            C.SetState("enc_cfg_codec", double.Parse(f.Groups["codec"].Value));   // 1 H.264, 2 HEVC, 3 AV1
        }

        void ReplayEncoder(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            int at = text.LastIndexOf("SetEncoderParam: codec_config", StringComparison.Ordinal);
            while (at >= 0)
            {
                int end = text.IndexOf('\n', at);
                string line = end < 0 ? text.Substring(at) : text.Substring(at, end - at);
                var f = EncCfgRx.Match(line);
                if (f.Success && f.Groups["w"].Value == f.Groups["h"].Value) { EncoderConfig(line); return; }
                at = at > 0 ? text.LastIndexOf("SetEncoderParam: codec_config", at - 1, StringComparison.Ordinal) : -1;
            }
        }

        // ---------------------------------------------------------------- PICO's SteamVR driver (driver_pico.log, in vrserver.exe)
        public void Driver(LogSource s, string line)
        {
            var m = Pss.Match(line);
            if (!m.Success) return;
            string lvl = m.Groups["lvl"].Value, fn = m.Groups["fn"].Value, msg = m.Groups["msg"].Value, ts = m.Groups["ts"].Value;
            Match f;
            if (fn == "PostPresent")
            {
                f = FpsRx.Match(msg);
                if (f.Success)
                {
                    C.Acc.Set("drv_fps", Fmt.ParseD(f.Groups["cur"].Value));
                    C.Acc.Set("drv_fps_avg", Fmt.ParseD(f.Groups["avg"].Value));
                    lastDriverFpsUtc = DateTime.UtcNow;
                }
                return;
            }
            if (msg.StartsWith("enter pose recovery mode", StringComparison.Ordinal))
            {
                C.Acc.Add("pose_rec", 1);
                f = GapRx.Match(msg);
                if (f.Success) C.Acc.Max("pose_gap_ms", double.Parse(f.Groups["ms"].Value));
                C.Emit("driver", "pose_recovery", lvl, msg, m.Groups["src"].Value, 6, ts);
                return;
            }
            if (msg.StartsWith("exit pose recovery mode", StringComparison.Ordinal)) return;
            if (msg.Contains("present acquire sync failed"))
            {
                C.Acc.Add("sync_fail", 1);
                C.Emit("driver", "sync_fail", lvl, msg, m.Groups["src"].Value, 6, ts);
                return;
            }
            if (fn == "RunFrame" && msg.StartsWith("enter dashboard mode", StringComparison.Ordinal))
            {
                C.SetState("dashboard", 1);
                C.Acc.Add("dash_open", 1);
                C.Emit("driver", "dashboard_open", "info", msg, null, 30, ts);
                return;
            }
            if (fn == "RunFrame" && msg.StartsWith("exit dashboard mode", StringComparison.Ordinal))
            {
                C.SetState("dashboard", 0);
                C.Emit("driver", "dashboard_close", "info", msg, null, 30, ts);
                return;
            }
            if (lvl == "error" || lvl == "critical") C.Acc.Add("drv_err", 1);
            if (lvl == "debug" || lvl == "trace" || (msg = Clean(msg)) == null) return;
            C.Emit("driver", fn, lvl, msg, m.Groups["src"].Value, 10, ts);
        }

        // ---------------------------------------------------------------- PICO Connect desktop app (logs\pico_connect*.log)
        public void PicoApp(LogSource s, string line)
        {
            var m = AppRx.Match(line);
            if (!m.Success) return;
            string lvl = m.Groups["lvl"].Value, msg = m.Groups["msg"].Value, ts = m.Groups["ts"].Value;
            if (msg.StartsWith("receive json event, type: DeviceBatteryVolumesEvent", StringComparison.Ordinal))
            {
                foreach (Match o in JsonObjRx.Matches(msg))
                {
                    string obj = o.Value;
                    var p = BattPctRx.Match(obj);
                    if (!p.Success || obj.Contains("\"active\":false")) continue;
                    double pct = double.Parse(p.Groups["p"].Value);
                    if (obj.Contains("kDeviceTypeHead")) C.SetState("batt_hmd", pct);
                    else if (obj.Contains("kSideLeft")) C.SetState("batt_left", pct);
                    else if (obj.Contains("kSideRight")) C.SetState("batt_right", pct);
                }
                return;
            }
            if (msg.StartsWith("update battery info callback", StringComparison.Ordinal)) return;
            if (msg.StartsWith("app is closing", StringComparison.Ordinal) || msg.StartsWith("on app close event", StringComparison.Ordinal))
                closingUtc = DateTime.UtcNow;
            string kind;
            var t = TrackRx.Match(msg);
            if (t.Success) kind = "tracking:" + t.Groups["key"].Value;
            else if (msg.StartsWith("app version", StringComparison.Ordinal)) kind = "app_start";
            else kind = Parsers.KindOf(msg);
            int cut = msg.IndexOfAny(new[] { '{', '[', '?' });   // parameters, JSON and URL queries carry the serial and device id
            if (cut > 0) msg = msg.Substring(0, cut).TrimEnd();
            else if (cut == 0 || HasIds(msg)) return;
            if (HasIds(msg)) return;
            C.Emit("pico_app", kind, lvl, msg, null, kind == "app_start" ? 60 : 10, ts);
        }

        // ---------------------------------------------------------------- PICO SDK inside the app, and the SteamVR overlay app
        public void Warnings(LogSource s, string line)
        {
            var m = Pss.Match(line);
            if (!m.Success) return;
            string lvl = m.Groups["lvl"].Value;
            string msg = Clean(m.Groups["msg"].Value);
            if ((lvl != "warning" && lvl != "error" && lvl != "critical") || msg == null) return;
            C.Emit(s.Id, m.Groups["fn"].Value, lvl, msg, m.Groups["src"].Value, 10, m.Groups["ts"].Value);
        }

        // ---------------------------------------------------------------- PICO's headset streaming app over adb
        public override bool HmdLine(string line)
        {
            int at = line.IndexOf("TryToSendStatics: send streaming statics", StringComparison.Ordinal);
            if (at < 0) return false;
            double kbps = 0, fps = double.NaN, total = double.NaN, render = double.NaN, enc = double.NaN, dec = double.NaN, tr = double.NaN, width = double.NaN;
            int streams = 0;
            foreach (Match st in StreamStatsRx.Matches(line, at))
            {
                streams++;
                kbps += double.Parse(st.Groups["kbps"].Value);
                fps = MinNaN(fps, double.Parse(st.Groups["fps"].Value));
                total = MaxNaN(total, double.Parse(st.Groups["total"].Value));
                render = MaxNaN(render, double.Parse(st.Groups["render"].Value));
                enc = MaxNaN(enc, double.Parse(st.Groups["enc"].Value));
                dec = MaxNaN(dec, double.Parse(st.Groups["dec"].Value));
                tr = MaxNaN(tr, double.Parse(st.Groups["tr"].Value));
                width = double.Parse(st.Groups["w"].Value);
            }
            if (streams == 0) return true;
            C.Acc.Set("hmd_kbps", kbps);
            C.Acc.Set("hmd_fps", fps);
            C.Acc.Set("hmd_total_ms", total);
            C.Acc.Set("hmd_render_ms", render);
            C.Acc.Set("hmd_encode_ms", enc);
            C.Acc.Set("hmd_decode_ms", dec);
            C.Acc.Set("hmd_transport_ms", tr);
            var wire = WireRx.Match(line, at);
            if (wire.Success) C.SetState("hmd_wired", wire.Groups["v"].Value == "true" ? 1 : 0);
            if (!double.IsNaN(width) && width != C.GetState("hmd_width", double.NaN))
            {
                C.SetState("hmd_width", width);
                C.Emit("hmd", "stream_resolution", "info", "stream width " + width, null, 10, null);
            }
            return true;
        }

        static double MinNaN(double a, double b) { return double.IsNaN(a) ? b : Math.Min(a, b); }
        static double MaxNaN(double a, double b) { return double.IsNaN(a) ? b : Math.Max(a, b); }
    }
}
