using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace VRPerformanceLogger
{
    /// <summary>
    /// Optional headset collector. When adb can reach the headset (USB, or Wi-Fi after "adb tcpip 5555"),
    /// it follows the streaming statistics the headset logs once a second and samples Wi-Fi signal,
    /// temperature, battery and load every 5 seconds. Without a reachable headset it stays idle.
    /// </summary>
    internal sealed class AdbCollector
    {
        readonly Core core;
        readonly string adb;
        readonly bool wifi;
        Thread thread;
        volatile bool stop;
        readonly ManualResetEvent stopped = new ManualResetEvent(false);
        bool answered;
        volatile bool active;
        Process logcat;
        string serial;
        DateTime lastConnectUtc = DateTime.MinValue;
        /// <summary>pico, meta, htc, samsung, other: decides which runtime logs are followed.</summary>
        public volatile string Brand = "";
        public volatile string Model = "";
        string androidVersion = "";
        public volatile string Status = "idle";

        public AdbCollector(Core core, string adbPath, bool wifi)
        {
            this.core = core; adb = adbPath; this.wifi = wifi;
        }

        public bool Active { get { return active; } set { active = value; } }

        public void Start()
        {
            if (!File.Exists(adb)) { Status = "adb not found"; Log.Info("adb not found at " + adb + ", headset collector disabled"); return; }
            thread = new Thread(Loop) { IsBackground = true, Name = "adb", Priority = ThreadPriority.BelowNormal };
            thread.Start();
        }

        public void Stop() { stop = true; stopped.Set(); StopLogcat(); }

        void Loop()
        {
            while (!stop)
            {
                try
                {
                    if (!active) { StopLogcat(); Status = "idle"; Sleep(5000); continue; }
                    if (serial == null || (!answered && !Online(serial)))
                    {
                        StopLogcat();
                        string found = FindDevice();
                        if (found == null)
                        {
                            if (serial != null) core.Emit("adb", "device_lost", "info", "headset no longer reachable over adb", null, 10, null);
                            serial = null;
                            Status = "no device";
                            TryWifiConnect();
                            Sleep(60000);
                            continue;
                        }
                        serial = found;
                        Identify();
                        Status = "device " + Model;
                        // The adb id of a USB device is its serial number: it never goes to the logs.
                        core.Emit("adb", "device", "info", "headset reachable over adb (" + (serial.Contains(":") ? "Wi-Fi" : "USB") + "): " + Model,
                                  null, 10, null, "brand", Brand, "model", Model, "android", androidVersion);
                    }
                    if (logcat == null || logcat.HasExited) StartLogcat();
                    answered = SampleShell();
                    Sleep(30000);   // starting adb.exe is dear, and these values move slowly
                }
                catch (Exception ex) { Log.ErrorOnce("adb", "adb loop error", ex); Sleep(15000); }
            }
            StopLogcat();
        }

        void Sleep(int ms)
        {
            stopped.WaitOne(ms);
        }

        string Run(string args, int timeoutMs)
        {
            var psi = new ProcessStartInfo(adb, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using (var p = Process.Start(psi))
            {
                var outTask = p.StandardOutput.ReadToEndAsync();
                p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return null; }
                return outTask.Wait(1000) ? outTask.Result : null;
            }
        }

        string FindDevice()
        {
            string o = Run("devices", 8000);
            if (o == null) return null;
            var devs = o.Split('\n').Select(l => l.Trim()).Where(l => l.EndsWith("\tdevice")).Select(l => l.Split('\t')[0]).ToList();
            return devs.FirstOrDefault(d => !d.Contains(":")) ?? devs.FirstOrDefault();
        }

        bool Online(string s)
        {
            string o = Run("-s " + s + " get-state", 5000);
            return o != null && o.Trim() == "device";
        }

        void TryWifiConnect()
        {
            if (!wifi) return;
            var ip = core.HeadsetIp;
            if (ip == null || (DateTime.UtcNow - lastConnectUtc).TotalSeconds < 60) return;
            lastConnectUtc = DateTime.UtcNow;
            Run("connect " + ip + ":5555", 6000);
        }

        /// <summary>Manufacturer and model from the system properties (readable without root on every Android headset).</summary>
        void Identify()
        {
            string o = Run("-s " + serial + " shell \"getprop ro.product.manufacturer; getprop ro.product.model; getprop ro.build.version.release\"", 6000) ?? "";
            var l = o.Replace("\r", "").Split('\n');
            string maker = l.Length > 0 ? l[0].Trim() : "", model = l.Length > 1 ? l[1].Trim() : "";
            androidVersion = l.Length > 2 ? l[2].Trim() : "";
            Brand = BrandOf(maker, model);
            Model = Fmt.Trunc((maker.Length > 0 && !model.StartsWith(maker, StringComparison.OrdinalIgnoreCase) ? maker + " " : "") + model, 80).Trim();
            if (Model.Length == 0) Model = "unknown headset";
        }

        public static string BrandOf(string maker, string model)
        {
            string m = (maker + " " + model).ToLowerInvariant();
            if (m.Contains("pico") || m.Contains("bytedance")) return "pico";
            if (m.Contains("oculus") || m.Contains("meta") || m.Contains("quest")) return "meta";
            if (m.Contains("htc") || m.Contains("vive")) return "htc";
            if (m.Contains("samsung")) return "samsung";
            return "other";
        }

        /// <summary>
        /// Logcat tags worth following: the NewLink app everywhere, each runtime's own frame statistics, and the active
        /// streamer's headset app (StreamerSource.LogcatTags).
        /// </summary>
        public static string LogcatFilter(string brand, string streamerTags)
        {
            string f = "NewLink:I " + (streamerTags ?? "");
            switch (brand)
            {
                case "meta": f += "VrApi:I "; break;
                case "htc": f += "VRMetric:I RENDER_ATW:I "; break;
            }
            return f + "*:S";
        }

        void StartLogcat()
        {
            StopLogcat();
            var psi = new ProcessStartInfo(adb, "-s " + serial + " logcat -v threadtime -T 1 " + LogcatFilter(Brand, core.Streamer != null ? core.Streamer.LogcatTags : ""))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            var p = new Process { StartInfo = psi };
            p.OutputDataReceived += (s, e) => { if (e.Data != null) core.OnHmdLine(e.Data); };
            p.ErrorDataReceived += (s, e) => { };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            logcat = p;
        }

        void StopLogcat()
        {
            var p = logcat;
            logcat = null;
            if (p == null) return;
            try { if (!p.HasExited) p.Kill(); } catch { }
            try { p.Dispose(); } catch { }
        }

        /// <summary>False when the headset did not answer.</summary>
        bool SampleShell()
        {
            // Readable as the adb shell user (no root): dumpsys wifi stops early thanks to grep -m1.
            string cmd = "shell \"echo WIFI $(dumpsys wifi | grep -m1 mWifiInfo); dumpsys battery | grep -E '^  (level|temperature|AC powered|USB powered):';"
                             + " echo TZ $(cat /sys/class/thermal/thermal_zone0/temp 2>/dev/null); echo LOAD $(cat /proc/loadavg);"
                             // Android's thermal service (Android 10+): overall status and the HAL's temperatures, no root needed.
                             + " dumpsys thermalservice 2>/dev/null | grep -m 60 -E 'Thermal Status|Current temperatures|Temperature[{]';"
                             // Quest: controller batteries.
                             + (Brand == "meta" ? " dumpsys OVRRemoteService 2>/dev/null | grep -i -m 8 battery;" : "")
                             + "\"";
            string o = Run("-s " + serial + " " + cmd, 6000);
            if (o == null) return false;
            bool sawPower = false, charging = false, sawZone = false;
            double hal = double.NaN;
            foreach (string raw in o.Split('\n'))
            {
                string l = raw.Trim();
                string[] f = l.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (f.Length == 0) continue;
                // Sampled every 30 s: kept as "fresh" values so every metrics row carries them.
                if (f[0] == "WIFI")
                {
                    core.SetFresh("hmd_rssi", Field(l, @"RSSI: (-?\d+)"));
                    core.SetFresh("hmd_tx_link", Field(l, @"Tx Link speed: (\d+)"));
                    core.SetFresh("hmd_rx_link", Field(l, @"Rx Link speed: (\d+)"));
                    core.SetFresh("hmd_freq", Field(l, @"Frequency: (\d+)"));
                }
                else if (l.StartsWith("level:")) core.SetFresh("hmd_batt", Fmt.ParseD(f[1]));
                else if (l.StartsWith("temperature:")) core.SetFresh("hmd_batt_temp_c", Fmt.ParseD(f[1]) / 10.0);
                else if (l.StartsWith("AC powered:") || l.StartsWith("USB powered:"))
                {
                    sawPower = true;
                    if (f[f.Length - 1] == "true") charging = true;
                }
                else if (f[0] == "TZ" && f.Length >= 2)
                {
                    double z = Fmt.ParseD(f[1]) / 1000.0;
                    if (z > 0 && z < 150) { sawZone = true; core.SetFresh("hmd_temp_c", z); }
                }
                else if (l.StartsWith("Thermal Status:")) core.SetFresh("hmd_thermal", Fmt.ParseD(f[f.Length - 1]));
                else if (l.StartsWith("Current temperatures")) hal = double.NaN;   // the live HAL values follow the cached ones
                else if (l.StartsWith("Temperature{"))
                {
                    // Temperature{mValue=36.5, mType=0, mName=cpu0, mStatus=0}: CPU (0), GPU (1) and skin (3) sensors.
                    double t = Field(l, @"mValue=(-?[\d.]+)"), type = Field(l, @"mType=(\d+)");
                    if (t > 0 && t < 150 && (type == 0 || type == 1 || type == 3)) hal = double.IsNaN(hal) ? t : Math.Max(hal, t);
                }
                else if (Brand == "meta" && l.IndexOf("battery", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    double pct = Field(l, @"(\d{1,3})\s*%");
                    if (double.IsNaN(pct)) pct = Field(l, @"[Bb]attery\w*\s*[=:]\s*(\d{1,3})\b");
                    string low = l.ToLowerInvariant();
                    if (!double.IsNaN(pct) && pct <= 100)
                    {
                        if (low.Contains("left")) core.SetFresh("hmd_ctl_left", pct);
                        else if (low.Contains("right")) core.SetFresh("hmd_ctl_right", pct);
                    }
                }
                else if (f[0] == "LOAD" && f.Length >= 2) core.SetFresh("hmd_load", Fmt.ParseD(f[1]));
            }
            if (sawPower) core.SetFresh("hmd_charging", charging ? 1 : 0);
            if (!sawZone && !double.IsNaN(hal)) core.SetFresh("hmd_temp_c", hal);   // thermal zones are often unreadable without root
            return o.Trim().Length > 0;
        }

        static double Field(string text, string pattern)
        {
            var m = System.Text.RegularExpressions.Regex.Match(text, pattern);
            return m.Success ? Fmt.ParseD(m.Groups[1].Value) : double.NaN;
        }
    }
}
