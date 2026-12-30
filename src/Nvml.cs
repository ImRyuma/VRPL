using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace VRPerformanceLogger
{
    /// <summary>NVIDIA GPU metrics through nvml.dll (installed with the driver in System32).</summary>
    internal sealed class Nvml
    {
        const string Dll = "nvml.dll";

        [StructLayout(LayoutKind.Sequential)] struct Util { public uint gpu; public uint memory; }
        [StructLayout(LayoutKind.Sequential)] struct Mem { public ulong total; public ulong free; public ulong used; }
        [StructLayout(LayoutKind.Sequential)]
        struct ProcUtil { public uint pid; public ulong timeStamp; public uint smUtil; public uint memUtil; public uint encUtil; public uint decUtil; }

        [DllImport(Dll)] static extern int nvmlInit_v2();
        [DllImport(Dll)] static extern int nvmlShutdown();
        [DllImport(Dll)] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DllImport(Dll, CharSet = CharSet.Ansi)] static extern int nvmlDeviceGetName(IntPtr d, StringBuilder name, uint length);
        [DllImport(Dll, CharSet = CharSet.Ansi)] static extern int nvmlSystemGetDriverVersion(StringBuilder version, uint length);
        [DllImport(Dll)] static extern int nvmlDeviceGetUtilizationRates(IntPtr d, out Util u);
        [DllImport(Dll)] static extern int nvmlDeviceGetEncoderUtilization(IntPtr d, out uint util, out uint periodUs);
        [DllImport(Dll)] static extern int nvmlDeviceGetDecoderUtilization(IntPtr d, out uint util, out uint periodUs);
        [DllImport(Dll)] static extern int nvmlDeviceGetEncoderStats(IntPtr d, out uint sessions, out uint avgFps, out uint avgLatencyUs);
        [DllImport(Dll)] static extern int nvmlDeviceGetTemperature(IntPtr d, int sensor, out uint temp);
        [DllImport(Dll)] static extern int nvmlDeviceGetPowerUsage(IntPtr d, out uint milliwatts);
        [DllImport(Dll)] static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr d, out uint milliwatts);
        [DllImport(Dll)] static extern int nvmlDeviceGetClockInfo(IntPtr d, int type, out uint mhz);
        [DllImport(Dll)] static extern int nvmlDeviceGetPowerManagementLimitConstraints(IntPtr d, out uint minMilliwatts, out uint maxMilliwatts);
        [DllImport(Dll)] static extern int nvmlDeviceGetMemoryInfo(IntPtr d, out Mem m);
        [DllImport(Dll)] static extern int nvmlDeviceGetPerformanceState(IntPtr d, out int pstate);
        [DllImport(Dll)] static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr d, out ulong reasons);
        [DllImport(Dll)] static extern int nvmlDeviceGetProcessUtilization(IntPtr d, [Out] ProcUtil[] samples, ref uint count, ulong lastSeen);

        IntPtr dev;
        public bool Ok;
        public string Name = "";
        public string Driver = "";
        /// <summary>The power limit in force now (a laptop's mode or charger changes it), and the highest this GPU accepts.</summary>
        public double PowerLimitW = double.NaN, MaxPowerW = double.NaN;
        public double VramTotalMB = double.NaN;
        readonly HashSet<string> off = new HashSet<string>();
        ulong lastProcTs;
        bool loadSeen;
        int misses;   // seconds in a row without the GPU load

        /// <summary>NVML does not give the GPU load now (no NVIDIA GPU, not supported, or the driver restarted): Windows' counters do.</summary>
        public bool NoLoad { get { return !Ok || misses > 0; } }

        public bool Init()
        {
            Ok = false;
            try
            {
                if (nvmlInit_v2() != 0) return false;
                if (nvmlDeviceGetHandleByIndex_v2(0, out dev) != 0) return false;
                var sb = new StringBuilder(96);
                if (nvmlDeviceGetName(dev, sb, 96) == 0) Name = sb.ToString();
                sb = new StringBuilder(80);
                if (nvmlSystemGetDriverVersion(sb, 80) == 0) Driver = sb.ToString();
                uint mw, min;
                if (nvmlDeviceGetEnforcedPowerLimit(dev, out mw) == 0) PowerLimitW = mw / 1000.0;
                if (nvmlDeviceGetPowerManagementLimitConstraints(dev, out min, out mw) == 0) MaxPowerW = mw / 1000.0;
                Mem m;
                if (nvmlDeviceGetMemoryInfo(dev, out m) == 0) VramTotalMB = m.total / 1048576.0;
                Ok = true;
            }
            catch (DllNotFoundException) { Ok = false; }
            catch (EntryPointNotFoundException) { Ok = false; }
            return Ok;
        }

        // NOT_SUPPORTED (3) and FUNCTION_NOT_FOUND (13) disable the metric for good; other errors are retried.
        bool Good(string key, int rc)
        {
            if (rc == 0) return true;
            if (rc == 3 || rc == 13) off.Add(key);
            return false;
        }

        public void Sample(Dictionary<string, double> row)
        {
            // After a display driver reset the handle is dead and NVML answers "not supported": start again until it works.
            if (loadSeen && misses >= 10)
            {
                misses = 0;
                try { nvmlShutdown(); } catch (EntryPointNotFoundException) { }
                off.Clear();
                lastProcTs = 0;
                if (Init()) Log.Info("NVML started again (display driver reset)");
            }
            misses++;
            if (!Ok) return;
            try
            {
                uint a, b, c;
                if (!off.Contains("util")) { Util u; if (Good("util", nvmlDeviceGetUtilizationRates(dev, out u))) { row["gpu_util"] = u.gpu; row["gpu_mem_util"] = u.memory; loadSeen = true; misses = 0; } }
                if (!off.Contains("enc") && Good("enc", nvmlDeviceGetEncoderUtilization(dev, out a, out b))) row["enc_util"] = a;
                if (!off.Contains("dec") && Good("dec", nvmlDeviceGetDecoderUtilization(dev, out a, out b))) row["dec_util"] = a;
                if (!off.Contains("encstats") && Good("encstats", nvmlDeviceGetEncoderStats(dev, out a, out b, out c)))
                {
                    row["nvenc_sess"] = a; row["nvenc_fps"] = b; row["nvenc_lat_us"] = c;
                }
                if (!off.Contains("temp") && Good("temp", nvmlDeviceGetTemperature(dev, 0, out a))) row["gpu_temp"] = a;
                if (!off.Contains("power") && Good("power", nvmlDeviceGetPowerUsage(dev, out a))) row["gpu_w"] = a / 1000.0;
                if (!off.Contains("limit") && Good("limit", nvmlDeviceGetEnforcedPowerLimit(dev, out a))) PowerLimitW = a / 1000.0;
                if (!off.Contains("clk") && Good("clk", nvmlDeviceGetClockInfo(dev, 0, out a))) row["gpu_clk"] = a;
                if (!off.Contains("memclk") && Good("memclk", nvmlDeviceGetClockInfo(dev, 2, out a))) row["mem_clk"] = a;
                if (!off.Contains("mem")) { Mem m; if (Good("mem", nvmlDeviceGetMemoryInfo(dev, out m))) row["vram_mb"] = m.used / 1048576.0; }
                if (!off.Contains("pstate")) { int p; if (Good("pstate", nvmlDeviceGetPerformanceState(dev, out p))) row["pstate"] = p; }
                if (!off.Contains("throttle")) { ulong r; if (Good("throttle", nvmlDeviceGetCurrentClocksThrottleReasons(dev, out r))) row["throttle"] = r; }
            }
            catch (EntryPointNotFoundException ex) { Log.ErrorOnce("nvml-entry", "NVML entry point missing", ex); }
        }

        /// <summary>Per-process GPU use since the last call: pid -> {sm %, encoder %}. Empty when unsupported.</summary>
        public Dictionary<int, double[]> ProcessUtil()
        {
            var result = new Dictionary<int, double[]>();
            if (!Ok || off.Contains("proc")) return result;
            try
            {
                uint count = 0;
                int rc = nvmlDeviceGetProcessUtilization(dev, null, ref count, lastProcTs);
                if (rc == 6) return result; // NOT_FOUND: no sample since last time
                if (rc != 7 && rc != 0) { Good("proc", rc); return result; }
                if (count == 0) return result;
                var samples = new ProcUtil[count + 8];
                count = (uint)samples.Length;
                rc = nvmlDeviceGetProcessUtilization(dev, samples, ref count, lastProcTs);
                if (rc != 0) { Good("proc", rc); return result; }
                for (int i = 0; i < count; i++)
                {
                    var s = samples[i];
                    if (s.timeStamp > lastProcTs) lastProcTs = s.timeStamp;
                    double[] v;
                    if (!result.TryGetValue((int)s.pid, out v)) { v = new double[3]; result[(int)s.pid] = v; }
                    v[0] += s.smUtil;
                    v[1] += s.encUtil;
                    v[2]++;
                }
                foreach (var v in result.Values) { v[0] /= v[2]; v[1] /= v[2]; }   // the mean since the last call
            }
            catch (EntryPointNotFoundException) { off.Add("proc"); }
            return result;
        }
    }
}
