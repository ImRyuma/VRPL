using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace VRPerformanceLogger
{
    /// <summary>
    /// Tiny HTTP server for the session viewer. It only starts when the viewer is opened, listens on 127.0.0.1 with a
    /// random port, requires a random key for the data API, checks the Host header (DNS rebinding), and stops by itself
    /// after 15 minutes without requests. Read only: it serves the viewer page and the session files.
    /// </summary>
    internal sealed class ViewerServer : IDisposable
    {
        static readonly Regex SessionId = new Regex(@"^\d{8}_\d{6}$", RegexOptions.Compiled);
        static readonly Regex SafeName = new Regex(@"^[A-Za-z0-9_.-]+$", RegexOptions.Compiled);
        static readonly Dictionary<string, string> Types = new Dictionary<string, string>
        {
            { ".html", "text/html; charset=utf-8" }, { ".js", "text/javascript; charset=utf-8" }, { ".css", "text/css; charset=utf-8" },
            { ".json", "application/json; charset=utf-8" }, { ".csv", "text/csv; charset=utf-8" }, { ".jsonl", "text/plain; charset=utf-8" },
            { ".svg", "image/svg+xml" }, { ".png", "image/png" }
        };

        readonly string dataDir, viewerDir, localesDir;
        readonly Func<string> currentSessionDir;
        readonly object lk = new object();
        TcpListener listener;
        Thread thread;
        Timer idleTimer;
        DateTime lastRequestUtc;
        int port;
        public readonly string Key;
        /// <summary>Set when the server stops (idle or disposed); the standalone viewer process exits on it.</summary>
        public readonly ManualResetEvent Stopped = new ManualResetEvent(false);

        public ViewerServer(string dataDir, Func<string> currentSessionDir)
        {
            this.dataDir = dataDir;
            this.currentSessionDir = currentSessionDir;
            viewerDir = FindDir("viewer");
            localesDir = FindDir("locales");
            var bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            Key = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>Installed next to the exe; when run from the repository's bin folder, one level up.</summary>
        static string FindDir(string name)
        {
            string app = AppDomain.CurrentDomain.BaseDirectory;
            foreach (string c in new[] { Path.Combine(app, name), Path.Combine(app, "..", name), Path.Combine(app, "..", "..", name) })
                if (Directory.Exists(c)) return Path.GetFullPath(c);
            return Path.Combine(app, name);
        }

        public bool Available { get { return File.Exists(Path.Combine(viewerDir, "index.html")); } }

        /// <summary>Starts the server if needed and returns the viewer URL.</summary>
        public string Open()
        {
            lock (lk)
            {
                if (listener == null)
                {
                    listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    Stopped.Reset();
                    port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    thread = new Thread(Accept) { IsBackground = true, Name = "viewer" };
                    thread.Start();
                    idleTimer = new Timer(_ => StopIfIdle(), null, 60000, 60000);
                    Log.Info("session viewer started on 127.0.0.1:" + port);
                }
                lastRequestUtc = DateTime.UtcNow;
                return "http://127.0.0.1:" + port + "/?k=" + Key;
            }
        }

        void StopIfIdle()
        {
            lock (lk)
            {
                if (listener == null || (DateTime.UtcNow - lastRequestUtc).TotalMinutes < 15) return;
                Log.Info("session viewer stopped (idle)");
                StopLocked();
            }
        }

        void StopLocked()
        {
            try { if (listener != null) listener.Stop(); } catch { }
            listener = null;
            if (idleTimer != null) { idleTimer.Dispose(); idleTimer = null; }
            Stopped.Set();
        }

        public void Dispose() { lock (lk) StopLocked(); }

        void Accept()
        {
            var l = listener;
            while (l != null)
            {
                TcpClient c;
                try { c = l.AcceptTcpClient(); }
                catch { break; }
                ThreadPool.QueueUserWorkItem(_ => Serve(c));
                l = listener;
            }
        }

        void Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    var stream = client.GetStream();
                    string head = ReadHead(stream);
                    if (head == null) return;
                    string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    string[] req = lines[0].Split(' ');
                    if (req.Length < 2) { Send(stream, 400, "text/plain", Encoding.UTF8.GetBytes("bad request")); return; }
                    string host = lines.Skip(1).Where(h => h.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
                                       .Select(h => h.Substring(5).Trim()).FirstOrDefault() ?? "";
                    if (host != "127.0.0.1:" + port && host != "localhost:" + port) { Send(stream, 403, "text/plain", Encoding.UTF8.GetBytes("forbidden")); return; }
                    if (req[0] != "GET") { Send(stream, 405, "text/plain", Encoding.UTF8.GetBytes("method not allowed")); return; }
                    lock (lk) lastRequestUtc = DateTime.UtcNow;
                    Route(stream, req[1]);
                }
                catch (Exception ex) { Log.ErrorOnce("viewer", "viewer request failed", ex); }
            }
        }

        static string ReadHead(NetworkStream s)
        {
            var buf = new List<byte>(1024);
            int b;
            while ((b = s.ReadByte()) >= 0)
            {
                buf.Add((byte)b);
                int n = buf.Count;
                if (n >= 4 && buf[n - 4] == 13 && buf[n - 3] == 10 && buf[n - 2] == 13 && buf[n - 1] == 10) break;
                if (n > 16384) return null;
            }
            return buf.Count == 0 ? null : Encoding.ASCII.GetString(buf.ToArray());
        }

        void Route(NetworkStream s, string target)
        {
            string path = target, query = "";
            int q = target.IndexOf('?');
            if (q >= 0) { path = target.Substring(0, q); query = target.Substring(q + 1); }
            var args = query.Split('&').Where(p => p.Contains("=")).Select(p => p.Split(new[] { '=' }, 2))
                            .GroupBy(p => Uri.UnescapeDataString(p[0])).ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1]));
            path = Uri.UnescapeDataString(path);

            if (path == "/") { Static(s, viewerDir, "index.html"); return; }
            if (path.StartsWith("/locales/")) { Static(s, localesDir, path.Substring(9)); return; }
            if (!path.StartsWith("/api/")) { Static(s, viewerDir, path.TrimStart('/')); return; }

            string k;
            if (!args.TryGetValue("k", out k) || k != Key) { Send(s, 403, "text/plain", Encoding.UTF8.GetBytes("missing or wrong key")); return; }
            if (path == "/api/ping") { SendJson(s, "{}"); return; }   // the open page keeps the server alive
            if (path == "/api/sessions") { SendJson(s, SessionList()); return; }
            string[] parts = path.Split('/');   // "", "api", "session", id, file
            if (parts.Length == 5 && parts[2] == "session" && SessionId.IsMatch(parts[3]))
            {
                string dir = Path.Combine(dataDir, "sessions", parts[3]);
                long from = 0;
                string f;
                if (args.TryGetValue("from", out f)) long.TryParse(f, out from);
                switch (parts[4])
                {
                    case "metrics.csv": case "events.jsonl": case "session.json":
                        Tail(s, Path.Combine(dir, parts[4]), from); return;
                    case "incidents":
                        SendJson(s, Incidents(dir)); return;
                }
            }
            Send(s, 404, "text/plain", Encoding.UTF8.GetBytes("not found"));
        }

        void Static(NetworkStream s, string dir, string name)
        {
            string type;
            if (!SafeName.IsMatch(name) || !Types.TryGetValue(Path.GetExtension(name).ToLowerInvariant(), out type)) { Send(s, 404, "text/plain", Encoding.UTF8.GetBytes("not found")); return; }
            string file = Path.Combine(dir, name);
            if (!File.Exists(file)) { Send(s, 404, "text/plain", Encoding.UTF8.GetBytes("not found")); return; }
            Send(s, 200, type, File.ReadAllBytes(file));
        }

        /// <summary>Sends the file from a byte offset, so the viewer can follow a session that is still recording.</summary>
        static void Tail(NetworkStream s, string file, long from)
        {
            if (!File.Exists(file)) { Send(s, 404, "text/plain", Encoding.UTF8.GetBytes("not found")); return; }
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long len = fs.Length;
                if (from < 0 || from > len) from = 0;
                // Only whole lines: stop at the last newline so a row being written is sent next time.
                fs.Seek(from, SeekOrigin.Begin);
                var data = new byte[len - from];
                int got = 0;
                while (got < data.Length) { int n = fs.Read(data, got, data.Length - got); if (n <= 0) break; got += n; }
                int end = got;
                if (Path.GetExtension(file) != ".json") { while (end > 0 && data[end - 1] != (byte)'\n') end--; }
                var body = new byte[end];
                Buffer.BlockCopy(data, 0, body, 0, end);
                Send(s, 200, Types[Path.GetExtension(file)], body, "X-Next-Offset: " + (from + end));
            }
        }

        string SessionList()
        {
            string root = Path.Combine(dataDir, "sessions");
            string current = currentSessionDir();
            var items = new List<string>();
            if (Directory.Exists(root))
            {
                foreach (string d in Directory.GetDirectories(root).OrderByDescending(x => x, StringComparer.Ordinal))
                {
                    string id = Path.GetFileName(d);
                    if (!SessionId.IsMatch(id)) continue;
                    string summary = "null";
                    try
                    {
                        string sj = Path.Combine(d, "session.json");
                        if (File.Exists(sj)) summary = File.ReadAllText(sj, Encoding.UTF8).Trim();
                    }
                    catch { }
                    // Without a recording in this process (standalone viewer), a session is live if it is still being written.
                    bool live = current != null
                        ? string.Equals(Path.GetFullPath(current), Path.GetFullPath(d), StringComparison.OrdinalIgnoreCase)
                        : summary.Contains("\"status\": \"recording\"") && RecentlyWritten(Path.Combine(d, "metrics.csv"));
                    items.Add(Json.Obj("id", id, "live", live, "summary", new JsonRaw(summary.Length > 0 ? summary : "null")));
                }
            }
            return "[" + string.Join(",", items) + "]";
        }

        static bool RecentlyWritten(string file)
        {
            try { return File.Exists(file) && (DateTime.UtcNow - File.GetLastWriteTimeUtc(file)).TotalSeconds < 90; }
            catch { return false; }
        }

        static string Incidents(string sessionDir)
        {
            string root = Path.Combine(sessionDir, "incidents");
            var items = new List<string>();
            if (Directory.Exists(root))
                foreach (string d in Directory.GetDirectories(root).OrderBy(x => x, StringComparer.Ordinal))
                {
                    string info = Path.Combine(d, "info.json");
                    string body = File.Exists(info) ? File.ReadAllText(info, Encoding.UTF8).Trim() : "null";
                    items.Add(Json.Obj("dir", Path.GetFileName(d), "info", new JsonRaw(body.Length > 0 ? body : "null")));
                }
            return "[" + string.Join(",", items) + "]";
        }

        static void SendJson(NetworkStream s, string json) { Send(s, 200, Types[".json"], Encoding.UTF8.GetBytes(json)); }

        static void Send(NetworkStream s, int code, string type, byte[] body, string extraHeader = null)
        {
            string status = code == 200 ? "OK" : code == 403 ? "Forbidden" : code == 404 ? "Not Found" : code == 405 ? "Method Not Allowed" : "Bad Request";
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(code).Append(' ').Append(status).Append("\r\n");
            sb.Append("Content-Type: ").Append(type).Append("\r\n");
            sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            sb.Append("Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n");
            sb.Append("Content-Security-Policy: default-src 'self'; style-src 'self'; script-src 'self'; img-src 'self' data:\r\n");
            if (extraHeader != null) sb.Append(extraHeader).Append("\r\n");
            sb.Append("Connection: close\r\n\r\n");
            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            s.Write(head, 0, head.Length);
            s.Write(body, 0, body.Length);
            s.Flush();
        }
    }
}
