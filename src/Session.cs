using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace VRPerformanceLogger
{
    /// <summary>Metrics columns, one row every sample_sec seconds (1 by default) while a session records.</summary>
    internal static class Columns
    {
        public static readonly string[] Names =
        {
            // seconds this row covers (sample_sec); values are averaged over them, counters summed, peaks kept
            "span_s",
            // PC-side streaming, from the active streamer (Streamers\*.cs): each fills what it knows, the others stay empty
            "streaming", "drv_fps", "drv_fps_min", "drv_fps_avg", "dashboard", "dash_open", "pose_rec", "pose_gap_ms", "sync_fail",
            "enc_avg100_ms", "enc_lat_ms", "frame_kb", "enc_cfg_w", "enc_cfg_kbps", "enc_cfg_fps", "enc_cfg_codec", "getframe_slow", "task_delay_ms", "audio_ovf", "svc_err", "drv_err",
            "drv_enc_fps", "drv_kbps", "enc_wait", "enc_skip_busy", "enc_skip_net", "net_queue_ms", "drv_rtt_ms",
            // headset: from the streamer (NewLink headset app, ALVR, PICO over adb), or over adb when it reaches the headset
            "hmd_kbps", "hmd_fps", "hmd_total_ms", "hmd_render_ms", "hmd_encode_ms", "hmd_decode_ms", "hmd_transport_ms", "hmd_slack_ms", "hmd_replaced",
            "hmd_rssi", "hmd_tx_link", "hmd_rx_link", "hmd_freq", "hmd_temp_c", "hmd_batt_temp_c", "hmd_batt", "hmd_charging", "hmd_load",
            // any Android headset over adb: thermal status (0 none ... 6 shutdown), and the runtime's own frame statistics
            // (Meta VrApi, VIVE Wave / OpenXR): app frame rate, stale frames, tears, CPU / GPU levels, controller batteries
            "hmd_thermal", "hmd_app_fps", "hmd_stale", "hmd_tear", "hmd_cpu_lvl", "hmd_gpu_lvl", "hmd_cpu_pct", "hmd_gpu_pct", "hmd_ctl_left", "hmd_ctl_right",
            // batteries reported to PICO Connect
            "batt_hmd", "batt_left", "batt_right",
            // network
            "ping_avg", "ping_max", "ping_loss", "net_tx_mbps", "net_rx_mbps", "net_err", "tcp_retrans", "udp_tx_pps", "udp_rx_err",
            // GPU: NVML on NVIDIA; Windows' WDDM data for every vendor fills what NVML does not give (AMD, Intel...)
            "gpu_util", "gpu_mem_util", "enc_util", "dec_util", "nvenc_sess", "nvenc_fps", "nvenc_lat_us", "gpu_temp", "gpu_w",
            "gpu_clk", "mem_clk", "vram_mb", "pstate", "throttle", "gpu_fan_rpm", "gpu_pwr_pct", "gpu_shared_mb", "gpu_vendor",
            // system
            "cpu", "cpu_mhz", "ram_free_mb", "commit_pct", "ac_power",
            // processes (CPU % of the whole machine, private memory MB, GPU % when the driver reports it)
            "vrchat_cpu", "vrchat_mb", "vrchat_gpu", "vrserver_cpu", "vrserver_mb", "vrcomp_cpu", "vrcomp_mb", "vrcomp_gpu",
            "vrserver_enc", "other_enc",
            // VRChat and SteamVR log context
            "vrc_players", "vrc_err", "vrs_spam",
            // the active streamer's own PC process (CPU %, private MB, encoder %), when it is not SteamVR's server
            "streamer_cpu", "streamer_mb", "streamer_enc",
            // SteamVR's compositor, for every streamer (OpenVrBaseline): frames shown and submitted per second, dropped,
            // mispresented, reprojected and motion-smoothed frames, application GPU time (mean, worst frame), compositor
            // GPU and CPU time, application frame interval, display refresh rate
            "vr_fps", "vr_app_fps", "vr_dropped", "vr_mispresent", "vr_reproj", "vr_motion", "vr_app_gpu_ms", "vr_app_gpu_ms_max",
            "vr_cmp_gpu_ms", "vr_cmp_cpu_ms", "vr_frame_ms", "vr_hz",
            // VRChat log: avatars loaded (each one can make a frame hitch) and avatar MB downloaded
            "vrc_avatar_loads", "vrc_avatar_dl_mb",
            // what holds the game back on the processor's side: every program but the VR ones (CPU %), the game's busiest
            // thread (% of one processor), and its longest frame
            "other_cpu", "game_thread", "vr_frame_ms_max"
        };

        /// <summary>Counters default to 0 instead of empty.</summary>
        public static readonly HashSet<string> Counters = new HashSet<string>
        {
            "dash_open", "pose_rec", "sync_fail", "getframe_slow", "audio_ovf", "svc_err", "drv_err", "vrc_err", "vrs_spam",
            "vrc_avatar_loads", "vrc_avatar_dl_mb"
        };

        /// <summary>How a column is combined when a row covers several seconds (everything else is averaged).</summary>
        public static readonly HashSet<string> SumOver = new HashSet<string>
        {
            "dash_open", "pose_rec", "sync_fail", "getframe_slow", "audio_ovf", "svc_err", "drv_err", "vrc_err", "vrs_spam",
            "ping_loss", "net_err", "tcp_retrans", "udp_rx_err", "hmd_stale", "hmd_tear", "enc_wait", "enc_skip_busy", "enc_skip_net",
            "hmd_replaced", "vr_dropped", "vr_mispresent", "vr_reproj", "vr_motion", "vrc_avatar_loads", "vrc_avatar_dl_mb"
        };
        public static readonly HashSet<string> MaxOver = new HashSet<string>
        {
            "streaming", "dashboard", "pose_gap_ms", "task_delay_ms", "ping_max", "enc_lat_ms", "net_queue_ms", "gpu_temp", "hmd_temp_c", "hmd_thermal",
            "vram_mb", "commit_pct", "nvenc_sess", "vr_app_gpu_ms_max", "vr_frame_ms_max", "gpu_shared_mb"
        };
        public static readonly HashSet<string> MinOver = new HashSet<string> { "drv_fps_min", "hmd_slack_ms", "ram_free_mb", "hmd_rssi", "batt_hmd", "hmd_batt" };
        public static readonly HashSet<string> LastOf = new HashSet<string>
        {
            "enc_cfg_w", "enc_cfg_kbps", "enc_cfg_fps", "enc_cfg_codec", "ac_power", "gpu_vendor", "pstate", "hmd_charging", "hmd_freq",
            "hmd_cpu_lvl", "hmd_gpu_lvl", "batt_left", "batt_right", "hmd_ctl_left", "hmd_ctl_right", "vrc_players", "vr_hz"
        };
        public static readonly HashSet<string> OrOver = new HashSet<string> { "throttle" };

        public static string Header() { return "time,ms," + string.Join(",", Names); }

        public static string Line(DateTime now, Dictionary<string, double> row)
        {
            var sb = new StringBuilder(512);
            sb.Append(now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(',').Append(Fmt.EpochMs(now));
            var off = Measures.Off;
            foreach (string c in Names)
            {
                sb.Append(',');
                if (off.Contains(c)) continue;
                double v;
                if (row.TryGetValue(c, out v)) sb.Append(Fmt.Num(v));
                else if (Counters.Contains(c)) sb.Append('0');
            }
            return sb.ToString();
        }

        // Series kept in memory for the end-of-session summary. "Stream" ones only count while streaming.
        public static readonly string[] SummaryAll =
        {
            "gpu_util", "gpu_temp", "gpu_w", "gpu_clk", "enc_util", "vram_mb", "cpu", "ram_free_mb", "vrchat_cpu", "vrchat_mb",
            "vrserver_cpu", "vrserver_enc", "other_enc", "vrc_players", "other_cpu", "gpu_shared_mb", "batt_hmd", "streamer_cpu", "streamer_enc"
        };
        public static readonly string[] SummaryStream =
        {
            "drv_fps", "ping_avg", "ping_max", "net_tx_mbps", "enc_avg100_ms", "enc_lat_ms", "frame_kb", "pose_gap_ms", "nvenc_fps",
            "nvenc_lat_us", "hmd_fps", "hmd_kbps", "hmd_total_ms", "hmd_render_ms", "hmd_encode_ms", "hmd_decode_ms",
            "hmd_transport_ms", "hmd_rssi", "hmd_tx_link", "hmd_temp_c", "drv_enc_fps", "drv_kbps", "net_queue_ms", "drv_rtt_ms", "hmd_slack_ms",
            "vr_fps", "vr_app_fps", "vr_app_gpu_ms", "vr_app_gpu_ms_max", "vr_cmp_gpu_ms", "vr_frame_ms", "vr_frame_ms_max", "game_thread"
        };
        public static readonly string[] SummarySums = { "pose_rec", "sync_fail", "dash_open", "getframe_slow", "audio_ovf", "svc_err", "drv_err", "vrc_err", "ping_loss", "tcp_retrans",
            "enc_wait", "enc_skip_busy", "enc_skip_net", "hmd_replaced", "vr_dropped", "vr_mispresent", "vr_reproj", "vr_motion" };
    }

    /// <summary>One recording: from SteamVR start to SteamVR exit.</summary>
    internal sealed class Session
    {
        public readonly string Id, Dir;
        public readonly DateTime Start;
        public readonly bool MidSession;
        readonly StreamWriter metrics, events;
        readonly Dictionary<string, StreamWriter> raw = new Dictionary<string, StreamWriter>();
        readonly Dictionary<string, List<float>> series = new Dictionary<string, List<float>>();
        readonly Dictionary<string, double> sums = new Dictionary<string, double>();
        public readonly List<string> Worlds = new List<string>();
        /// <summary>The world entered last (the window reads it while the core thread adds to Worlds).</summary>
        public volatile string LastWorld;
        public int Rows, StreamingSeconds, AcRows, AcKnownRows;
        public int Incidents, Crashes, FreezeSuspects, PingSpikes, SettingsChanges;
        public string StaticJson = "{}";
        public SortedDictionary<string, string> SteamAtStart;
        /// <summary>Settings columns of sessions.csv, from the streamer (StreamerSource.IndexCells), and its id.</summary>
        public Dictionary<string, string> StreamerCells = new Dictionary<string, string>();
        public string StreamerId = "";

        public Session(string dataDir, DateTime start, bool mid)
        {
            Start = start;
            MidSession = mid;
            Id = SessionStore.IdOf(start);
            Dir = SessionStore.DirOf(dataDir, Id);
            Directory.CreateDirectory(Path.Combine(Dir, "raw"));
            Directory.CreateDirectory(Path.Combine(Dir, "snapshots"));
            metrics = Open(Path.Combine(Dir, "metrics.csv"));
            metrics.WriteLine(Columns.Header());
            events = Open(Path.Combine(Dir, "events.jsonl"));
            foreach (string k in Columns.SummaryAll.Concat(Columns.SummaryStream)) series[k] = new List<float>();
        }

        public static StreamWriter Open(string path)
        {
            var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            return new StreamWriter(fs, new UTF8Encoding(false));
        }

        public StreamWriter RawWriter(string sourceId)
        {
            StreamWriter w;
            if (!raw.TryGetValue(sourceId, out w))
            {
                w = Open(Path.Combine(Dir, "raw", sourceId + ".log"));
                raw[sourceId] = w;
            }
            return w;
        }

        public void WriteEvent(string json) { events.WriteLine(json); }

        /// <summary>One metrics.csv row (it may cover several seconds, see MetricsAggregator).</summary>
        public void WriteMetricsLine(string line)
        {
            metrics.WriteLine(line);
            Rows++;
        }

        /// <summary>One second of values for the end-of-session statistics, whatever the row interval.</summary>
        public void Observe(Dictionary<string, double> row)
        {
            double v;
            bool streaming = row.TryGetValue("streaming", out v) && v == 1;
            if (streaming) StreamingSeconds++;
            if (row.TryGetValue("ac_power", out v)) { AcKnownRows++; if (v == 1) AcRows++; }
            foreach (string k in Columns.SummaryAll)
                if (row.TryGetValue(k, out v) && !double.IsNaN(v)) series[k].Add((float)v);
            if (streaming)
                foreach (string k in Columns.SummaryStream)
                    if (row.TryGetValue(k, out v) && !double.IsNaN(v)) series[k].Add((float)v);
            var off = Measures.Off;
            foreach (string k in Columns.SummarySums)
            {
                if (off.Contains(k)) continue;
                if (k == "ping_loss" && !streaming) continue;   // a headset that sleeps answers no ping
                if (!row.TryGetValue(k, out v)) v = Columns.Counters.Contains(k) ? 0 : double.NaN;
                if (double.IsNaN(v)) continue;
                double o;
                sums.TryGetValue(k, out o);
                sums[k] = o + v;
            }
        }

        public void WriteSnapshot(string name, string content)
        {
            try { File.WriteAllText(Path.Combine(Dir, "snapshots", name), content ?? "", new UTF8Encoding(false)); }
            catch (Exception ex) { Log.ErrorOnce("snap:" + name, "snapshot write failed", ex); }
        }

        public void Flush()
        {
            try { metrics.Flush(); events.Flush(); foreach (var w in raw.Values) w.Flush(); }
            catch (Exception ex) { Log.ErrorOnce("flush", "flush failed", ex); }
        }

        public void WriteSessionJson(DateTime? end, string reason)
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"id\": ").Append(Json.Esc(Id)).Append(",\n");
            sb.Append("  \"logger_version\": ").Append(Json.Esc(Core.Version)).Append(",\n");
            sb.Append("  \"start\": ").Append(Json.Esc(Fmt.Ts(Start))).Append(",\n");
            sb.Append("  \"started_mid_session\": ").Append(MidSession ? "true" : "false").Append(",\n");
            sb.Append("  \"status\": ").Append(Json.Esc(end.HasValue ? "complete" : "recording")).Append(",\n");
            if (end.HasValue)
            {
                sb.Append("  \"end\": ").Append(Json.Esc(Fmt.Ts(end.Value))).Append(",\n");
                sb.Append("  \"end_reason\": ").Append(Json.Esc(reason)).Append(",\n");
                sb.Append("  \"duration_s\": ").Append(Json.Value((end.Value - Start).TotalSeconds)).Append(",\n");
                sb.Append("  \"rows\": ").Append(Rows).Append(",\n");
                sb.Append("  \"streaming_s\": ").Append(StreamingSeconds).Append(",\n");
                sb.Append("  \"ac_power_pct\": ").Append(Json.Value(AcKnownRows > 0 ? 100.0 * AcRows / AcKnownRows : double.NaN)).Append(",\n");
                sb.Append("  \"worlds\": ").Append(Json.Value(Worlds)).Append(",\n");
                sb.Append("  \"counts\": ").Append(Json.Obj(
                    "incidents", Incidents, "process_crashes", Crashes, "freeze_suspects", FreezeSuspects, "ping_spikes", PingSpikes,
                    "settings_changes", SettingsChanges)).Append(",\n");
                var s = new List<object>();
                foreach (var kv in sums) { s.Add(kv.Key); s.Add(kv.Value); }
                sb.Append("  \"sums\": ").Append(Json.Obj(s.ToArray())).Append(",\n");
                var st = new List<object>();
                foreach (var kv in series)
                {
                    string summary = Stats.Summary(kv.Value);
                    if (summary != null) { st.Add(kv.Key); st.Add(new JsonRaw(summary)); }
                }
                sb.Append("  \"stats\": ").Append(Json.Obj(st.ToArray())).Append(",\n");
            }
            sb.Append("  \"static\": ").Append(StaticJson).Append("\n");
            sb.Append("}\n");
            File.WriteAllText(Path.Combine(Dir, "session.json"), sb.ToString(), new UTF8Encoding(false));
        }

        /// <summary>Closes the files, writes the summary, compresses the raw logs and appends to sessions.csv.</summary>
        public void Close(DateTime end, string reason, string dataDir, bool quick)
        {
            Flush();
            CloseFiles();
            try { WriteSessionJson(end, reason); } catch (Exception ex) { Log.Error("session.json failed", ex); }
            try { AppendIndex(dataDir, end, reason); } catch (Exception ex) { Log.Error("sessions.csv failed", ex); }
            if (!quick) CompressRaw(Dir);
        }

        void CloseFiles()
        {
            try { metrics.Dispose(); } catch { }
            try { events.Dispose(); } catch { }
            foreach (var w in raw.Values) { try { w.Dispose(); } catch { } }
        }

        /// <summary>A session whose start failed: its files are closed and its folder removed.</summary>
        public void Abandon()
        {
            CloseFiles();
            try { Directory.Delete(Dir, true); SessionStore.RemoveEmptyDay(Dir); } catch { }
        }

        public static void CompressRaw(string sessionDir)
        {
            string rawDir = Path.Combine(sessionDir, "raw");
            if (!Directory.Exists(rawDir)) return;
            foreach (string f in Directory.GetFiles(rawDir, "*.log"))
            {
                try
                {
                    if (new FileInfo(f).Length == 0) { File.Delete(f); continue; }
                    using (var input = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var output = new FileStream(f + ".gz", FileMode.Create, FileAccess.Write))
                    using (var gz = new GZipStream(output, CompressionLevel.Optimal))
                        input.CopyTo(gz);
                    File.Delete(f);
                }
                catch (Exception ex) { Log.ErrorOnce("gz:" + f, "compress failed " + f, ex); }
            }
        }

        static readonly string[] IndexHeader =
        {
            "id", "start", "duration_min", "end_reason", "streaming_min", "resolution", "bitrate_mbps", "codec", "auto_bitrate", "asw",
            "frame_buffer", "sharpen", "super_res", "color_mode", "quic", "hand_tracking", "steamvr_motion_smoothing",
            "steamvr_ss_override", "fps_mean", "fps_p5", "ping_mean", "ping_p95", "ping_max", "ping_lost", "net_tx_mean_mbps",
            "enc100_mean_ms", "enc_lat_mean_ms", "gpu_util_mean", "gpu_temp_max", "gpu_w_mean", "pose_rec_per_min", "sync_fail",
            "dash_open", "freeze_suspects", "incidents", "process_crashes", "pico_app_starts", "worlds", "ac_power_pct",
            "hmd_fps_mean", "hmd_total_ms_mean", "hmd_decode_ms_mean", "service_patched",
            "streamer", "vr_fps_mean", "vr_app_fps_mean", "vr_app_gpu_ms_mean", "vr_reproj", "vr_dropped"
        };

        void AppendIndex(string dataDir, DateTime end, string reason)
        {
            Func<string, string> steam = k => { string sv; return SteamAtStart != null && SteamAtStart.TryGetValue(k, out sv) ? sv : ""; };
            // Settings columns as the streamer reports them; the ones it has no equivalent for stay empty.
            Func<string, string> st = k => { string sv; return StreamerCells != null && StreamerCells.TryGetValue(k, out sv) ? sv : ""; };
            double streamMin = StreamingSeconds / 60.0;
            double v;
            var cells = new List<string>
            {
                Id, Fmt.Ts(Start), Fmt.Num((end - Start).TotalMinutes), reason, Fmt.Num(streamMin), st("resolution"), st("bitrate_mbps"),
                st("codec"), st("auto_bitrate"), st("asw"), st("frame_buffer"), st("sharpen"),
                st("super_res"), st("color_mode"), st("quic"), st("hand_tracking"),
                steam("steamvr.motionSmoothing"), steam("steamvr.supersampleManualOverride"),
                Mean("drv_fps"), P("drv_fps", 5), Mean("ping_avg"), P("ping_avg", 95), Max("ping_max"),
                Fmt.Num(sums.TryGetValue("ping_loss", out v) ? v : 0), Mean("net_tx_mbps"), Mean("enc_avg100_ms"), Mean("enc_lat_ms"),
                Mean("gpu_util"), Max("gpu_temp"), Mean("gpu_w"),
                Fmt.Num(streamMin > 0 && sums.TryGetValue("pose_rec", out v) ? v / streamMin : double.NaN),
                Fmt.Num(sums.TryGetValue("sync_fail", out v) ? v : 0), Fmt.Num(sums.TryGetValue("dash_open", out v) ? v : 0),
                FreezeSuspects.ToString(), Incidents.ToString(), Crashes.ToString(), st("pico_app_starts"),
                string.Join(" | ", Worlds.Distinct()), Fmt.Num(AcKnownRows > 0 ? 100.0 * AcRows / AcKnownRows : double.NaN),
                Mean("hmd_fps"), Mean("hmd_total_ms"), Mean("hmd_decode_ms"), "",
                StreamerId, Mean("vr_fps"), Mean("vr_app_fps"), Mean("vr_app_gpu_ms"),
                Fmt.Num(sums.TryGetValue("vr_reproj", out v) ? v : double.NaN), Fmt.Num(sums.TryGetValue("vr_dropped", out v) ? v : double.NaN)
            };
            WriteIndexRow(dataDir, string.Join(",", cells.Select(Csv)));
        }

        static void WriteIndexRow(string dataDir, string row)
        {
            string path = Path.Combine(dataDir, "sessions.csv"), pendingPath = Path.Combine(dataDir, "sessions.pending.csv");
            bool header = !File.Exists(path);
            UpgradeIndexHeader(path);
            var lines = new List<string>();
            // Rows that could not be written before (sessions.csv open in a program that locks it, such as Excel).
            try { if (File.Exists(pendingPath)) lines.AddRange(File.ReadAllLines(pendingPath, Encoding.UTF8)); } catch (IOException) { }
            lines.Add(row);
            try
            {
                using (var w = Open(path))
                {
                    if (header) w.WriteLine(string.Join(",", IndexHeader));
                    foreach (var l in lines) w.WriteLine(l);
                }
                if (lines.Count > 1) File.Delete(pendingPath);
            }
            catch (IOException ex)
            {
                Log.Warn("sessions.csv is locked (" + ex.Message + "): its row waits in sessions.pending.csv");
                File.AppendAllText(pendingPath, lines[lines.Count - 1] + "\r\n", new UTF8Encoding(false));
            }
        }

        /// <summary>
        /// A session cut by a crash, a power loss or a killed logger still says "recording" and has no sessions.csv row: its
        /// summary gets an end (the last write of its metrics or events) and sessions.csv a row with what its files tell
        /// (length, streamer, frame rates, freezes, incidents, crashes). False when it was not such a session.
        /// </summary>
        public static bool CloseInterrupted(string dataDir, string dir)
        {
            const string Recording = "\"status\": \"recording\",";
            string sj = Path.Combine(dir, "session.json"), text;
            try { text = File.Exists(sj) ? File.ReadAllText(sj, Encoding.UTF8) : ""; } catch (IOException) { return false; }
            int at = text.IndexOf(Recording, StringComparison.Ordinal);
            var id = Regex.Match(text, "\"id\": \"(\\d{8}_\\d{6})\"");
            var st = Regex.Match(text, "\"start\": \"([^\"]+)\"");
            DateTime start;
            if (at < 0 || !id.Success || !st.Success
                || !DateTime.TryParseExact(st.Groups[1].Value, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out start)) return false;
            string metricsFile = Path.Combine(dir, "metrics.csv"), eventsFile = Path.Combine(dir, "events.jsonl");
            // The end: the last time written in its rows and events (a file's date can stay at its creation when the
            // logger is killed or the PC loses power), else the files' dates.
            // One pass over each file, line by line: a session of several hours has tens of MB of them.
            DateTime end = start, t;
            string head = null, lastRow = null, lastEventLine = null;
            int fpsCol = -1, vrCol = -1, fpsN = 0, vrN = 0, freezes = 0, crashes = 0;
            double fpsSum = 0, vrSum = 0, v;
            foreach (string r in ReadShared(metricsFile))
            {
                if (head == null) { head = r; var h = r.Split(','); fpsCol = Array.IndexOf(h, "drv_fps"); vrCol = Array.IndexOf(h, "vr_fps"); continue; }
                lastRow = r;
                var c = r.Split(',');
                if (fpsCol >= 0 && fpsCol < c.Length && double.TryParse(c[fpsCol], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) { fpsSum += v; fpsN++; }
                if (vrCol >= 0 && vrCol < c.Length && double.TryParse(c[vrCol], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) { vrSum += v; vrN++; }
            }
            foreach (string l in ReadShared(eventsFile))
            {
                lastEventLine = l;
                if (l.Contains("\"kind\":\"freeze_suspect\"")) freezes++;
                else if (l.Contains("\"src\":\"process\",\"kind\":\"exit\",\"lvl\":\"error\"")) crashes++;
            }
            if (lastRow != null && lastRow.Length >= 19
                && DateTime.TryParseExact(lastRow.Substring(0, 19), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t) && t > end) end = t;
            var lastEvent = lastEventLine != null ? Regex.Match(lastEventLine, "^\\{\"t\":\"([^\"]+)\"") : Match.Empty;
            if (lastEvent.Success && DateTime.TryParseExact(lastEvent.Groups[1].Value, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out t) && t > end) end = t;
            if (end == start)
                foreach (string f in new[] { metricsFile, eventsFile })
                    if (File.Exists(f) && File.GetLastWriteTime(f) > end) end = File.GetLastWriteTime(f);
            const string reason = "interrupted (the logger stopped without closing the session)";
            text = text.Substring(0, at) + "\"status\": \"interrupted\",\n  \"end\": " + Json.Esc(Fmt.Ts(end)) + ",\n  \"end_reason\": " + Json.Esc(reason)
                   + ",\n  \"duration_s\": " + Json.Value(Math.Round((end - start).TotalSeconds)) + "," + text.Substring(at + Recording.Length);
            try { File.WriteAllText(sj, text, new UTF8Encoding(false)); } catch (IOException) { return false; }   // no row twice: summary first

            string incidents = Path.Combine(dir, "incidents");
            var streamer = Regex.Match(text, "\"streamer\":\\{\"id\":\"([a-z]+)\"");
            var cells = new Dictionary<string, string>
            {
                { "id", id.Groups[1].Value }, { "start", Fmt.Ts(start) }, { "duration_min", Fmt.Num((end - start).TotalMinutes) }, { "end_reason", reason },
                { "streamer", streamer.Success ? streamer.Groups[1].Value : "" }, { "freeze_suspects", freezes.ToString() },
                { "incidents", (Directory.Exists(incidents) ? Directory.GetDirectories(incidents).Length : 0).ToString() },
                { "process_crashes", crashes.ToString() }
            };
            if (fpsN > 0) cells["fps_mean"] = Fmt.Num(fpsSum / fpsN);
            if (vrN > 0) cells["vr_fps_mean"] = Fmt.Num(vrSum / vrN);
            WriteIndexRow(dataDir, string.Join(",", IndexHeader.Select(h => { string c; return Csv(cells.TryGetValue(h, out c) ? c : ""); })));
            Log.Info("interrupted session closed: " + dir);
            return true;
        }

        static IEnumerable<string> ReadShared(string file)
        {
            if (!File.Exists(file)) yield break;
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(fs, Encoding.UTF8))
            {
                string l;
                while ((l = r.ReadLine()) != null) yield return l;
            }
        }

        /// <summary>A sessions.csv written by an older version has fewer columns: its header gets the new ones.</summary>
        static void UpgradeIndexHeader(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                string want = string.Join(",", IndexHeader), first = File.ReadLines(path, Encoding.UTF8).FirstOrDefault();
                if (first == null || first == want || !want.StartsWith(first + ",", StringComparison.Ordinal)) return;   // read it all only when it changes
                var lines = File.ReadAllLines(path, Encoding.UTF8);
                lines[0] = want;
                File.WriteAllLines(path, lines, new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        string Mean(string k) { List<float> l; return series.TryGetValue(k, out l) ? Fmt.Num(Stats.Mean(l)) : ""; }

        string Max(string k)
        {
            List<float> l;
            return series.TryGetValue(k, out l) && l.Count > 0 ? Fmt.Num(l.Max()) : "";
        }

        string P(string k, double p)
        {
            List<float> l;
            if (!series.TryGetValue(k, out l) || l.Count == 0) return "";
            var a = l.ToArray();
            Array.Sort(a);
            return Fmt.Num(Stats.Pct(a, p));
        }

        static string Csv(string s)
        {
            if (s == null) return "";
            return s.IndexOfAny(new[] { ',', '"', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
    }

    /// <summary>
    /// Where sessions live: one folder per day (sessions\yyyy-MM-dd, year first so the folders sort by date), holding one
    /// folder per session named after its start time (HH-mm-ss). A session's id stays yyyyMMdd_HHmmss (sessions.csv, viewer).
    /// </summary>
    internal static class SessionStore
    {
        const string IdFormat = "yyyyMMdd_HHmmss", DayFormat = "yyyy-MM-dd", TimeFormat = "HH-mm-ss";

        public static string Root(string dataDir) { return Path.Combine(dataDir, "sessions"); }

        public static string IdOf(DateTime start) { return start.ToString(IdFormat, CultureInfo.InvariantCulture); }

        static bool Parse(string s, string format, out DateTime t)
        {
            return DateTime.TryParseExact(s, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out t);
        }

        static string DayDir(string dataDir, DateTime t)
        {
            return Path.Combine(Root(dataDir), t.ToString(DayFormat, CultureInfo.InvariantCulture), t.ToString(TimeFormat, CultureInfo.InvariantCulture));
        }

        /// <summary>The folder of a session id (null when it is not one). A session not yet moved to its day folder is read where it is.</summary>
        public static string DirOf(string dataDir, string id)
        {
            DateTime t;
            if (id == null || !Parse(id, IdFormat, out t)) return null;
            string dir = DayDir(dataDir, t), flat = Path.Combine(Root(dataDir), id);
            return !Directory.Exists(dir) && Directory.Exists(flat) ? flat : dir;
        }

        /// <summary>Every session folder with its id, oldest first.</summary>
        public static List<KeyValuePair<string, string>> All(string dataDir)
        {
            var list = new List<KeyValuePair<string, string>>();
            string root = Root(dataDir);
            if (!Directory.Exists(root)) return list;
            foreach (string d in Directory.GetDirectories(root))
            {
                string name = Path.GetFileName(d);
                DateTime day, t;
                if (Parse(name, DayFormat, out day))
                {
                    foreach (string s in Directory.GetDirectories(d))
                        if (Parse(Path.GetFileName(s), TimeFormat, out t)) list.Add(new KeyValuePair<string, string>(IdOf(day.Date + t.TimeOfDay), s));
                }
                else if (Parse(name, IdFormat, out t)) list.Add(new KeyValuePair<string, string>(name, d));
            }
            return list.OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Moves the sessions of older versions (sessions\yyyyMMdd_HHmmss) into their day folder. A folder that cannot move
        /// (still open by an older logger) stays and is read where it is; the next start tries again. Returns a log line or null.
        /// </summary>
        public static string Migrate(string dataDir)
        {
            string root = Root(dataDir);
            if (!Directory.Exists(root)) return null;
            int moved = 0, left = 0;
            foreach (string d in Directory.GetDirectories(root))
            {
                DateTime t;
                if (!Parse(Path.GetFileName(d), IdFormat, out t)) continue;
                string dst = DayDir(dataDir, t);
                try
                {
                    if (Directory.Exists(dst)) { left++; continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(dst));
                    Directory.Move(d, dst);
                    moved++;
                }
                catch (Exception ex) { left++; Log.ErrorOnce("migrate:" + d, "could not move " + d + " to its day folder", ex); }
            }
            return moved + left == 0 ? null : "sessions moved to day folders: " + moved + (left > 0 ? ", left in place: " + left : "");
        }

        /// <summary>Deletes a session's day folder once it holds nothing more.</summary>
        public static void RemoveEmptyDay(string sessionDir)
        {
            try
            {
                string day = Path.GetDirectoryName(sessionDir);
                DateTime t;
                if (Parse(Path.GetFileName(day), DayFormat, out t) && Directory.Exists(day) && !Directory.EnumerateFileSystemEntries(day).Any())
                    Directory.Delete(day);
            }
            catch { }
        }
    }

    internal static class Retention
    {
        /// <summary>Disk budget and unfinished sessions. Only while nothing records: every session found is a finished or an interrupted one.</summary>
        public static void Run(string dataDir, int days, long maxMB)
        {
            if (!Directory.Exists(SessionStore.Root(dataDir))) return;
            var all = SessionStore.All(dataDir);   // oldest first
            var sizes = all.ToDictionary(p => p.Value, p => DirSize(p.Value));
            long total = sizes.Values.Sum();
            foreach (var p in all)
            {
                string d = p.Value;
                DateTime t;
                bool old = DateTime.TryParseExact(p.Key, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)
                           && (DateTime.Now - t).TotalDays > days;
                if (!old && total <= maxMB * 1048576L) continue;
                try { Directory.Delete(d, true); total -= sizes[d]; SessionStore.RemoveEmptyDay(d); Log.Info("retention: deleted " + d); }
                catch (Exception ex) { Log.ErrorOnce("ret:" + d, "retention delete failed", ex); }
            }
            // A session that was cut by a crash or a shutdown: its summary and sessions.csv row, and its raw logs compressed.
            foreach (var p in SessionStore.All(dataDir))
            {
                try { Session.CloseInterrupted(dataDir, p.Value); } catch (Exception ex) { Log.ErrorOnce("interrupted:" + p.Value, "closing an interrupted session failed", ex); }
                Session.CompressRaw(p.Value);
            }
            string bg = Path.Combine(dataDir, "background");
            if (Directory.Exists(bg))
                foreach (string f in Directory.GetFiles(bg, "events_*.jsonl"))
                    if ((DateTime.Now - File.GetLastWriteTime(f)).TotalDays > days) { try { File.Delete(f); } catch { } }
            // Incidents between sessions (a driver or hardware warning that repeats all day): the newest 100 within the days kept.
            string bgInc = Path.Combine(bg, "incidents");
            if (Directory.Exists(bgInc))
            {
                var inc = Directory.GetDirectories(bgInc).OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal).ToList();
                for (int i = 0; i < inc.Count; i++)
                    if (i >= 100 || (DateTime.Now - Directory.GetCreationTime(inc[i])).TotalDays > days)
                    {
                        try { Directory.Delete(inc[i], true); } catch (Exception ex) { Log.ErrorOnce("ret:" + inc[i], "retention delete failed", ex); }
                    }
            }
        }

        static long DirSize(string d)
        {
            try { return new DirectoryInfo(d).GetFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
            catch { return 0; }
        }
    }
}
