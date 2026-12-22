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
            if (msg.Contains("ReleaseSync FAILED")) return;   // follows the AcquireSync failure, already told
            bool important = lvl.StartsWith("Err", StringComparison.OrdinalIgnoreCase) || lvl.StartsWith("Warn", StringComparison.OrdinalIgnoreCase) || SteamImportant.IsMatch(msg)
                || msg.StartsWith("newlink: [NewLink] network slower", StringComparison.Ordinal);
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
            lastLine = LogTime(ts);
            if (TrackAvatar(msg, ts)) return;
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
                if (!HasPlayerData(msg) && !NamesPlayer(line)) C.Emit("vrchat", KindOf(msg), "error", Fmt.Trunc(msg, 300), null, 2, ts);   // per kind: one that repeats must not hide the others
                return;
            }
            if (QuitRx.IsMatch(msg)) { lastQuit = LogTime(ts); C.Emit("vrchat", "quit", "info", Fmt.Trunc(msg, 200), null, 10, ts); }
        }

        // ---------------------------------------------------------------- VRChat avatars, for the crash report
        // 2026.11.21 20:50:12 Debug      -  [Behaviour] Switching <player> to avatar <avatar>
        // 2026.11.21 20:50:13 Debug      -  [AssetBundleDownloadManager] Starting download of Avatar @ 117 MB, 0 still queued.
        // 2026.11.21 20:50:13 Debug      -  [AssetBundleDownloadManager] [112] Unpacking Avatar (<avatar> by <author>)
        // 2026.11.21 20:50:16 Debug      -  [Behaviour] Avatar has 1 colliders. These will add an additional performance cost ...
        // 2026.11.21 20:50:16 Debug      -  [Behaviour] CacheComponents: ParticleSystems 9, AudioSources 7
        static readonly Regex SwitchRx = new Regex(@"^\[Behaviour\] Switching (?<p>.+) to avatar (?<a>.+)$", O);
        static readonly Regex StartDlRx = new Regex(@"^\[AssetBundleDownloadManager\] Starting download of Avatar @ (?<mb>[0-9.]+) MB", O);
        static readonly Regex UnpackRx = new Regex(@"^\[AssetBundleDownloadManager\] \[\d+\] Unpacking Avatar \((?<a>.+) by (?<u>.+)\)\s*$", O);
        static readonly Regex CollidersRx = new Regex(@"^\[Behaviour\] Avatar has (?<n>\d+) colliders", O);
        static readonly Regex ComponentsRx = new Regex(@"^\[Behaviour\] CacheComponents: ParticleSystems (?<p>\d+), AudioSources (?<a>\d+)", O);

        sealed class AvatarLoad
        {
            public DateTime Time;
            public string Avatar, Author, Wearer;
            public double Mb = double.NaN;
            public int Particles = -1, Audio = -1, Colliders = -1;
            public bool Built;   // VRChat finished building it (its figures were logged)
        }

        static readonly List<AvatarLoad> avatarLoads = new List<AvatarLoad>();       // the last 30, oldest first
        static readonly Dictionary<string, string> wearerOf = new Dictionary<string, string>();   // avatar name -> last player who put it on
        static readonly List<AvatarLoad> switches = new List<AvatarLoad>();          // the last 30 avatar changes (no author, never built)
        static readonly List<DateTime> standIns = new List<DateTime>();             // stand-ins shown while a player joins or changes
        static double downloadMb = double.NaN;
        static DateTime downloadAt;
        static int colliders = -1;
        static DateTime lastQuit = DateTime.MinValue, lastLine = DateTime.MinValue;

        static DateTime LogTime(string ts)
        {
            DateTime t;
            return DateTime.TryParseExact(ts, "yyyy.MM.dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t) ? t : DateTime.Now;
        }

        /// <summary>Follows each avatar VRChat loads: who wears it, its download size and what VRChat counted in it.</summary>
        static bool TrackAvatar(string msg, string ts)
        {
            if (!msg.StartsWith("[Behaviour] ", StringComparison.Ordinal) && !msg.StartsWith("[AssetBundleDownloadManager] ", StringComparison.Ordinal)) return false;
            Match x;
            if ((x = SwitchRx.Match(msg)).Success)
            {
                if (wearerOf.Count > 500) wearerOf.Clear();
                string a = x.Groups["a"].Value.Trim(), p = x.Groups["p"].Value.Trim();
                wearerOf[a] = p;
                var t = LogTime(ts);
                switches.Add(new AvatarLoad { Time = t, Avatar = a, Wearer = p });
                if (switches.Count > 30) switches.RemoveAt(0);
                standIns.Add(t);
                return true;
            }
            if (msg.StartsWith("[Behaviour] Loading avatar for ", StringComparison.Ordinal)) { standIns.Add(LogTime(ts)); return true; }
            if ((x = StartDlRx.Match(msg)).Success) { downloadMb = Fmt.ParseD(x.Groups["mb"].Value); downloadAt = LogTime(ts); return true; }
            if ((x = UnpackRx.Match(msg)).Success)
            {
                string a = x.Groups["a"].Value.Trim(), w;
                var t = LogTime(ts);
                // The download started just before belongs to it; an avatar already on disk has none.
                bool sized = !double.IsNaN(downloadMb) && (t - downloadAt).TotalSeconds <= 30;
                avatarLoads.Add(new AvatarLoad { Time = t, Avatar = a, Author = x.Groups["u"].Value.Trim(), Wearer = wearerOf.TryGetValue(a, out w) ? w : null, Mb = sized ? downloadMb : double.NaN });
                downloadMb = double.NaN;
                if (avatarLoads.Count > 30) avatarLoads.RemoveAt(0);
                return true;
            }
            if ((x = CollidersRx.Match(msg)).Success) { colliders = int.Parse(x.Groups["n"].Value); return true; }
            if ((x = ComponentsRx.Match(msg)).Success)
            {
                // A stand-in is built within a second of the join or change that shows it; the real avatar a few seconds after
                // its unpacking, in order. Colliders are only logged for real avatars. (Checked on real logs: about 9 in 10.)
                var t = LogTime(ts);
                standIns.RemoveAll(s => (t - s).TotalSeconds > 1 || s > t);   // older lines, or a newer log seen before (clock change)
                if (colliders < 0 && standIns.Count > 0) { standIns.RemoveAt(0); return true; }
                var load = avatarLoads.FirstOrDefault(l => !l.Built && l.Time <= t && (t - l.Time).TotalSeconds <= 30);
                if (load != null)
                {
                    load.Built = true;
                    load.Particles = int.Parse(x.Groups["p"].Value);
                    load.Audio = int.Parse(x.Groups["a"].Value);
                    load.Colliders = colliders;
                }
                colliders = -1;
                return true;
            }
            return false;
        }

        /// <summary>True when VRChat wrote its normal quit line since that time (a closing, not a crash).</summary>
        public static bool VrChatQuitSince(DateTime t) { return lastQuit >= t; }

        /// <summary>
        /// After VRChat crashed or closed without quitting: an event naming the avatars loaded in the 2 minutes before, the
        /// one still being built first (VRChat stopped while building it), then the most recent, and the avatar changes of the
        /// last 30 s (an avatar already in memory is not unpacked again). Author and wearer included: what the user needs to
        /// block or report a crasher. Returns the message, null when no avatar was loaded or changed then.
        /// </summary>
        public static string ReportAvatarSuspects(DateTime exit, string how)
        {
            // VRChat writes all the time: after a hang, what counts is when it went silent, not when it was closed.
            double silent = (exit - lastLine).TotalSeconds;
            if (silent > 10 && silent < 600) exit = lastLine;
            Func<AvatarLoad, bool> building = l => !l.Built && (exit - l.Time).TotalSeconds <= 30;   // older: built, its figures were not recognised
            Func<AvatarLoad, string> ago = l => Fmt.Num(Math.Max(0, Math.Round((exit - l.Time).TotalSeconds))) + " s before";
            var recent = avatarLoads.Where(l => l.Time >= exit.AddSeconds(-120) && l.Time <= exit.AddSeconds(5))
                .OrderByDescending(building).ThenByDescending(l => l.Time).Take(3).ToList();
            var changes = switches.Where(l => l.Time >= exit.AddSeconds(-30) && l.Time <= exit.AddSeconds(5) && !recent.Any(r => r.Avatar == l.Avatar))
                .OrderByDescending(l => l.Time).Take(3).ToList();
            if (recent.Count == 0 && changes.Count == 0)
            {
                C.Emit("vrchat", "avatar_suspect", "info", "VRChat " + how + "; no avatar was loaded in the 2 minutes before, an avatar is an unlikely cause",
                       null, 10, null, "how", how, "suspects", new List<object>());
                return null;
            }
            Func<AvatarLoad, string> describe = l =>
            {
                var facts = new List<string>();
                if (!double.IsNaN(l.Mb)) facts.Add(Fmt.Num(l.Mb) + " MB");
                if (l.Built) facts.Add(l.Particles + " particle systems, " + l.Audio + " audio sources" + (l.Colliders >= 0 ? ", " + l.Colliders + " colliders" : ""));
                else if (building(l)) facts.Add("still being built");
                return "\"" + l.Avatar + "\" by " + l.Author + (l.Wearer != null ? ", worn by " + l.Wearer : "") + ", loaded " + ago(l) + (facts.Count > 0 ? " (" + string.Join(", ", facts) + ")" : "");
            };
            Func<AvatarLoad, string> change = l => l.Wearer + " put on \"" + l.Avatar + "\" " + ago(l);
            var parts = new List<string>();
            if (recent.Count > 0) parts.Add("Avatar " + describe(recent[0]));
            parts.Add("VRChat " + how);
            if (recent.Count > 1) parts.Add("Also loaded: " + string.Join("; ", recent.Skip(1).Select(describe)));
            if (changes.Count > 0) parts.Add("Avatar changes: " + string.Join("; ", changes.Select(change)));
            if (recent.Count == 0) parts.Reverse();   // the changes first: they are the suspects then
            string msg = string.Join(". ", parts);
            C.Emit("vrchat", "avatar_suspect", "warning", msg, null, 10, null, "how", how,
                "suspects", recent.Select(l => (object)new JsonRaw(Json.Obj(
                    "avatar", l.Avatar, "author", l.Author, "wearer", l.Wearer, "seconds_before", Math.Round((exit - l.Time).TotalSeconds),
                    "download_mb", l.Mb, "built", l.Built, "particle_systems", l.Built ? (object)l.Particles : null,
                    "audio_sources", l.Built ? (object)l.Audio : null, "colliders", l.Colliders >= 0 ? (object)l.Colliders : null))).ToList(),
                "changes", changes.Select(l => (object)new JsonRaw(Json.Obj("avatar", l.Avatar, "wearer", l.Wearer,
                    "seconds_before", Math.Round((exit - l.Time).TotalSeconds)))).ToList());
            return msg;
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

        // Names of the players met: worlds and VRChat print them in any kind of line.
        static readonly HashSet<string> players = new HashSet<string>();
        static readonly Regex JoinedRx = new Regex(@"\[Behaviour\] OnPlayerJoined (?<n>.+?)(?: \(usr_[0-9a-fA-F-]+\))?\s*$", O);

        /// <summary>Learns who is in the instance from a VRChat log text.</summary>
        public static void LearnPlayers(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            foreach (string l in text.Split('\n')) LearnPlayer(l);
        }

        static void LearnPlayer(string line)
        {
            if (!line.Contains("OnPlayerJoined ")) return;
            var m = JoinedRx.Match(line);
            if (!m.Success) return;
            if (players.Count > 2000) players.Clear();
            players.Add(m.Groups["n"].Value);
        }

        /// <summary>The message of the line holds a known player's name as a whole word.</summary>
        static bool NamesPlayer(string line)
        {
            int from = Math.Max(0, line.IndexOf(" -  ", StringComparison.Ordinal));
            foreach (string n in players)
                for (int i = line.IndexOf(n, from, StringComparison.Ordinal); i >= 0; i = line.IndexOf(n, i + 1, StringComparison.Ordinal))
                {
                    int end = i + n.Length;
                    if ((i == 0 || !char.IsLetterOrDigit(line[i - 1])) && (end >= line.Length || !char.IsLetterOrDigit(line[end]))) return true;
                }
            return false;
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
            LearnPlayer(line);
            if (HasPlayerData(line) || line.Contains("[SteamVR]</b> Initialized") || line.Contains("] Unpacking Avatar (")) return false;
            if (line.Contains("[Behaviour] ")) return BehaviourKept.Any(line.Contains);   // world names stay, even with a player's name in them
            if (NamesPlayer(line)) return false;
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
