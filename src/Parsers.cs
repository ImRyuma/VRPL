using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace VRPerformanceLogger
{
    /// <summary>
    /// Turns log lines into per-second metrics (Core.Acc) and events (Core.Emit).
    /// Formats were taken from SteamVR 2.19 and VRChat logs, and from headset logcat (adb).
    /// </summary>
    internal static class Parsers
    {
        const RegexOptions O = RegexOptions.Compiled | RegexOptions.CultureInvariant;

        // Sat Nov 21 2026 05:48:19.480 [Info] - newlink: headset: NewLink app
        static readonly Regex SteamRx = new Regex(@"^(?<ts>\w{3} \w{3} \d{2} \d{4} \d{2}:\d{2}:\d{2}\.\d{3}) \[(?<lvl>[^\]]+)\] - (?<msg>.*)$", O);
        static readonly Regex SteamImportant = new Regex(@"(?i)\b(error|fail(ed|ure)?|lost|time[ds]? ?out|hitch|disconnect(ed)?|crash(ed)?|exception|not responding|dropp(ed|ing)|quit(ting)?|shut(ting)? ?down|restart(ing)?|hung|stall)", O);

        // 2026.11.21 05:48:45 Debug      -  [Behaviour] OnPlayerJoined <name>
        static readonly Regex VrcRx = new Regex(@"^(?<ts>\d{4}\.\d{2}\.\d{2} \d{2}:\d{2}:\d{2}) (?<lvl>\w+)\s+-\s+(?<msg>.*)$", O);
        static readonly Regex EnterRoomRx = new Regex(@"\[Behaviour\] Entering Room: (?<w>.+)$", O);
        // 2026.12.18 21:28:49 Debug      -  [AssetBundleDownloadManager] Download for avatar (Worn:0 Dist:8.57) (29.6 MB) started 0 seconds and completed 2 seconds after queueing.
        static readonly Regex AvatarDlRx = new Regex(@"\[AssetBundleDownloadManager\] Download for avatar \(.*?\) \((?<mb>[0-9.]+) MB\)", O);
        static readonly Regex JoinRx = new Regex(@"\[Behaviour\] Joining (?<w>wrld_[0-9a-fA-F-]+)", O);
        // 2026.11.21 06:12:03 Debug      -  VRCApplication: HandleApplicationQuit at 241.401
        static readonly Regex QuitRx = new Regex(@"(?i)ApplicationQuit|VRChat is quitting", O);

        static readonly Regex LogcatLvlRx = new Regex(@"^\S+ \S+\s+\d+\s+\d+ (?<lvl>[VDIWEF]) (?<tag>[^:]+?)\s*: (?<msg>.*)$", O);

        static readonly Regex Digits = new Regex(@"\d+", O);

        public static Core C;

        /// <summary>A short event kind from a message: its first words, numbers replaced by #.</summary>
        internal static string KindOf(string msg)
        {
            string s = Digits.Replace(msg, "#");
            int cut = 0, words = 0;
            for (; cut < s.Length && words < 4; cut++) if (s[cut] == ' ' || s[cut] == ',' || s[cut] == ':') words++;
            return Fmt.Trunc(s.Substring(0, cut).Trim(' ', ',', ':'), 60);
        }

        // ---------------------------------------------------------------- SteamVR (vrserver.txt, vrcompositor.txt)
        public static void SteamVr(LogSource s, string line)
        {
            var m = SteamRx.Match(line);
            if (!m.Success) return;
            string lvl = m.Groups["lvl"].Value, msg = m.Groups["msg"].Value;
            if (msg.EndsWith("without activate", StringComparison.Ordinal)) { C.Acc.Add("vrs_spam", 1); return; }
            bool important = lvl.StartsWith("Err", StringComparison.OrdinalIgnoreCase) || lvl.StartsWith("Warn", StringComparison.OrdinalIgnoreCase) || SteamImportant.IsMatch(msg);
            if (!important) return;
            // NewLink's driver ("newlink: [NewLink] ...") at error level, or saying it failed (only NewLink writes this prefix).
            if (msg.StartsWith("newlink:", StringComparison.Ordinal) && (lvl.StartsWith("Err", StringComparison.OrdinalIgnoreCase) || msg.IndexOf("fail", StringComparison.OrdinalIgnoreCase) >= 0))
                C.Acc.Add("drv_err", 1);
            C.Emit(s.Id, KindOf(msg), lvl.ToLowerInvariant(), msg, null, 10, m.Groups["ts"].Value);
        }

        public static bool SteamRaw(string line) { return !line.EndsWith("without activate", StringComparison.Ordinal); }

        // ---------------------------------------------------------------- Steam Link's SteamVR driver (driver_vrlink.txt, SteamVR's format)
        public static void SteamLink(LogSource s, string line)
        {
            var m = SteamRx.Match(line);
            if (!m.Success) return;
            string lvl = m.Groups["lvl"].Value, msg = m.Groups["msg"].Value;
            bool error = lvl.StartsWith("Err", StringComparison.OrdinalIgnoreCase);
            if (error) C.Acc.Add("drv_err", 1);
            if (!error && !lvl.StartsWith("Warn", StringComparison.OrdinalIgnoreCase) && !SteamImportant.IsMatch(msg)) return;
            C.Emit(s.Id, KindOf(msg), lvl.ToLowerInvariant(), msg, null, 10, m.Groups["ts"].Value);
        }

        // ---------------------------------------------------------------- VRChat (output_log_*.txt)
        public static void VrChat(LogSource s, string line)
        {
            var m = VrcRx.Match(line);
            if (!m.Success) return;
            string lvl = m.Groups["lvl"].Value, msg = m.Groups["msg"].Value, ts = m.Groups["ts"].Value;
            if (msg.Contains("[Behaviour] OnPlayerJoined ")) { C.SetState("vrc_players", Math.Max(0, C.GetState("vrc_players", 0)) + 1); return; }
            if (msg.Contains("[Behaviour] OnPlayerLeft ")) { C.SetState("vrc_players", Math.Max(0, C.GetState("vrc_players", 0) - 1)); return; }
            if (msg.Contains("[Behaviour] Avatar is Ready, Initializing")) { C.Acc.Add("vrc_avatar_loads", 1); return; }
            var dl = AvatarDlRx.Match(msg);
            if (dl.Success) { C.Acc.Add("vrc_avatar_dl_mb", double.Parse(dl.Groups["mb"].Value, CultureInfo.InvariantCulture)); return; }
            var w = EnterRoomRx.Match(msg);
            if (w.Success)
            {
                C.SetState("vrc_players", 0);
                C.OnWorld(w.Groups["w"].Value.Trim());
                C.Emit("vrchat", "world", "info", "Entering Room: " + w.Groups["w"].Value.Trim(), null, 60, ts);
                return;
            }
            var j = JoinRx.Match(msg);
            if (j.Success) { C.Emit("vrchat", "join_world", "info", j.Groups["w"].Value, null, 60, ts); return; }
            if (lvl == "Error" || lvl == "Exception" || lvl == "Assert")
            {
                C.Acc.Add("vrc_err", 1);
                if (!HasPlayerData(msg)) C.Emit("vrchat", "error", "error", Fmt.Trunc(msg, 300), null, 6, ts);
                return;
            }
            if (QuitRx.IsMatch(msg)) C.Emit("vrchat", "quit", "info", Fmt.Trunc(msg, 200), null, 10, ts);
        }

        /// <summary>Rebuilds the current world and player count from the VRChat log when recording starts mid-game.</summary>
        public static void ReplayVrChat(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            int players = 0;
            string world = null;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Contains("[Behaviour] Entering Room: "))
                {
                    var w = EnterRoomRx.Match(line);
                    if (w.Success) { world = w.Groups["w"].Value.Trim(); players = 0; }
                }
                else if (line.Contains("[Behaviour] OnPlayerJoined ")) players++;
                else if (line.Contains("[Behaviour] OnPlayerLeft ")) players = Math.Max(0, players - 1);
                else if (line.Contains("[Behaviour] OnLeftRoom")) { world = null; players = 0; }
            }
            if (world == null) return;
            C.SetState("vrc_players", players);
            C.OnWorld(world);
        }

        static bool HasPlayerData(string msg)
        {
            return msg.Contains("usr_") || msg.Contains("OnPlayer") || msg.Contains("displayName") || msg.Contains("player ");
        }

        // [Behaviour] lines are mostly about other players (joins, avatars by wearer, names): only these stay.
        static readonly string[] BehaviourKept = { "] Entering Room: ", "] Joining wrld_", "] Joining or Creating Room", "] OnLeftRoom", "] Finished entering world" };

        /// <summary>Keeps other players' names and IDs, and the headset serial, out of the raw copy.</summary>
        public static bool VrChatRaw(string line)
        {
            if (HasPlayerData(line) || line.Contains("[SteamVR]</b> Initialized")) return false;
            if (line.Contains("[Behaviour] ")) return BehaviourKept.Any(line.Contains);
            return !(line.Contains("Initialized player") || line.Contains("Restored player") || line.Contains("Configuring remote")
                     || line.Contains("Loading avatar for ") || line.Contains("Waiting for Properties for "));
        }

        // ---------------------------------------------------------------- Headset logcat over adb
        // Meta Quest runtime, once a second for the app in front (also OpenXR apps):
        // VrApi: FPS=72/72,Prd=45ms,Tear=0,Early=0,Stale=0,...,CPU4/GPU=2/2,1171/441MHz,...,Temp=32.2C/0.0C,...,GPU%=0.42,CPU%=0.15(W0.21),...
        static readonly Regex VrApiRx = new Regex(@"\bFPS=(?<fps>\d+)/(?<hz>\d+)", O);
        static readonly Regex VrApiField = new Regex(@"(?:^|[,\s])(?<k>Tear|Stale|Temp|GPU%|CPU%)=(?<v>-?[\d.]+)", O);
        static readonly Regex VrApiLevels = new Regex(@"CPU\d*/GPU=(?<c>\d+)/(?<g>\d+)", O);
        // VIVE: Wave SDK "VRMetric" lines and VIVE OpenXR "RENDER_ATW: [FPS] new texture:90.00"
        static readonly Regex ViveFpsRx = new Regex(@"(?:new texture:\s*|\bFPS\s*[=:]\s*)(?<fps>[\d.]+)", O | RegexOptions.IgnoreCase);
        // NewLink headset app: "stats: received 90, decoded 90, shown 89, replaced 0, decode 3.21 ms, slack ... ms, 81.2 Mb/s"
        static readonly Regex NewLinkStatsRx = new Regex(@"stats: received (?<r>\d+), decoded (?<d>\d+), shown (?<s>\d+), replaced \d+, decode (?<dec>[\d.]+) ms.*?, (?<mbps>[\d.]+) Mb/s", O);

        /// <summary>One logcat line from the headset: the active streamer's statistics, Meta VrApi, VIVE, NewLink app, warnings.</summary>
        public static void HmdLine(string line, StreamerSource streamer)
        {
            if (streamer != null && streamer.HmdLine(line)) return;
            if (HmdRuntimeLine(line)) return;
            var m = LogcatLvlRx.Match(line);
            if (m.Success && (m.Groups["lvl"].Value == "E" || m.Groups["lvl"].Value == "F" || m.Groups["lvl"].Value == "W"))
                C.Emit("hmd", KindOf(m.Groups["msg"].Value), m.Groups["lvl"].Value == "W" ? "warning" : "error", Fmt.Trunc(m.Groups["msg"].Value, 500), m.Groups["tag"].Value, 10, null);
        }

        /// <summary>Frame statistics of the headset runtimes and of the NewLink app; true when the line was one of them.</summary>
        static bool HmdRuntimeLine(string line)
        {
            if (line.IndexOf("VrApi", StringComparison.Ordinal) >= 0)
            {
                var f = VrApiRx.Match(line);
                if (!f.Success) return false;
                C.Acc.Set("hmd_app_fps", double.Parse(f.Groups["fps"].Value));
                foreach (Match m in VrApiField.Matches(line))
                {
                    double v;
                    if (!double.TryParse(m.Groups["v"].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v)) continue;
                    switch (m.Groups["k"].Value)
                    {
                        case "Tear": C.Acc.Add("hmd_tear", v); break;
                        case "Stale": C.Acc.Add("hmd_stale", v); break;
                        case "Temp": if (v > 0) C.SetFresh("hmd_temp_c", v); break;
                        case "GPU%": C.Acc.Set("hmd_gpu_pct", v <= 1.5 ? v * 100 : v); break;
                        case "CPU%": C.Acc.Set("hmd_cpu_pct", v <= 1.5 ? v * 100 : v); break;
                    }
                }
                var lv = VrApiLevels.Match(line);
                if (lv.Success) { C.SetFresh("hmd_cpu_lvl", double.Parse(lv.Groups["c"].Value)); C.SetFresh("hmd_gpu_lvl", double.Parse(lv.Groups["g"].Value)); }
                return true;
            }
            if (line.IndexOf("VRMetric", StringComparison.Ordinal) >= 0 || line.IndexOf("RENDER_ATW", StringComparison.Ordinal) >= 0)
            {
                var f = ViveFpsRx.Match(line);
                if (!f.Success) return false;
                C.Acc.Set("hmd_app_fps", Fmt.ParseD(f.Groups["fps"].Value));
                return true;
            }
            if (line.IndexOf("NewLink", StringComparison.Ordinal) >= 0)
            {
                var f = NewLinkStatsRx.Match(line);
                if (!f.Success) return false;
                C.Acc.Set("hmd_fps", double.Parse(f.Groups["s"].Value));
                C.Acc.Set("hmd_decode_ms", Fmt.ParseD(f.Groups["dec"].Value));
                C.Acc.Set("hmd_kbps", Fmt.ParseD(f.Groups["mbps"].Value) * 1000);
                return true;
            }
            return false;
        }

    }
}
