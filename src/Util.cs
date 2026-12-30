using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace VRPerformanceLogger
{
    internal sealed class JsonRaw
    {
        public readonly string Text;
        public JsonRaw(string text) { Text = text; }
    }

    /// <summary>Minimal JSON writer (no dependency) plus a reader based on JavaScriptSerializer.</summary>
    internal static class Json
    {
        public static string Esc(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 8);
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        /// <summary>The fields of Obj(kv) without the braces, to append to another object.</summary>
        public static string Fields(params object[] kv) { string o = Obj(kv); return o.Substring(1, o.Length - 2); }

        /// <summary>{"k":v,...} from alternating keys and values; null values are skipped.</summary>
        public static string Obj(params object[] kv)
        {
            var sb = new StringBuilder();
            sb.Append('{');
            bool first = true;
            for (int i = 0; i + 1 < kv.Length; i += 2)
            {
                if (kv[i + 1] == null) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append(Esc((string)kv[i])).Append(':').Append(Value(kv[i + 1]));
            }
            sb.Append('}');
            return sb.ToString();
        }

        public static string Value(object v)
        {
            if (v == null) return "null";
            var raw = v as JsonRaw;
            if (raw != null) return raw.Text;
            var s = v as string;
            if (s != null) return Esc(s);
            if (v is bool) return (bool)v ? "true" : "false";
            if (v is double)
            {
                double d = (double)v;
                if (double.IsNaN(d) || double.IsInfinity(d)) return "null";
                return d.ToString("0.###", CultureInfo.InvariantCulture);
            }
            if (v is float) return Value((double)(float)v);
            var dict = v as IDictionary;
            if (dict != null)
            {
                var sb = new StringBuilder("{");
                bool first = true;
                foreach (DictionaryEntry e in dict)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(Esc(Convert.ToString(e.Key, CultureInfo.InvariantCulture))).Append(':').Append(Value(e.Value));
                }
                return sb.Append('}').ToString();
            }
            var list = v as IEnumerable;
            if (list != null)
            {
                var sb = new StringBuilder("[");
                bool first = true;
                foreach (object o in list)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(Value(o));
                }
                return sb.Append(']').ToString();
            }
            var f = v as IFormattable;
            if (f != null) return f.ToString(null, CultureInfo.InvariantCulture);
            return Esc(v.ToString());
        }

        /// <summary>Parses JSON and flattens it to "a.b.c" = "value" pairs (arrays use [i]).</summary>
        public static SortedDictionary<string, string> Flatten(string text)
        {
            var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 64 * 1024 * 1024;
            object root = ser.DeserializeObject(text);
            FlattenInto(root, "", result);
            return result;
        }

        static void FlattenInto(object o, string prefix, SortedDictionary<string, string> result)
        {
            var dict = o as IDictionary<string, object>;
            if (dict != null)
            {
                foreach (var kv in dict) FlattenInto(kv.Value, prefix.Length == 0 ? kv.Key : prefix + "." + kv.Key, result);
                return;
            }
            var arr = o as object[];
            if (arr != null)
            {
                for (int i = 0; i < arr.Length; i++) FlattenInto(arr[i], prefix + "[" + i + "]", result);
                return;
            }
            if (o == null) { result[prefix] = "null"; return; }
            if (o is bool) { result[prefix] = (bool)o ? "true" : "false"; return; }
            var fmt = o as IFormattable;
            result[prefix] = fmt != null ? fmt.ToString(null, CultureInfo.InvariantCulture) : o.ToString();
        }
    }

    internal static class Fmt
    {
        public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static string Ts(DateTime t) { return t.ToString("yyyy-MM-dd HH:mm:ss.fff", Inv); }

        public static string Num(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "";
            return v.ToString("0.##", Inv);
        }

        public static string Trunc(string s, int max)
        {
            if (s == null) return null;
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }

        public static string SafeName(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return sb.ToString();
        }

        public static double ParseD(string s)
        {
            double d;
            return double.TryParse(s, NumberStyles.Float, Inv, out d) ? d : double.NaN;
        }

        public static bool TryD(string s, out double d) { return double.TryParse(s, NumberStyles.Float, Inv, out d); }

        public static long EpochMs(DateTime local)
        {
            return (long)(local.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }
    }

    /// <summary>The logger's own log (data dir\logger.log).</summary>
    internal static class Log
    {
        static readonly object Lock = new object();
        static readonly Dictionary<string, DateTime> lastByKey = new Dictionary<string, DateTime>();
        static string path;
        public static bool ToConsole;

        public static void Init(string dir, string file = "logger.log")
        {
            path = Path.Combine(dir, file);
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 5 * 1024 * 1024)
                {
                    File.Copy(path, path + ".1", true);
                    File.Delete(path);
                }
            }
            catch { }
        }

        public static void Info(string msg) { Write("INFO", msg); }
        public static void Warn(string msg) { Write("WARN", msg); }
        public static void Error(string msg, Exception ex) { Write("ERROR", ex == null ? msg : msg + ": " + ex); }

        /// <summary>Logs a recurring error at most once every 10 minutes per key.</summary>
        public static void ErrorOnce(string key, string msg, Exception ex)
        {
            lock (Lock)
            {
                DateTime last;
                if (lastByKey.TryGetValue(key, out last) && (DateTime.UtcNow - last).TotalMinutes < 10) return;
                lastByKey[key] = DateTime.UtcNow;
            }
            Error(msg, ex);
        }

        static void Write(string level, string msg)
        {
            string line = Fmt.Ts(DateTime.Now) + " [" + level + "] " + msg;
            lock (Lock)
            {
                try { if (path != null) File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8); }
                catch { }
            }
            if (ToConsole) { try { Console.WriteLine(line); } catch { } }
        }
    }

    /// <summary>Settings read from config.ini next to the executable ("key = value", # comments).</summary>
    internal sealed class Config
    {
        public string DataDir = Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\VRPerformanceLogger");
        public string HeadsetIp = "auto";
        public int PingHz = 1;
        public string Hotkey = "Ctrl+Alt+M";
        public int RetentionDays = 120;
        public long MaxTotalMB = 8000;
        public string Adb = "auto";
        public string AdbPath = @"C:\Program Files\platform-tools\adb.exe";
        public bool AdbWifi = true;
        public int SessionEndGraceSec = 20;
        public int SampleSec = 1;
        /// <summary>What is collected: essential | standard | full | custom, and the items of custom (Measures).</summary>
        public string Collect = "full";
        public string[] CollectItems = Measures.Items.Select(i => i.Id).ToArray();
        /// <summary>auto | newlink | pico | alvr | vd | steamlink | none (StreamerRegistry).</summary>
        public string Streamer = "auto";
        /// <summary>auto | off: SteamVR's frame timing through OpenVR (OpenVrBaseline).</summary>
        public string OpenVr = "auto";
        /// <summary>ALVR dashboard's web server port (ALVR's connection.web_server_port).</summary>
        public int AlvrPort = 8082;
        // Processes whose start and exit are recorded: SteamVR, VRChat, common VR tools and the supported streamers.
        public string[] Watch =
        {
            "vrserver", "vrcompositor", "vrmonitor", "vrdashboard", "vrwebhelper", "vrstartup", "VRChat",
            "VRCFaceTracking", "MagicChatbox", "AdvancedSettings", "obs64", "Streamlabs OBS", "NVIDIA Overlay",
            "NewLink", "newlink_desktop",
            "PICO Connect", "ps_server", "ps_service_launcher", "pico_setting",
            "ALVR Dashboard", "alvr_dashboard", "ALVR Launcher",
            "VirtualDesktop.Streamer", "VirtualDesktop.Service"
        };

        /// <summary>Who starts and stops the logger: empty when installed on its own, "NewLink" when NewLink bundles it.</summary>
        public string ManagedBy = "";
        /// <summary>Interface language: auto | en | fr | de | es | it | pt-BR | ru | ja | ko | zh-CN (Texts).</summary>
        public string Language = "auto";

        /// <summary>Keys the window changes. They are saved to user.ini in the data folder and win over config.ini.</summary>
        public static readonly string[] UserKeys = { "streamer", "sample_sec", "language", "collect", "collect_items" };

        public static Config Load(string file)
        {
            var c = new Config();
            c.Read(file, null);
            return c;
        }

        /// <summary>The window's settings file, in the data folder (read after config.ini).</summary>
        public string UserFile { get { return Path.Combine(DataDir, "user.ini"); } }

        public void LoadUser() { Read(UserFile, UserKeys); }

        /// <summary>Only what is collected: the window writes it there, and so may another program (NewLink) while the logger runs.</summary>
        public void LoadCollect() { Read(UserFile, new[] { "collect", "collect_items" }); }

        public string CollectKey { get { return Collect == "custom" ? "custom:" + string.Join(",", CollectItems) : Collect; } }

        /// <summary>Writes the window's settings to user.ini in one step.</summary>
        public void SaveUser()
        {
            var sb = new StringBuilder("# Written by the VR Performance Logger window. These keys win over config.ini.\r\n");
            sb.Append("streamer = ").Append(Streamer).Append("\r\n");
            sb.Append("sample_sec = ").Append(SampleSec).Append("\r\n");
            sb.Append("language = ").Append(Language).Append("\r\n");
            sb.Append("collect = ").Append(Collect).Append("\r\n");
            sb.Append("collect_items = ").Append(string.Join(", ", CollectItems)).Append("\r\n");
            Directory.CreateDirectory(DataDir);
            string tmp = UserFile + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            if (File.Exists(UserFile)) File.Replace(tmp, UserFile, null); else File.Move(tmp, UserFile);
        }

        void Read(string file, string[] only)
        {
            var c = this;
            if (!File.Exists(file)) return;
            foreach (string raw in File.ReadAllLines(file))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                string v = line.Substring(eq + 1).Trim();
                int hash = v.IndexOf(" #", StringComparison.Ordinal);
                if (hash >= 0) v = v.Substring(0, hash).Trim();
                v = Environment.ExpandEnvironmentVariables(v);
                if (only != null && !only.Contains(k)) continue;
                int n;
                switch (k)
                {
                    case "managed_by": c.ManagedBy = v; break;
                    case "language":
                        c.Language = Texts.Languages.FirstOrDefault(l => l.Equals(v, StringComparison.OrdinalIgnoreCase)) ?? "auto";
                        break;
                    case "data_dir": if (v.Length > 0) c.DataDir = v; break;
                    case "headset_ip": c.HeadsetIp = v; break;
                    case "ping_hz": if (int.TryParse(v, out n)) c.PingHz = Math.Max(0, Math.Min(10, n)); break;
                    case "hotkey": c.Hotkey = v; break;
                    case "retention_days": if (int.TryParse(v, out n)) c.RetentionDays = n > 0 ? n : int.MaxValue; break;   // 0 = no limit
                    case "max_total_mb": if (int.TryParse(v, out n)) c.MaxTotalMB = n > 0 ? n : int.MaxValue; break;
                    case "adb": c.Adb = v.ToLowerInvariant(); break;
                    case "adb_path": c.AdbPath = v; break;
                    case "adb_wifi": c.AdbWifi = v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("yes", StringComparison.OrdinalIgnoreCase); break;
                    case "session_end_grace_sec": if (int.TryParse(v, out n)) c.SessionEndGraceSec = n; break;
                    case "sample_sec": if (int.TryParse(v, out n)) c.SampleSec = Math.Max(1, Math.Min(30, n)); break;
                    case "streamer":
                        string sv = v.ToLowerInvariant();
                        if (StreamerRegistry.Ids.Contains(sv)) c.Streamer = sv;
                        else Log.Warn("config.ini: unknown streamer \"" + v + "\", using auto");
                        break;
                    case "collect":
                        if (Measures.Modes.Contains(v.ToLowerInvariant())) c.Collect = v.ToLowerInvariant();
                        else Log.Warn("unknown collect \"" + v + "\", using " + c.Collect);
                        break;
                    case "collect_items": c.CollectItems = v.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray(); break;
                    case "openvr": c.OpenVr = v.ToLowerInvariant() == "off" ? "off" : "auto"; break;
                    case "alvr_port": if (int.TryParse(v, out n) && n > 0 && n < 65536) c.AlvrPort = n; break;
                    case "watch":
                        c.Watch = v.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
                        break;
                }
            }
        }
    }

    /// <summary>Per-key event budget per minute; counts what it drops so the next event can report it.</summary>
    internal sealed class RateLimiter
    {
        sealed class Bucket { public long WindowStart; public int Count; public int Suppressed; }
        readonly Dictionary<string, Bucket> buckets = new Dictionary<string, Bucket>();

        public bool Allow(string key, int perMinute, long nowMs, out int suppressed)
        {
            lock (buckets)
            {
                Bucket b;
                if (!buckets.TryGetValue(key, out b))
                {
                    // Keys come from log text: over days of tray uptime, forget the idle ones that owe no count.
                    if (buckets.Count >= 1000)
                        foreach (var k in buckets.Where(kv => nowMs - kv.Value.WindowStart >= 120000 && kv.Value.Suppressed == 0).Select(kv => kv.Key).ToList())
                            buckets.Remove(k);
                    b = new Bucket { WindowStart = nowMs };
                    buckets[key] = b;
                }
                if (nowMs - b.WindowStart >= 60000) { b.WindowStart = nowMs; b.Count = 0; }
                if (b.Count < perMinute)
                {
                    b.Count++;
                    suppressed = b.Suppressed;
                    b.Suppressed = 0;
                    return true;
                }
                b.Suppressed++;
                suppressed = 0;
                return false;
            }
        }
    }

    /// <summary>Per-second metric accumulator shared by the log parsers and the headset collector.</summary>
    internal sealed class Acc
    {
        readonly Dictionary<string, double> vals = new Dictionary<string, double>();
        readonly Dictionary<string, int> counts = new Dictionary<string, int>();
        readonly object lk = new object();

        public void Set(string k, double v) { if (double.IsNaN(v)) return; lock (lk) vals[k] = v; }

        public void Max(string k, double v)
        {
            if (double.IsNaN(v)) return;
            lock (lk) { double o; if (!vals.TryGetValue(k, out o) || v > o) vals[k] = v; }
        }

        public void Add(string k, double v)
        {
            lock (lk) { double o; vals.TryGetValue(k, out o); vals[k] = o + v; }
        }

        public void Avg(string k, double v)
        {
            if (double.IsNaN(v)) return;
            lock (lk)
            {
                double o; vals.TryGetValue(k, out o); vals[k] = o + v;
                int c; counts.TryGetValue(k, out c); counts[k] = c + 1;
            }
        }

        public void DrainInto(Dictionary<string, double> row)
        {
            lock (lk)
            {
                foreach (var kv in vals)
                {
                    int c;
                    row[kv.Key] = counts.TryGetValue(kv.Key, out c) && c > 0 ? kv.Value / c : kv.Value;
                }
                vals.Clear();
                counts.Clear();
            }
        }
    }

    internal static class ExitCodes
    {
        public static string Hex(long? code)
        {
            return code.HasValue ? "0x" + ((uint)code.Value).ToString("X8") : null;
        }

        public static bool IsCrash(long? code)
        {
            if (!code.HasValue) return false;
            uint c = (uint)code.Value;
            if (c == 0xC000013A) return false; // Ctrl+C / console closed
            return (c & 0xF0000000) == 0xC0000000 || c == 0x80000003 || (c & 0xFF000000) == 0xE0000000;
        }

        public static string Describe(long? code)
        {
            if (!code.HasValue) return "unknown (process could not be opened)";
            uint c = (uint)code.Value;
            switch (c)
            {
                case 0: return "normal exit";
                case 1: return "exit code 1 (error, or killed)";
                case 0xFFFFFFFF: return "exit code -1 (error, or killed)";
                case 0xCFFFFFFF: return "hung, closed by Windows";
                case 0xC0000005: return "access violation (crash)";
                case 0xC0000409: return "fail-fast / stack buffer overrun (crash)";
                case 0xC0000374: return "heap corruption (crash)";
                case 0xC00000FD: return "stack overflow (crash)";
                case 0xC0000017: return "out of memory (crash)";
                case 0xC000001D: return "illegal instruction (crash)";
                case 0xC0000142: return "DLL initialization failed";
                case 0xC000013A: return "Ctrl+C or console closed";
                case 0x80000003: return "breakpoint / assertion (crash)";
                case 0xE06D7363: return "unhandled C++ exception (crash)";
                case 0xE0434352: return "unhandled .NET exception (crash)";
                case 0x40010004: return "terminated by the system or a debugger";
                case 0x8007000E: return "out of memory";
            }
            if ((c & 0xF0000000) == 0xC0000000) return "NTSTATUS error (likely crash)";
            return "exit code " + c.ToString(Fmt.Inv);
        }
    }

    internal static class Stats
    {
        /// <summary>count, mean, p5, p50, p95, max of a series (nulls when empty).</summary>
        public static string Summary(List<float> v)
        {
            if (v == null || v.Count == 0) return null;
            var s = v.ToArray();
            Array.Sort(s);
            double sum = 0;
            foreach (float x in s) sum += x;
            return Json.Obj("n", s.Length, "mean", sum / s.Length, "p5", Pct(s, 5), "p50", Pct(s, 50), "p95", Pct(s, 95), "max", (double)s[s.Length - 1]);
        }

        public static double Pct(float[] sorted, double p)
        {
            if (sorted.Length == 0) return double.NaN;
            double idx = p / 100.0 * (sorted.Length - 1);
            int lo = (int)Math.Floor(idx), hi = (int)Math.Ceiling(idx);
            return sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
        }

        public static double Mean(List<float> v)
        {
            if (v == null || v.Count == 0) return double.NaN;
            double sum = 0;
            foreach (float x in v) sum += x;
            return sum / v.Count;
        }

        public static double Median(IEnumerable<double> values)
        {
            var a = values.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToArray();
            if (a.Length == 0) return double.NaN;
            return a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2;
        }
    }
}

namespace VRPerformanceLogger
{
    /// <summary>The logger was called "VR Session Logger" before: its sessions move to the new data folder.</summary>
    internal static class Legacy
    {
        public static readonly string OldDataDir = Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\VRSessionLogger");
        public static readonly string DefaultDataDir = Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\VRPerformanceLogger");

        /// <summary>
        /// Moves what the old folder holds into dataDir (only when dataDir is the default one), entry by entry, without
        /// replacing anything already there. Returns a line for the log, or null when there was nothing to move.
        /// </summary>
        public static string MoveOldData(string dataDir)
        {
            try
            {
                if (!string.Equals(Path.GetFullPath(dataDir).TrimEnd(Path.DirectorySeparatorChar), DefaultDataDir.TrimEnd(Path.DirectorySeparatorChar),StringComparison.OrdinalIgnoreCase)) return null;
                if (!Directory.Exists(OldDataDir)) return null;
                Directory.CreateDirectory(dataDir);
                int moved = 0, kept = 0;
                foreach (string src in Directory.GetFileSystemEntries(OldDataDir))
                {
                    string name = Path.GetFileName(src), dst = Path.Combine(dataDir, name);
                    try
                    {
                        if (name.Equals("sessions", StringComparison.OrdinalIgnoreCase) && Directory.Exists(dst))
                        {
                            // NewLink may have made the new folder first: merge the session folders one by one.
                            foreach (string s in Directory.GetDirectories(src))
                            {
                                string d = Path.Combine(dst, Path.GetFileName(s));
                                if (Directory.Exists(d)) kept++; else { Directory.Move(s, d); moved++; }
                            }
                            continue;
                        }
                        if (Directory.Exists(dst) || File.Exists(dst)) { kept++; continue; }
                        if (Directory.Exists(src)) Directory.Move(src, dst); else File.Move(src, dst);
                        moved++;
                    }
                    catch (IOException) { kept++; }               // in use (an old logger still running)
                    catch (UnauthorizedAccessException) { kept++; }
                }
                try { if (Directory.GetFileSystemEntries(OldDataDir, "*", SearchOption.AllDirectories).All(e => Directory.Exists(e))) Directory.Delete(OldDataDir, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return moved == 0 && kept == 0 ? null : "moved " + moved + " entries from " + OldDataDir + (kept > 0 ? ", " + kept + " left there" : "");
            }
            catch (Exception ex) { return "could not move the old data: " + ex.Message; }
        }
    }
}
