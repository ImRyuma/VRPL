using System;
using System.Collections.Generic;
using System.IO;

namespace VRPerformanceLogger
{
    /// <summary>
    /// NewLink: its SteamVR driver writes the stream's values to %LOCALAPPDATA%\NewLink\driver-live.json once a second
    /// (DriverLive), the NewLink PC app leaves the NewLink headset app's values in the default data folder's
    /// live\newlink-headset.json (NewLinkLive), and NewLink sets sample_sec in the default data folder's settings.ini.
    /// The driver logs to SteamVR's vrserver.txt with the "newlink:" prefix (Parsers.SteamVr counts its errors).
    /// NewLink's Library starts OpenXR games on its own OpenXR runtime, without SteamVR: its server writes
    /// %LOCALAPPDATA%\NewLink\runtime-live.json in the driver's format, and a session is recorded while a game runs on it.
    /// </summary>
    internal sealed class NewLinkStreamer : StreamerSource
    {
        // NewLink writes to the default data folder even when config.ini moves the sessions elsewhere.
        readonly NewLinkLive live = new NewLinkLive(Legacy.DefaultDataDir);
        readonly DriverLive driver = new DriverLive();
        readonly DriverLive runtime = new DriverLive(Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\NewLink\runtime-live.json"));
        string lastGame;
        DateTime lastOverrideCheckUtc = DateTime.MinValue, overridesStamp = DateTime.MinValue;

        public override string Id { get { return "newlink"; } }
        public override string Name { get { return "NewLink"; } }
        public override string[] DetectProcesses { get { return new[] { "NewLink" }; } }
        public override string[] HmdSystemHints { get { return new[] { "newlink" }; } }
        public override string PcExe { get { return "NewLink.exe"; } }

        /// <summary>NewLink's driver or headset app wrote its live file in the last seconds (the app alone may idle in the tray).</summary>
        public override bool Detect(List<ProcInfo> snap)
        {
            return Fresh(Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\NewLink\driver-live.json"))
                || Fresh(Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\NewLink\runtime-live.json"))
                || Fresh(Path.Combine(Legacy.DefaultDataDir, "live", "newlink-headset.json"));
        }

        static bool Fresh(string f)
        {
            try { var i = new FileInfo(f); return i.Exists && (DateTime.UtcNow - i.LastWriteTimeUtc).TotalSeconds < 10; }
            catch { return false; }
        }

        public override void Attach(Core core)
        {
            base.Attach(core);
            overridesStamp = DateTime.MinValue;
            lastOverrideCheckUtc = DateTime.MinValue;
        }

        /// <summary>NewLink writes the options it controls to settings.ini in the data folder; they apply without a restart.</summary>
        public override void Tick(DateTime utc)
        {
            if ((utc - lastOverrideCheckUtc).TotalSeconds < 10) return;
            lastOverrideCheckUtc = utc;
            int sec;
            if (ReadOverrides(Path.Combine(Legacy.DefaultDataDir, "settings.ini"), ref overridesStamp, out sec)) C.SetSampleSec(sec, "NewLink");
        }

        /// <summary>An OpenXR game runs on NewLink's runtime (no SteamVR needed to record).</summary>
        public override bool HoldsSession(DateTime utc) { return runtime.Refresh(utc) && runtime.Game != null; }

        public override void Fill(Dictionary<string, double> row, DateTime utc)
        {
            if (live.Fill(row, utc))
                C.Emit("newlink", "headset_values", "info", "headset values from the NewLink headset app: " + (live.Model ?? "headset"), null, 10, null, "model", live.Model);
            // The one that streams first: both files may be fresh (SteamVR open while the Library streams).
            bool runtimeFirst = runtime.Refresh(utc) && runtime.Streaming;
            if (runtimeFirst && runtime.Fill(row, utc))
                C.Emit("newlink", "runtime_values", "info", "stream values from NewLink's OpenXR runtime", null, 10, null);
            if (driver.Fill(row, utc))
                C.Emit("newlink", "driver_values", "info", "stream values from NewLink's SteamVR driver", null, 10, null);
            if (!runtimeFirst && runtime.Fill(row, utc))
                C.Emit("newlink", "runtime_values", "info", "stream values from NewLink's OpenXR runtime", null, 10, null);
            if (runtime.Game != null && runtime.Game != lastGame)
                C.Emit("newlink", "openxr_game", "info", "OpenXR game on NewLink's runtime: " + runtime.Game, null, 10, null, "game", runtime.Game);
            lastGame = runtime.Game;
        }

        /// <summary>Pictures shown on the headset (NewLink headset app), or sent by NewLink's driver.</summary>
        public override bool? IsStreaming(Dictionary<string, double> row)
        {
            double shown;
            return (live.Active && row.TryGetValue("hmd_fps", out shown) && shown > 0) || driver.Streaming || runtime.Streaming;
        }

        public override string StaticFields(SortedDictionary<string, string> steam)
        {
            return Json.Fields("driver_settings_prefix", "driver_newlink.");
        }

        public override string StreamSummary(SortedDictionary<string, string> steam)
        {
            string res = Get(steam, "driver_newlink.eyeSize");
            if (res == "") return null;
            double kbps, sharpen;
            string mbps = Fmt.TryD(Get(steam, "driver_newlink.bitrateKbps"), out kbps) ? Fmt.Num(Math.Round(kbps * 2 / 1000)) : "?";
            bool sr = Fmt.TryD(Get(steam, "driver_newlink.sharpenPercent"), out sharpen) && sharpen > 0;
            return res + " px \u00b7 " + mbps + " Mb/s \u00b7 SR " + (sr ? "on" : "off");
        }

        /// <summary>The stream as NewLink's driver was set up (its section of SteamVR's settings).</summary>
        public override void IndexCells(SortedDictionary<string, string> steam, Dictionary<string, string> cells)
        {
            Func<string, string> nl = k => Get(steam, "driver_newlink." + k);
            double kbps, sharpen;
            string res = nl("eyeSize");
            cells["resolution"] = res;
            cells["bitrate_mbps"] = Fmt.TryD(nl("bitrateKbps"), out kbps) ? Fmt.Num(Math.Round(kbps * 2 / 1000)) : "";
            cells["codec"] = nl("codec");
            cells["auto_bitrate"] = nl("adaptiveBitrate");
            cells["sharpen"] = nl("sharpenPercent");
            cells["super_res"] = res == "" ? "" : Fmt.TryD(nl("sharpenPercent"), out sharpen) && sharpen > 0 ? "true" : "false";
            cells["color_mode"] = nl("colorMode");
            cells["hand_tracking"] = nl("handTracking");
        }

        /// <summary>
        /// Reads sample_sec from the file NewLink writes (data folder\settings.ini) when it changed since "stamp".
        /// Returns false when the file is absent, unchanged or has no valid value.
        /// </summary>
        public static bool ReadOverrides(string file, ref DateTime stamp, out int sampleSec)
        {
            sampleSec = 0;
            try
            {
                if (!File.Exists(file)) return false;
                DateTime m = File.GetLastWriteTimeUtc(file);
                if (m == stamp) return false;
                foreach (string raw in File.ReadAllLines(file))
                {
                    string line = raw.Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0 || line.StartsWith("#")) continue;
                    int n;
                    if (line.Substring(0, eq).Trim().ToLowerInvariant() == "sample_sec" && int.TryParse(line.Substring(eq + 1).Trim(), out n))
                        sampleSec = Math.Max(1, Math.Min(30, n));
                }
                stamp = m;   // only once read: a read during NewLink's write is tried again
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            return sampleSec > 0;
        }

        public NewLinkLive Live { get { return live; } }
        public DriverLive Driver { get { return driver; } }
    }
}
