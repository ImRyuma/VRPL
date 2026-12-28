using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace VRPerformanceLogger
{
    /// <summary>
    /// The headset's values sent by the NewLink headset app (standard Android APIs, any brand, no adb, no root) and left
    /// by the NewLink PC app in live\newlink-headset.json, replaced once a second (src/service/logger.js). Values older
    /// than a few seconds are ignored, and adb values of the same column win (they come from the headset directly).
    /// </summary>
    internal sealed class NewLinkLive
    {
        readonly string file;
        readonly JavaScriptSerializer json = new JavaScriptSerializer();
        DateTime lastStamp = DateTime.MinValue;
        Dictionary<string, double> last = new Dictionary<string, double>();
        public string Model;
        public bool Active { get; private set; }

        public NewLinkLive(string dataDir) { file = Path.Combine(dataDir, "live", "newlink-headset.json"); }

        /// <summary>Adds the fresh values to the row; returns true when the source just appeared.</summary>
        public bool Fill(Dictionary<string, double> row, DateTime utcNow)
        {
            bool was = Active;
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || (utcNow - info.LastWriteTimeUtc).TotalSeconds > 4) { Active = false; return false; }
                if (info.LastWriteTimeUtc != lastStamp)
                {
                    lastStamp = info.LastWriteTimeUtc;
                    last = Parse(SettingsWatcher.ReadShared(file), out Model);
                }
            }
            catch (IOException) { return false; }                 // being replaced right now: next second
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }           // not JSON (half written by an older writer)
            catch (InvalidOperationException) { return false; }
            Active = true;
            foreach (var kv in last) if (!row.ContainsKey(kv.Key)) row[kv.Key] = kv.Value;
            return !was;
        }

        /// <summary>headset-control.js decodeTelemetry's object -> metrics columns.</summary>
        public Dictionary<string, double> Parse(string text, out string model)
        {
            var r = new Dictionary<string, double>();
            var o = json.DeserializeObject(text) as Dictionary<string, object>;
            model = o != null ? Str(o, "model") : null;
            if (o == null) return r;
            var b = Obj(o, "battery");
            Put(r, "hmd_batt", Num(b, "percent"));
            object ch;
            if (b != null && b.TryGetValue("charging", out ch) && ch is bool) r["hmd_charging"] = (bool)ch ? 1 : 0;
            Put(r, "hmd_batt_temp_c", Num(b, "tempC"));
            Put(r, "hmd_thermal", Num(o, "thermalStatus"));
            var w = Obj(o, "wifi");
            Put(r, "hmd_freq", Num(w, "mhz"));
            Put(r, "hmd_rssi", Num(w, "rssiDbm"));
            Put(r, "hmd_tx_link", Num(w, "txMbps"));
            Put(r, "hmd_rx_link", Num(w, "rxMbps"));
            object st;
            bool streaming = o.TryGetValue("streaming", out st) && st is bool && (bool)st;
            if (streaming)
            {
                // Sent without a value while no picture is shown: a picture that stands still, not an unknown rate.
                double shown = Num(o, "fpsShown");
                Put(r, "hmd_fps", double.IsNaN(shown) && o.ContainsKey("fpsShown") ? 0 : shown);
                Put(r, "hmd_decode_ms", Num(o, "decodeMs"));
                double mbps = Num(o, "networkMbps");
                Put(r, "hmd_kbps", double.IsNaN(mbps) ? double.NaN : mbps * 1000);
                Put(r, "hmd_slack_ms", Num(o, "slackP05Ms"));
                Put(r, "hmd_replaced", Num(o, "framesReplaced"));   // pictures replaced by a newer one before shown
            }
            return r;
        }

        static void Put(Dictionary<string, double> r, string k, double v) { if (!double.IsNaN(v)) r[k] = v; }
        static Dictionary<string, object> Obj(Dictionary<string, object> o, string k)
        {
            object v;
            return o != null && o.TryGetValue(k, out v) ? v as Dictionary<string, object> : null;
        }
        static string Str(Dictionary<string, object> o, string k)
        {
            object v;
            return o.TryGetValue(k, out v) ? v as string : null;
        }
        static double Num(Dictionary<string, object> o, string k)
        {
            object v;
            if (o == null || !o.TryGetValue(k, out v) || v == null) return double.NaN;
            try { return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); }
            catch (FormatException) { return double.NaN; }
            catch (InvalidCastException) { return double.NaN; }
        }
    }
}
