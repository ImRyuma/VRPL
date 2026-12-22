using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace VRPerformanceLogger
{
    /// <summary>
    /// The stream as NewLink's SteamVR driver sees it, from %LOCALAPPDATA%\NewLink\driver-live.json, replaced once a
    /// second by the driver (stream/driver/server.cpp, WriteDriverLive): frames SteamVR presented and frames encoded,
    /// encode time and frame size, frames that waited for or were left out by the encoder, bitrate aimed at and sent,
    /// network queue and round trip, and the encoder's settings. Stream values are only taken while the driver streams,
    /// so the freeze detector does not see a frame rate of 0 between sessions. Values older than a few seconds are
    /// ignored. NewLink's OpenXR runtime server (newlink_desktop --runtime, stream/desktop/runtime_stream.cpp) writes
    /// the same format to runtime-live.json, with "game": the OpenXR game running on it, if any.
    /// </summary>
    internal sealed class DriverLive
    {
        readonly string file;
        readonly JavaScriptSerializer json = new JavaScriptSerializer();
        DateTime lastStamp = DateTime.MinValue;
        Dictionary<string, double> last = new Dictionary<string, double>();
        public bool Active { get; private set; }
        public bool Streaming { get; private set; }
        /// <summary>runtime-live.json: the OpenXR game on NewLink's runtime (its exe name); null when none.</summary>
        public string Game { get; private set; }

        public DriverLive() : this(Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\NewLink\driver-live.json")) { }
        public DriverLive(string path) { file = path; }

        /// <summary>Reads the file again when it changed; false when it is missing, old or unreadable right now.</summary>
        public bool Refresh(DateTime utcNow)
        {
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || (utcNow - info.LastWriteTimeUtc).TotalSeconds > 4) { Active = Streaming = false; Game = null; return false; }
                if (info.LastWriteTimeUtc != lastStamp)
                {
                    lastStamp = info.LastWriteTimeUtc;
                    bool streaming;
                    last = Parse(SettingsWatcher.ReadShared(file), out streaming);
                    Streaming = streaming;
                }
            }
            catch (IOException) { return false; }                 // being replaced right now: next second
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }           // not JSON
            catch (InvalidOperationException) { return false; }
            return true;
        }

        /// <summary>Adds the fresh values to the row; returns true when the source just appeared.</summary>
        public bool Fill(Dictionary<string, double> row, DateTime utcNow)
        {
            bool was = Active;
            if (!Refresh(utcNow)) return false;
            Active = true;
            foreach (var kv in last) if (!row.ContainsKey(kv.Key)) row[kv.Key] = kv.Value;
            return !was;
        }

        /// <summary>The driver's JSON -> metrics columns.</summary>
        public Dictionary<string, double> Parse(string text, out bool streaming)
        {
            var r = new Dictionary<string, double>();
            var o = json.DeserializeObject(text) as Dictionary<string, object>;
            streaming = o != null && Num(o, "streaming") == 1;
            object game;
            Game = o != null && o.TryGetValue("game", out game) && game is string && (string)game != "" ? (string)game : null;
            if (o == null) return r;
            // Encoder settings: what the stream is made with (also between sessions of a SteamVR run).
            Put(r, "enc_cfg_w", Num(o, "encode_px"));
            Put(r, "enc_cfg_fps", Num(o, "fps"));
            double target = Num(o, "target_kbps");   // both eyes
            Put(r, "enc_cfg_kbps", double.IsNaN(target) ? double.NaN : target / 2);   // per eye, as older sessions
            object codec;
            if (o.TryGetValue("codec", out codec) && codec is string)
                r["enc_cfg_codec"] = (string)codec == "hevc" ? 2 : (string)codec == "h264" ? 1 : 0;   // older sessions' codes
            if (!streaming) return r;
            Put(r, "drv_fps", Num(o, "presented_fps"));
            Put(r, "drv_enc_fps", Num(o, "encoded_fps"));
            Put(r, "enc_avg100_ms", Num(o, "encode_ms_avg"));
            Put(r, "enc_lat_ms", Num(o, "encode_ms_max"));
            Put(r, "frame_kb", Num(o, "frame_kb"));
            Put(r, "drv_kbps", Num(o, "sent_kbps"));
            Put(r, "enc_wait", Num(o, "waited"));
            Put(r, "enc_skip_busy", Num(o, "skipped_busy"));
            Put(r, "enc_skip_net", Num(o, "skipped_network"));
            Put(r, "net_queue_ms", Num(o, "queue_ms"));
            double rtt = Num(o, "rtt_ms");
            if (rtt > 0) r["drv_rtt_ms"] = rtt;
            return r;
        }

        static void Put(Dictionary<string, double> r, string k, double v) { if (!double.IsNaN(v)) r[k] = v; }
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
