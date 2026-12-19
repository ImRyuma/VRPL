using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace VRPerformanceLogger
{
    /// <summary>
    /// ALVR (open source, github.com/alvr-org/ALVR). Its streamer runs a local web server for the dashboard
    /// (127.0.0.1, port connection.web_server_port, 8082 by default) whose WebSocket ws://127.0.0.1:8082/api/events
    /// sends every event as {"timestamp": "...", "event_type": {"id": "...", "data": {...}}}. Requests need an
    /// "X-ALVR" header (ALVR's CSRF guard), nothing else. The statistics events are:
    /// - GraphStatistics, per frame: total_pipeline_latency_s, game_time_s, server_compositor_s, encoder_s, network_s,
    ///   decoder_s, decoder_queue_s, client_compositor_s, vsync_queue_s, client_fps, server_fps, throughput_bps, bitrate_bps;
    /// - StatisticsSummary, about once a second: video_mbits_per_sec, total/network/encode/decode_latency_ms,
    ///   client_fps, server_fps, battery_hmd, hmd_plugged.
    /// ALVR's session log file only gets "[STATS]" without values, so the WebSocket is the only reliable place.
    /// The connection is read only: nothing is ever sent to ALVR.
    /// TODO: ALVR's settings (session.json next to the dashboard) for sessions.csv; the headset IP when ALVR streams over UDP only.
    /// </summary>
    internal sealed class AlvrStreamer : StreamerSource
    {
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 4 << 20 };
        Thread thread;
        volatile bool attached;
        volatile int port = 8082;
        DateTime lastGraphUtc = DateTime.MinValue, lastStatsUtc = DateTime.MinValue;
        double lastServerFps = double.NaN;
        public volatile string Status = "not connected";

        public override string Id { get { return "alvr"; } }
        public override string Name { get { return "ALVR"; } }
        public override string[] DetectProcesses { get { return new[] { "ALVR Dashboard", "alvr_dashboard", "ALVR Launcher" }; } }
        public override string[] HmdSystemHints { get { return new[] { "alvr" }; } }
        public override string[] KeyProcesses { get { return new[] { "alvr dashboard", "alvr_dashboard" }; } }

        public override void Attach(Core core)
        {
            base.Attach(core);
            port = core.Cfg.AlvrPort;
            attached = true;
            if (thread == null || !thread.IsAlive)
            {
                thread = new Thread(Loop) { IsBackground = true, Name = "alvr" };
                thread.Start();
            }
        }

        public override void Detach() { attached = false; }

        public override bool? IsStreaming(Dictionary<string, double> row)
        {
            if (lastStatsUtc == DateTime.MinValue) return null;   // no statistics yet (ALVR not reached): SteamVR's frames decide
            return (DateTime.UtcNow - lastStatsUtc).TotalSeconds < 3 && lastServerFps > 0;
        }

        public override string StaticFields(SortedDictionary<string, string> steam)
        {
            return Json.Fields("web_server_port", port, "events", Status);
        }

        void Loop()
        {
            while (attached)
            {
                try { Session(); }
                catch (Exception ex) { Status = "not connected: " + ex.GetBaseException().Message; }
                for (int i = 0; i < 50 && attached; i++) Thread.Sleep(100);   // retry every 5 s
            }
            Status = "not connected";
        }

        void Session()
        {
            using (var ws = new ClientWebSocket())
            {
                ws.Options.SetRequestHeader("X-ALVR", "true");
                using (var cts = new CancellationTokenSource(5000))
                    ws.ConnectAsync(new Uri("ws://127.0.0.1:" + port + "/api/events"), cts.Token).Wait();
                Status = "connected to 127.0.0.1:" + port;
                C.Emit("alvr", "connected", "info", "ALVR events connected on port " + port, null, 10, null);
                var buf = new byte[1 << 16];
                var msg = new StringBuilder();
                Task<WebSocketReceiveResult> r = null;
                while (attached && ws.State == WebSocketState.Open)
                {
                    // One receive at a time: an idle ALVR keeps the same one pending (a second call would throw and reconnect).
                    if (r == null) r = ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                    if (!r.Wait(10000)) continue;   // nothing for a while: check "attached" and wait again
                    var res = r.Result;
                    r = null;
                    if (res.MessageType == WebSocketMessageType.Close) break;
                    msg.Append(Encoding.UTF8.GetString(buf, 0, res.Count));
                    if (!res.EndOfMessage) continue;
                    try { OnMessage(msg.ToString()); }
                    catch (Exception ex) { Log.ErrorOnce("alvrmsg", "ALVR event not understood", ex); }
                    msg.Clear();
                }
                Status = "closed";
            }
        }

        /// <summary>One ALVR event (JSON text): statistics into the metrics, warnings and errors into events.</summary>
        public void OnMessage(string text)
        {
            var o = json.DeserializeObject(text) as Dictionary<string, object>;
            var et = Obj(o, "event_type") ?? o;   // older versions sent {"id": ..., "data": ...} at the top level
            if (et == null) return;
            object idObj;
            string id = et.TryGetValue("id", out idObj) ? idObj as string : null;
            object dataObj;
            et.TryGetValue("data", out dataObj);
            var d = dataObj as Dictionary<string, object>;
            switch (id)
            {
                case "GraphStatistics":
                    if (d == null) return;
                    lastGraphUtc = lastStatsUtc = DateTime.UtcNow;
                    AvgMs("hmd_total_ms", d, "total_pipeline_latency_s");
                    AvgMs("hmd_render_ms", d, "game_time_s");
                    AvgMs("hmd_encode_ms", d, "encoder_s");
                    AvgMs("hmd_transport_ms", d, "network_s");
                    AvgMs("hmd_decode_ms", d, "decoder_s");
                    C.Acc.Avg("drv_fps", Num(d, "server_fps"));
                    C.Acc.Avg("hmd_fps", Num(d, "client_fps"));
                    double bps = Num(d, "bitrate_bps");
                    if (!double.IsNaN(bps)) C.Acc.Avg("drv_kbps", bps / 1000);
                    lastServerFps = Num(d, "server_fps");
                    break;
                case "StatisticsSummary":
                    if (d == null) return;
                    lastStatsUtc = DateTime.UtcNow;
                    double batt = Num(d, "battery_hmd");
                    if (batt > 0) C.SetFresh("hmd_batt", batt);
                    object plugged;
                    if (d.TryGetValue("hmd_plugged", out plugged) && plugged is bool) C.SetFresh("hmd_charging", (bool)plugged ? 1 : 0);
                    if ((DateTime.UtcNow - lastGraphUtc).TotalSeconds < 3) break;   // the per-frame values are finer
                    C.Acc.Set("drv_fps", Num(d, "server_fps"));
                    C.Acc.Set("hmd_fps", Num(d, "client_fps"));
                    C.Acc.Set("hmd_total_ms", Num(d, "total_latency_ms"));
                    C.Acc.Set("hmd_transport_ms", Num(d, "network_latency_ms"));
                    C.Acc.Set("hmd_encode_ms", Num(d, "encode_latency_ms"));
                    C.Acc.Set("hmd_decode_ms", Num(d, "decode_latency_ms"));
                    double mbps = Num(d, "video_mbits_per_sec");
                    if (!double.IsNaN(mbps)) C.Acc.Set("drv_kbps", mbps * 1000);
                    lastServerFps = Num(d, "server_fps");
                    break;
                case "Log":
                    string sev = d != null ? Str(d, "severity") : null, content = d != null ? Str(d, "content") : dataObj as string;
                    if (sev == null || content == null) return;
                    string lvl = sev.ToLowerInvariant();
                    if (lvl != "error" && lvl != "warning" && lvl != "warn") return;
                    if (lvl == "error") C.Acc.Add("drv_err", 1);
                    C.Emit("alvr", Parsers.KindOf(content), lvl == "warn" ? "warning" : lvl, Fmt.Trunc(content, 1000), null, 10, Str(o, "timestamp"));
                    break;
            }
        }

        void AvgMs(string col, Dictionary<string, object> d, string key)
        {
            double s = Num(d, key);
            if (!double.IsNaN(s)) C.Acc.Avg(col, s * 1000);
        }

        static Dictionary<string, object> Obj(Dictionary<string, object> o, string k)
        {
            object v;
            return o != null && o.TryGetValue(k, out v) ? v as Dictionary<string, object> : null;
        }
        static string Str(Dictionary<string, object> o, string k)
        {
            object v;
            return o != null && o.TryGetValue(k, out v) ? v as string : null;
        }
        static double Num(Dictionary<string, object> o, string k)
        {
            object v;
            if (o == null || !o.TryGetValue(k, out v) || v == null || v is bool) return double.NaN;
            try { return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); }
            catch (FormatException) { return double.NaN; }
            catch (InvalidCastException) { return double.NaN; }
        }
    }
}
