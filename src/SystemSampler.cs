using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace VRPerformanceLogger
{
    /// <summary>CPU, memory, power source and per-process CPU / memory for the VR processes.</summary>
    internal sealed class SystemSampler
    {
        // Column prefix -> image names summed into it.
        static readonly KeyValuePair<string, string[]>[] Groups =
        {
            new KeyValuePair<string, string[]>("vrchat", new[] { "VRChat.exe" }),
            new KeyValuePair<string, string[]>("vrserver", new[] { "vrserver.exe" }),
            new KeyValuePair<string, string[]>("vrcomp", new[] { "vrcompositor.exe" }),
        };

        /// <summary>The active streamer's PC process (streamer_cpu, streamer_mb, streamer_enc), or null.</summary>
        public string StreamerExe;
        /// <summary>The processes that encode the stream: their encoder use is not counted in other_enc.</summary>
        public string[] EncoderExes = { "vrserver.exe" };

        long lastIdle, lastKernel, lastUser;
        bool haveCpu;
        readonly Dictionary<long, long> lastCpu = new Dictionary<long, long>(); // (pid, create) key -> cpu time
        readonly int ncpu = Environment.ProcessorCount;

        /// <summary>The game (ProcessSnapshot.WatchPid) and its threads' processor time at the last sample.</summary>
        Dictionary<int, long> lastThreads;
        int lastThreadsPid;
        /// <summary>The other programs that took the most processor time between the last two lists, e.g. "opera.exe 12 %, obs64.exe 5 %".</summary>
        public string TopOthers = "";

        /// <summary>Since the last list of programs: seconds, and the PC's processor time (busy, all).</summary>
        double listSec;
        long listBusy, listTotal;
        /// <summary>What the last list told, repeated until the next one.</summary>
        Dictionary<string, double> listRow = new Dictionary<string, double>();

        static long Key(ProcInfo p) { return ((long)p.Pid << 40) ^ p.CreateTime; }

        /// <summary>One sample. snap: the running programs, null when they were not listed this time.</summary>
        public void Sample(List<ProcInfo> snap, double dtSec, Dictionary<string, double> row, Dictionary<int, double[]> gpuByPid)
        {
            long idle, kernel, user;
            if (Native.GetSystemTimes(out idle, out kernel, out user))
            {
                if (haveCpu)
                {
                    long di = idle - lastIdle, total = (kernel - lastKernel) + (user - lastUser);
                    if (total > 0) row["cpu"] = 100.0 * (total - di) / total;
                    listBusy += total - di;
                    listTotal += total;
                }
                lastIdle = idle; lastKernel = kernel; lastUser = user; haveCpu = true;
            }

            var ms = new Native.MEMORYSTATUSEX();
            ms.dwLength = (uint)Marshal.SizeOf(typeof(Native.MEMORYSTATUSEX));
            if (Native.GlobalMemoryStatusEx(ref ms))
            {
                row["ram_free_mb"] = ms.ullAvailPhys / 1048576.0;
                if (ms.ullTotalPageFile > 0) row["commit_pct"] = 100.0 * (ms.ullTotalPageFile - ms.ullAvailPageFile) / ms.ullTotalPageFile;
            }

            try
            {
                var ps = SystemInformation.PowerStatus.PowerLineStatus;
                if (ps == PowerLineStatus.Online) row["ac_power"] = 1;
                else if (ps == PowerLineStatus.Offline) row["ac_power"] = 0;
            }
            catch { }

            listSec += dtSec;
            if (snap != null)
            {
                listRow = new Dictionary<string, double>();
                SamplePrograms(snap, listSec, listRow, gpuByPid);
                listSec = 0;
                listBusy = listTotal = 0;
            }
            foreach (var kv in listRow) row[kv.Key] = kv.Value;
        }

        void SamplePrograms(List<ProcInfo> snap, double dtSec, Dictionary<string, double> row, Dictionary<int, double[]> gpuByPid)
        {
            var seen = new HashSet<long>();
            var cpuBy = new Dictionary<string, double>();
            var memBy = new Dictionary<string, double>();
            var gpuBy = new Dictionary<string, double>();
            var encBy = new Dictionary<string, double>();
            var others = new Dictionary<string, double>();
            bool warm = lastCpu.Count > 0;
            foreach (var p in snap)
            {
                if (p.Pid == 0) continue;   // the idle time
                string group = StreamerExe != null && string.Equals(p.Name, StreamerExe, StringComparison.OrdinalIgnoreCase) ? "streamer" : GroupOf(p.Name);
                long k = Key(p);
                seen.Add(k);
                long prev;
                bool had = lastCpu.TryGetValue(k, out prev);
                lastCpu[k] = p.CpuTime;
                double cpu = (had || warm) && dtSec > 0 ?   // not there last time: a new process, all its time is new (compilers live under a second)
                              100.0 * (p.CpuTime - prev) / (dtSec * 1e7 * ncpu) : double.NaN;
                if (p.ThreadCpu != null) row["game_thread"] = BusiestThread(p, dtSec);
                if (group == null)
                {
                    if (!double.IsNaN(cpu)) Accum(others, p.Name, cpu);
                    continue;
                }
                Accum(cpuBy, group, cpu);
                Accum(memBy, group, p.PrivateBytes / 1048576.0);
                double[] g;
                if (gpuByPid != null && gpuByPid.TryGetValue(p.Pid, out g))
                {
                    Accum(gpuBy, group, g[0]);
                    Accum(encBy, group, g[1]);
                }
            }
            // forget processes that are gone
            var dead = new List<long>();
            foreach (long k in lastCpu.Keys) if (!seen.Contains(k)) dead.Add(k);
            foreach (long k in dead) lastCpu.Remove(k);

            // What is left of the whole, so that programs that ended since the last sample count too.
            if (warm && listTotal > 0) row["other_cpu"] = Math.Max(0, 100.0 * listBusy / listTotal - cpuBy.Values.Where(x => !double.IsNaN(x)).Sum());
            TopOthers = string.Join(", ", others.Where(kv => kv.Value >= 1).OrderByDescending(kv => kv.Value).Take(3).Select(kv => kv.Key + " " + Fmt.Num(Math.Round(kv.Value)) + " %"));
            foreach (var kv in cpuBy) row[kv.Key + "_cpu"] = kv.Value;
            foreach (var kv in memBy) row[kv.Key + "_mb"] = kv.Value;
            double v;
            if (gpuBy.TryGetValue("vrchat", out v)) row["vrchat_gpu"] = v;
            if (gpuBy.TryGetValue("vrcomp", out v)) row["vrcomp_gpu"] = v;
            // NewLink's, ALVR's and Steam Link's drivers encode inside SteamVR's server.
            if (encBy.TryGetValue("vrserver", out v)) row["vrserver_enc"] = v;
            if (encBy.TryGetValue("streamer", out v)) row["streamer_enc"] = v;

            // Other programs using the hardware video encoder compete with the stream's (Discord Clips, OBS, ShadowPlay...).
            OtherEncoders = new string[0];
            if (gpuByPid != null && gpuByPid.Count > 0)
            {
                var byPid = new Dictionary<int, string>();
                foreach (var p in snap) byPid[p.Pid] = p.Name;
                double other = 0;
                var users = new List<string>();
                foreach (var kv in gpuByPid)
                {
                    string name;
                    if (kv.Value[1] < 0.5 || !byPid.TryGetValue(kv.Key, out name)) continue;
                    // csrss.exe: Windows itself, seen at 1 to 5 % while only the stream encodes.
                    if (string.Equals(name, "csrss.exe", StringComparison.OrdinalIgnoreCase) || Array.Exists(EncoderExes, x => string.Equals(name, x, StringComparison.OrdinalIgnoreCase))) continue;
                    other += kv.Value[1];
                    users.Add(name + " " + Math.Round(kv.Value[1]) + "%");
                }
                row["other_enc"] = other;
                OtherEncoders = users.ToArray();
            }
        }

        public string[] OtherEncoders = new string[0];

        /// <summary>The processor time of the game's busiest thread, in % of one processor (NaN the first time).</summary>
        double BusiestThread(ProcInfo p, double dtSec)
        {
            double max = double.NaN;
            if (lastThreads != null && lastThreadsPid == p.Pid && dtSec > 0)
                foreach (var kv in p.ThreadCpu)
                {
                    long prev;
                    if (!lastThreads.TryGetValue(kv.Key, out prev)) continue;
                    double v = (kv.Value - prev) / (dtSec * 1e5);
                    if (!(v <= max)) max = v;
                }
            lastThreads = p.ThreadCpu;
            lastThreadsPid = p.Pid;
            return max;
        }

        static void Accum(Dictionary<string, double> d, string k, double v)
        {
            if (double.IsNaN(v)) { if (!d.ContainsKey(k)) d[k] = double.NaN; return; }
            double o;
            if (!d.TryGetValue(k, out o) || double.IsNaN(o)) d[k] = v; else d[k] = o + v;
        }

        static string GroupOf(string image)
        {
            if (image == null) return null;
            foreach (var g in Groups)
                foreach (string n in g.Value)
                    if (string.Equals(n, image, StringComparison.OrdinalIgnoreCase)) return g.Key;
            return null;
        }
    }

    /// <summary>Throughput and errors on the adapter that reaches the headset, plus global TCP/UDP counters.</summary>
    internal sealed class NetSampler : IDisposable
    {
        const int RowSize = 1352;
        readonly IntPtr row2 = Marshal.AllocHGlobal(2048);
        int ifIndex = -1;
        bool have;
        ulong lastOut, lastIn, lastErr;
        long lastRetrans = -1, lastUdpOut = -1, lastUdpErr = -1;
        public string NicName = "";
        public string NicDescription = "";
        public double LinkMbps = double.NaN;

        public bool SelectFor(IPAddress target)
        {
            if (target == null) return false;
            uint idx;
            uint addr = BitConverter.ToUInt32(target.GetAddressBytes(), 0);
            if (Native.GetBestInterface(addr, out idx) != 0) return false;
            if ((int)idx == ifIndex) return false;
            ifIndex = (int)idx;
            have = false;
            if (Read())
            {
                NicName = Marshal.PtrToStringUni(row2 + 28);
                NicDescription = Marshal.PtrToStringUni(row2 + 542);
                LinkMbps = (ulong)Marshal.ReadInt64(row2, 1192) / 1e6;
            }
            return true;
        }

        /// <summary>Forget the previous counters so the first sample of a session is not a long-interval delta.</summary>
        public void Reset()
        {
            have = false;
            lastRetrans = lastUdpOut = lastUdpErr = -1;
        }

        bool Read()
        {
            for (int i = 0; i < 2048; i += 8) Marshal.WriteInt64(row2, i, 0);
            Marshal.WriteInt32(row2, 8, ifIndex);
            return Native.GetIfEntry2(row2) == 0;
        }

        public void Sample(Dictionary<string, double> row, double dt)
        {
            if (ifIndex >= 0 && Read())
            {
                ulong outO = (ulong)Marshal.ReadInt64(row2, 1280);
                ulong inO = (ulong)Marshal.ReadInt64(row2, 1208);
                ulong err = (ulong)Marshal.ReadInt64(row2, 1232) + (ulong)Marshal.ReadInt64(row2, 1240)
                          + (ulong)Marshal.ReadInt64(row2, 1304) + (ulong)Marshal.ReadInt64(row2, 1312);
                if (have && dt > 0 && outO >= lastOut && inO >= lastIn && err >= lastErr)   // counters reset with the adapter: skip that second
                {
                    row["net_tx_mbps"] = (outO - lastOut) * 8.0 / dt / 1e6;
                    row["net_rx_mbps"] = (inO - lastIn) * 8.0 / dt / 1e6;
                    row["net_err"] = err - lastErr;
                }
                lastOut = outO; lastIn = inO; lastErr = err; have = true;
            }
            try
            {
                var gp = IPGlobalProperties.GetIPGlobalProperties();
                long r = gp.GetTcpIPv4Statistics().SegmentsResent;
                if (lastRetrans >= 0) row["tcp_retrans"] = Wrap(r - lastRetrans);
                lastRetrans = r;
                var u = gp.GetUdpIPv4Statistics();
                long uo = u.DatagramsSent, ue = u.IncomingDatagramsWithErrors + u.IncomingDatagramsDiscarded;
                if (lastUdpOut >= 0 && dt > 0) row["udp_tx_pps"] = Wrap(uo - lastUdpOut) / dt;
                if (lastUdpErr >= 0) row["udp_rx_err"] = Wrap(ue - lastUdpErr);
                lastUdpOut = uo; lastUdpErr = ue;
            }
            catch (Exception ex) { Log.ErrorOnce("netstat", "TCP/UDP statistics failed", ex); }
        }

        static long Wrap(long d) { return d < 0 ? d + (1L << 32) : d; }

        public void Dispose() { Marshal.FreeHGlobal(row2); }
    }

    internal static class HeadsetFinder
    {
        /// <summary>A private or link-local IPv4 address.</summary>
        public static bool IsLan(IPAddress ip)
        {
            var b = ip.GetAddressBytes();
            return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254));
        }

        /// <summary>The headset is the LAN peer of an established TCP connection of this process (the streamer's HeadsetPeerExe).</summary>
        public static IPAddress FromProcess(int processId)
        {
            if (processId <= 0) return null;
            int size = 0;
            Native.GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 4, 0);
            if (size <= 0) return null;
            size += 4096;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (Native.GetExtendedTcpTable(buf, ref size, false, 2, 4, 0) != 0) return null;
                int n = Marshal.ReadInt32(buf, 0);
                for (int i = 0; i < n; i++)
                {
                    IntPtr r = buf + 4 + i * 24;
                    int state = Marshal.ReadInt32(r, 0);
                    uint remote = (uint)Marshal.ReadInt32(r, 12);
                    int pid = Marshal.ReadInt32(r, 20);
                    if (pid != processId || state != 5 || remote == 0) continue;   // 5 = ESTABLISHED
                    var ip = new IPAddress(remote);
                    if (!IsLan(ip)) continue;   // these processes also talk to Internet servers
                    return ip;
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
            return null;
        }
    }

    /// <summary>ICMP ping to the headset at a fixed rate, aggregated per second.</summary>
    internal sealed class Pinger
    {
        readonly int hz;
        volatile IPAddress target;
        volatile bool enabled, stop;
        Thread thread;
        readonly object lk = new object();
        int sent, lost, max;
        long sum;

        public Pinger(int hz) { this.hz = hz; }

        public IPAddress Target { get { return target; } set { target = value; } }
        public bool Enabled { get { return enabled; } set { enabled = value; } }

        public void Start()
        {
            if (hz <= 0) return;
            thread = new Thread(Loop) { IsBackground = true, Name = "ping", Priority = ThreadPriority.AboveNormal };
            thread.Start();
        }

        public void Stop() { stop = true; }

        void Loop()
        {
            var ping = new Ping();
            var sw = Stopwatch.StartNew();
            long period = 1000 / hz, next = 0;
            while (!stop)
            {
                next += period;
                IPAddress t = target;
                if (enabled && t != null)
                {
                    try
                    {
                        var r = ping.Send(t, 500);
                        lock (lk)
                        {
                            sent++;
                            if (r.Status == IPStatus.Success) { sum += r.RoundtripTime; if (r.RoundtripTime > max) max = (int)r.RoundtripTime; }
                            else lost++;
                        }
                    }
                    catch { lock (lk) { sent++; lost++; } }
                }
                long wait = next - sw.ElapsedMilliseconds;
                if (wait > 0) Thread.Sleep((int)wait); else next = sw.ElapsedMilliseconds;
            }
        }

        public void Drain(Dictionary<string, double> row)
        {
            lock (lk)
            {
                if (sent > 0)
                {
                    int ok = sent - lost;
                    if (ok > 0) { row["ping_avg"] = (double)sum / ok; row["ping_max"] = max; }
                    row["ping_loss"] = lost;
                }
                sent = lost = max = 0;
                sum = 0;
            }
        }
    }
}
