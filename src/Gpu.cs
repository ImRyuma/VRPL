using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace VRPerformanceLogger
{
    /// <summary>One graphics adapter as Windows sees it (WDDM), whatever its vendor.</summary>
    internal sealed class GpuAdapter
    {
        public long Luid;
        public string Name = "";
        public int VendorId, DeviceId;
        public string Vendor = "other";
        public bool Software, Integrated;
        public double DedicatedMB, SharedMB;
        public string Driver = "";
        public double TempWarnC = double.NaN;

        /// <summary>The "luid_0x..._0x..." part of the GPU performance counter instance names.</summary>
        public string LuidTag { get { return "luid_0x" + ((uint)(Luid >> 32)).ToString("X8") + "_0x" + ((uint)Luid).ToString("X8"); } }

        public static string VendorOf(int id)
        {
            switch (id)
            {
                case 0x10DE: return "nvidia";
                case 0x1002: case 0x1022: return "amd";
                case 0x8086: return "intel";
                case 0x5143: return "qualcomm";
                case 0x1414: return "microsoft";
                default: return "other";
            }
        }
    }

    /// <summary>
    /// GPU metrics for every vendor (NVIDIA, AMD, Intel, Qualcomm), read the way Task Manager reads them:
    /// the WDDM kernel interface (D3DKMT in gdi32.dll) for the adapter list, temperature, fan, power and clocks, and the
    /// "GPU Engine" / "GPU Adapter Memory" performance counters for engine loads and memory. No admin rights, no vendor
    /// SDK. NVML stays the richer source on NVIDIA cards: what it already wrote in a row is never overwritten.
    /// </summary>
    internal sealed class GpuSampler
    {
        // ------------------------------------------------------------------ D3DKMT
        [StructLayout(LayoutKind.Sequential)] struct LUID { public uint Low; public int High; }
        [StructLayout(LayoutKind.Sequential)] struct ADAPTERINFO { public uint hAdapter; public LUID Luid; public uint NumOfSources; public int PrecisePresent; }
        [StructLayout(LayoutKind.Sequential)] struct ENUMADAPTERS2 { public uint NumAdapters; public IntPtr pAdapters; }
        [StructLayout(LayoutKind.Sequential)] struct QUERYADAPTERINFO { public uint hAdapter; public int Type; public IntPtr pData; public uint DataSize; }
        [StructLayout(LayoutKind.Sequential)] struct CLOSEADAPTER { public uint hAdapter; }
        [StructLayout(LayoutKind.Sequential)] struct OPENFROMLUID { public LUID Luid; public uint hAdapter; }

        [StructLayout(LayoutKind.Sequential)]
        struct ADAPTER_PERFDATA
        {
            public uint PhysicalAdapterIndex;
            public ulong MemoryFrequency, MaxMemoryFrequency, MaxMemoryFrequencyOC, MemoryBandwidth, PCIEBandwidth;
            public uint FanRPM, Power, Temperature;
            public byte PowerStateOverride;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct ADAPTER_PERFDATACAPS
        {
            public uint PhysicalAdapterIndex;
            public ulong MaxMemoryBandwidth, MaxPCIEBandwidth;
            public uint MaxFanRPM, TemperatureMax, TemperatureWarning;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct NODE_PERFDATA
        {
            public uint NodeOrdinal, PhysicalAdapterIndex;
            public ulong Frequency, MaxFrequency, MaxFrequencyOC;
            public uint Voltage, VoltageMax, VoltageMaxOC;
            public ulong MaxTransitionLatency;
        }
        [StructLayout(LayoutKind.Sequential)] struct DEVICE_IDS { public uint PhysicalAdapterIndex, VendorID, DeviceID, SubVendorID, SubSystemID, RevisionID, BusType; }
        [StructLayout(LayoutKind.Sequential)] struct SEGMENTSIZE { public ulong DedicatedVideo, DedicatedSystem, SharedSystem; }

        const int Q_GETSEGMENTSIZE = 3, Q_REGISTRYINFO = 8, Q_ADAPTERTYPE = 15, Q_UMD_DRIVER_VERSION = 18,
                  Q_DEVICEIDS = 31, Q_NODEPERFDATA = 61, Q_PERFDATA = 62, Q_PERFDATA_CAPS = 63;

        [DllImport("gdi32.dll")] static extern int D3DKMTEnumAdapters2(ref ENUMADAPTERS2 e);
        [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref QUERYADAPTERINFO q);
        [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref CLOSEADAPTER c);
        [DllImport("gdi32.dll")] static extern int D3DKMTOpenAdapterFromLuid(ref OPENFROMLUID o);

        static bool Query<T>(uint h, int type, ref T data) where T : struct
        {
            int size = Marshal.SizeOf(typeof(T));
            IntPtr p = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(data, p, false);
                var q = new QUERYADAPTERINFO { hAdapter = h, Type = type, pData = p, DataSize = (uint)size };
                if (D3DKMTQueryAdapterInfo(ref q) != 0) return false;
                data = (T)Marshal.PtrToStructure(p, typeof(T));
                return true;
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        static string QueryName(uint h)
        {
            const int size = 4 * 260 * 2;
            IntPtr p = Marshal.AllocHGlobal(size);
            try
            {
                for (int i = 0; i < size; i++) Marshal.WriteByte(p, i, 0);
                var q = new QUERYADAPTERINFO { hAdapter = h, Type = Q_REGISTRYINFO, pData = p, DataSize = size };
                return D3DKMTQueryAdapterInfo(ref q) == 0 ? (Marshal.PtrToStringUni(p) ?? "").Trim() : "";
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        static long ToLong(LUID l) { return ((long)l.High << 32) | l.Low; }
        static LUID ToLuid(long v) { return new LUID { Low = (uint)v, High = (int)(v >> 32) }; }

        static uint Open(long luid)
        {
            var o = new OPENFROMLUID { Luid = ToLuid(luid) };
            return D3DKMTOpenAdapterFromLuid(ref o) == 0 ? o.hAdapter : 0;
        }
        static void Close(uint h) { if (h == 0) return; var c = new CLOSEADAPTER { hAdapter = h }; D3DKMTCloseAdapter(ref c); }

        /// <summary>Every hardware adapter, the one used for VR first (most dedicated memory, discrete before integrated).</summary>
        public static List<GpuAdapter> Enumerate()
        {
            var list = new List<GpuAdapter>();
            try
            {
                var e = new ENUMADAPTERS2();
                if (D3DKMTEnumAdapters2(ref e) != 0 || e.NumAdapters == 0) return list;
                int sz = Marshal.SizeOf(typeof(ADAPTERINFO));
                e.pAdapters = Marshal.AllocHGlobal(sz * (int)e.NumAdapters);
                try
                {
                    if (D3DKMTEnumAdapters2(ref e) != 0) return list;
                    for (int i = 0; i < e.NumAdapters; i++)
                    {
                        var ai = (ADAPTERINFO)Marshal.PtrToStructure(e.pAdapters + i * sz, typeof(ADAPTERINFO));
                        try { list.Add(Describe(ai.hAdapter, ToLong(ai.Luid))); }
                        catch (Exception ex) { Log.ErrorOnce("gpu-describe", "GPU adapter query failed", ex); }
                        finally { Close(ai.hAdapter); }
                    }
                }
                finally { Marshal.FreeHGlobal(e.pAdapters); }
            }
            catch (EntryPointNotFoundException) { }   // Windows older than 8
            catch (DllNotFoundException) { }
            list = list.GroupBy(a => a.Luid).Select(g => g.First()).Where(a => !a.Software).ToList();
            return list.OrderBy(a => a.Integrated).ThenByDescending(a => a.DedicatedMB).ToList();
        }

        static GpuAdapter Describe(uint h, long luid)
        {
            var a = new GpuAdapter { Luid = luid, Name = QueryName(h) };
            var ids = new DEVICE_IDS();
            if (Query(h, Q_DEVICEIDS, ref ids)) { a.VendorId = (int)ids.VendorID; a.DeviceId = (int)ids.DeviceID; }
            a.Vendor = GpuAdapter.VendorOf(a.VendorId);
            uint type = 0;
            if (Query(h, Q_ADAPTERTYPE, ref type))
            {
                a.Software = (type & (1u << 2)) != 0 || (type & 1u) == 0;   // software device, or no rendering at all
                a.Integrated = (type & (1u << 5)) != 0;                      // HybridIntegrated
            }
            if (a.VendorId == 0x1414) a.Software = true;                     // Microsoft Basic Render Driver
            var seg = new SEGMENTSIZE();
            if (Query(h, Q_GETSEGMENTSIZE, ref seg)) { a.DedicatedMB = seg.DedicatedVideo / 1048576.0; a.SharedMB = seg.SharedSystem / 1048576.0; }
            // An integrated GPU has little or no memory of its own even when the hybrid flag is not set.
            if (!a.Integrated && a.DedicatedMB < 600 && (a.Vendor == "intel" || a.Vendor == "amd" || a.Vendor == "qualcomm")) a.Integrated = true;
            long ver = 0;
            if (Query(h, Q_UMD_DRIVER_VERSION, ref ver) && ver != 0)
                a.Driver = ((ver >> 48) & 0xFFFF) + "." + ((ver >> 32) & 0xFFFF) + "." + ((ver >> 16) & 0xFFFF) + "." + (ver & 0xFFFF);
            var caps = new ADAPTER_PERFDATACAPS();
            if (Query(h, Q_PERFDATA_CAPS, ref caps) && caps.TemperatureWarning > 0) a.TempWarnC = caps.TemperatureWarning / 10.0;
            return a;
        }

        // ------------------------------------------------------------------ sampler

        public readonly List<GpuAdapter> Adapters;
        public GpuAdapter Main { get { return Adapters.Count > 0 ? Adapters[0] : null; } }
        uint hMain;
        DateTime lastOpenUtc = DateTime.MinValue, lastCountersUtc = DateTime.MinValue;
        bool perfOk = true, nodeOk = true, perfSeen, countersAsked;
        PerformanceCounterCategory memory;
        volatile PerformanceCounterCategory engines;   // set last, once both are open
        readonly Dictionary<string, CounterSample> lastEngine = new Dictionary<string, CounterSample>();

        public GpuSampler()
        {
            Adapters = Enumerate();
            if (Main != null) hMain = Open(Main.Luid);
        }

        /// <summary>Opens Windows' GPU counters in the background (1 to 4 s the first time); Sample uses them once they are ready.</summary>
        public void LoadCounters()
        {
            if (countersAsked) return;
            countersAsked = true;
            ThreadPool.QueueUserWorkItem(x =>
            {
                try
                {
                    if (PerformanceCounterCategory.Exists("GPU Adapter Memory")) memory = new PerformanceCounterCategory("GPU Adapter Memory");
                    if (PerformanceCounterCategory.Exists("GPU Engine")) engines = new PerformanceCounterCategory("GPU Engine");
                }
                catch (Exception ex) { Log.ErrorOnce("gpu-counters", "GPU performance counters unavailable", ex); }
            });
        }

        public string Describe()
        {
            if (Adapters.Count == 0) return "no hardware GPU found through WDDM";
            return string.Join("; ", Adapters.Select(a => a.Name + " (" + a.Vendor + (a.Integrated ? ", integrated" : "") + ", "
                + Fmt.Num(Math.Round(a.DedicatedMB)) + " MB, driver " + (a.Driver.Length > 0 ? a.Driver : "?") + ")"));
        }

        /// <summary>
        /// Adds the main adapter's values that are not in the row yet. gpuByPid, when not null and empty, gets
        /// pid -> {3D %, encoder %} from the counters (what NVML gives on NVIDIA). counters: false skips the engines'
        /// counters (about 6 ms of CPU a read) when NVML already measures the load; the memory's are always read.
        /// </summary>
        public void Sample(Dictionary<string, double> row, Dictionary<int, double[]> gpuByPid, bool counters)
        {
            var main = Main;
            if (main == null) return;
            Put(row, "gpu_vendor", VendorCode(main.Vendor));
            if (hMain != 0 && perfOk)
            {
                var pd = new ADAPTER_PERFDATA();
                if (Query(hMain, Q_PERFDATA, ref pd))
                {
                    perfSeen = true;
                    // Temperature is in tenths of a degree, Power in tenths of a percent of the board's limit; 0 means "not reported".
                    if (pd.Temperature > 0 && pd.Temperature < 2000) Put(row, "gpu_temp", pd.Temperature / 10.0);
                    if (pd.FanRPM > 0) Put(row, "gpu_fan_rpm", pd.FanRPM);
                    if (pd.Power > 0) Put(row, "gpu_pwr_pct", pd.Power / 10.0);
                    if (pd.MemoryFrequency > 0) Put(row, "mem_clk", pd.MemoryFrequency / 1e6);
                }
                else if (!perfSeen) perfOk = false;   // driver older than WDDM 2.7 or not reporting it
                else { Close(hMain); hMain = 0; }   // it worked before: the driver restarted
            }
            else if (perfSeen && hMain == 0 && (DateTime.UtcNow - lastOpenUtc).TotalSeconds >= 10)
            {
                lastOpenUtc = DateTime.UtcNow;
                var again = Enumerate().FirstOrDefault(a => a.VendorId == main.VendorId && a.DeviceId == main.DeviceId);
                if (again != null) { main.Luid = again.Luid; hMain = Open(main.Luid); }   // a new driver gives the card a new id
            }
            if (hMain != 0 && nodeOk)
            {
                var nd = new NODE_PERFDATA { NodeOrdinal = 0 };
                if (Query(hMain, Q_NODEPERFDATA, ref nd) && nd.Frequency > 0) Put(row, "gpu_clk", nd.Frequency / 1e6);
                else if (!perfSeen) nodeOk = false;
            }
            LoadCounters();
            SampleMemory(main, row);
            if (counters && engines != null) SampleCounters(main, row, gpuByPid);
        }

        static double VendorCode(string v)
        {
            switch (v) { case "nvidia": return 1; case "amd": return 2; case "intel": return 3; case "qualcomm": return 4; default: return 0; }
        }

        static void Put(Dictionary<string, double> row, string k, double v)
        {
            if (!double.IsNaN(v) && !row.ContainsKey(k)) row[k] = v;
        }

        void SampleCounters(GpuAdapter main, Dictionary<string, double> row, Dictionary<int, double[]> gpuByPid)
        {
            string tag = main.LuidTag.ToLowerInvariant();
            try
            {
                // Read again after a pause: the difference would cover all of it.
                if ((DateTime.UtcNow - lastCountersUtc).TotalSeconds > 5) lastEngine.Clear();
                lastCountersUtc = DateTime.UtcNow;
                var data = engines.ReadCategory();
                var util = data["Utilization Percentage"];
                if (util == null) return;
                var byEngine = new Dictionary<string, double>();   // "eng_3" -> sum over processes
                var engType = new Dictionary<string, string>();
                var perPid = new Dictionary<int, double[]>();
                var seen = new HashSet<string>();
                foreach (InstanceData inst in util.Values)
                {
                    string name = inst.InstanceName.ToLowerInvariant();
                    seen.Add(name);
                    CounterSample prev;
                    bool had = lastEngine.TryGetValue(name, out prev);
                    lastEngine[name] = inst.Sample;
                    if (!had || name.IndexOf(tag, StringComparison.Ordinal) < 0) continue;
                    double v = CounterSample.Calculate(prev, inst.Sample);
                    if (double.IsNaN(v) || v < 0) continue;
                    string eng = Part(name, "eng_"), type = Part(name, "engtype_");
                    if (eng == null) continue;
                    double o; byEngine.TryGetValue(eng, out o); byEngine[eng] = o + v;
                    engType[eng] = type ?? "";
                    int pid;
                    string ps = Part(name, "pid_");
                    if (ps != null && int.TryParse(ps, out pid))
                    {
                        double[] pv;
                        if (!perPid.TryGetValue(pid, out pv)) perPid[pid] = pv = new double[2];
                        if (IsEncoder(type)) pv[1] += v; else if (type == "3d" || type == "compute") pv[0] = Math.Max(pv[0], v);
                    }
                }
                foreach (var k in lastEngine.Keys.Where(k => !seen.Contains(k)).ToList()) lastEngine.Remove(k);
                if (byEngine.Count == 0) return;
                // Like Task Manager: the GPU load is that of its busiest engine.
                Put(row, "gpu_util", Math.Min(100, byEngine.Values.Max()));
                var enc = byEngine.Where(kv => IsEncoder(engType[kv.Key])).Select(kv => kv.Value).ToList();
                if (enc.Count > 0) Put(row, "enc_util", Math.Min(100, enc.Max()));
                var dec = byEngine.Where(kv => engType[kv.Key].Contains("decode")).Select(kv => kv.Value).ToList();
                if (dec.Count > 0) Put(row, "dec_util", Math.Min(100, dec.Max()));
                if (gpuByPid != null && gpuByPid.Count == 0)
                    foreach (var kv in perPid) gpuByPid[kv.Key] = new[] { Math.Round(Math.Min(100, kv.Value[0])), Math.Round(Math.Min(100, kv.Value[1])) };
            }
            catch (Exception ex) { Log.ErrorOnce("gpu-engine", "GPU engine counters failed", ex); }
        }

        /// <summary>Video memory in use, and what the programs keep in the RAM for the GPU (video memory that overflows ends there).</summary>
        void SampleMemory(GpuAdapter main, Dictionary<string, double> row)
        {
            if (memory == null) return;
            string tag = main.LuidTag.ToLowerInvariant();
            try
            {
                var mem = memory.ReadCategory();
                foreach (var pair in new[] { new[] { "Dedicated Usage", "vram_mb" }, new[] { "Shared Usage", "gpu_shared_mb" } })
                {
                    var c = mem[pair[0]];
                    if (c == null) continue;
                    foreach (InstanceData inst in c.Values)
                        if (inst.InstanceName.ToLowerInvariant().IndexOf(tag, StringComparison.Ordinal) >= 0) { Put(row, pair[1], inst.RawValue / 1048576.0); break; }
                }
            }
            catch (Exception ex) { Log.ErrorOnce("gpu-memory", "GPU memory counters failed", ex); }
        }

        /// <summary>Hardware video encoder engines: "VideoEncode" (NVIDIA, Intel), "VideoCodec" (AMD VCN, encode and decode).</summary>
        static bool IsEncoder(string type) { return type != null && (type.Contains("encode") || type.Contains("codec")); }

        /// <summary>Value after "key" up to the next "_" in an instance name such as pid_12_luid_0x0_0x1_phys_0_eng_3_engtype_3d.</summary>
        static string Part(string name, string key)
        {
            int i = name.IndexOf(key, StringComparison.Ordinal);
            if (i < 0) return null;
            i += key.Length;
            if (key == "engtype_") return name.Substring(i).Replace(" ", "");
            int j = name.IndexOf('_', i);
            return j < 0 ? name.Substring(i) : name.Substring(i, j - i);
        }
    }

    /// <summary>Actual CPU clock: base frequency times "% Processor Performance" (turbo shows above 100 %).</summary>
    internal sealed class CpuClock
    {
        readonly PerformanceCounter perf;
        readonly double baseMhz;

        public CpuClock()
        {
            try
            {
                object mhz = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "~MHz", null);
                baseMhz = mhz is int ? (int)mhz : double.NaN;
                perf = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total", true);
                perf.NextValue();
            }
            catch (Exception) { perf = null; }
        }

        public double BaseMhz { get { return baseMhz; } }

        public void Sample(Dictionary<string, double> row)
        {
            if (perf == null || double.IsNaN(baseMhz)) return;
            try { double p = perf.NextValue(); if (p > 0) row["cpu_mhz"] = Math.Round(baseMhz * p / 100.0); }
            catch (Exception ex) { Log.ErrorOnce("cpu-clock", "CPU clock counter failed", ex); }
        }
    }
}
