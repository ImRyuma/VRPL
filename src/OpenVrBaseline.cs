using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace VRPerformanceLogger
{
    /// <summary>
    /// Frame timing that SteamVR's compositor measures for whatever streams or displays the picture, read through
    /// OpenVR as a "background" application: it never starts SteamVR, never shows anything and needs no scene app of
    /// its own. It works the same with every streamer (or a wired headset), so it is the baseline every session gets.
    ///
    /// openvr_api.dll is loaded from the installed SteamVR runtime (bin\win64), so nothing of OpenVR is shipped.
    /// The function tables are used by index (FnTable:IVRSystem_026 / FnTable:IVRCompositor_029, the order of
    /// openvr_api.cs in Valve's OpenVR SDK, BSD-3-Clause). When SteamVR asks its applications to quit, the connection
    /// acknowledges and closes at once, so SteamVR never waits for the logger.
    /// </summary>
    internal sealed class OpenVrBaseline : IDisposable
    {
        const string SystemVersion = "IVRSystem_026", CompositorVersion = "IVRCompositor_029";
        const int AppBackground = 3;
        const int FrameTimingSize = 192, CumulativeSize = 112, EventSize = 64, MaxFrames = 256;   // more than the 128 SteamVR keeps
        const int VREvent_Quit = 700, VREvent_EnterStandby = 106, VREvent_LeaveStandby = 107;
        // IVRSystem_026 function table
        const int SysGetFloatProp = 23, SysGetStringProp = 28, SysPollNextEvent = 30, SysAcknowledgeQuitExiting = 47;
        // IVRCompositor_029 function table
        const int CmpGetFrameTimings = 11, CmpGetCumulativeStats = 13;

        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr LoadLibrary(string path);
        [DllImport("openvr_api", EntryPoint = "VR_InitInternal2", CallingConvention = CallingConvention.Cdecl)]
        static extern uint VR_InitInternal2(ref int error, int appType, [MarshalAs(UnmanagedType.LPStr)] string startupInfo);
        [DllImport("openvr_api", EntryPoint = "VR_ShutdownInternal", CallingConvention = CallingConvention.Cdecl)]
        static extern void VR_ShutdownInternal();
        [DllImport("openvr_api", EntryPoint = "VR_GetGenericInterface", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr VR_GetGenericInterface([MarshalAs(UnmanagedType.LPStr)] string version, ref int error);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint GetFrameTimingsFn(IntPtr timings, uint frames);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void GetCumulativeStatsFn(IntPtr stats, uint size);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] [return: MarshalAs(UnmanagedType.I1)] delegate bool PollNextEventFn(IntPtr ev, uint size);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void AcknowledgeQuitFn();
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate float GetFloatPropFn(uint device, int prop, ref int error);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint GetStringPropFn(uint device, int prop, StringBuilder value, uint size, ref int error);

        static bool dllLoaded;
        bool connected;
        GetFrameTimingsFn getFrameTimings;
        GetCumulativeStatsFn getCumulativeStats;
        PollNextEventFn pollNextEvent;
        AcknowledgeQuitFn acknowledgeQuit;
        GetFloatPropFn getFloatProp;
        GetStringPropFn getStringProp;
        readonly IntPtr frames = Marshal.AllocHGlobal(FrameTimingSize * MaxFrames);
        readonly IntPtr cumulative = Marshal.AllocHGlobal(CumulativeSize);
        readonly IntPtr ev = Marshal.AllocHGlobal(EventSize);
        uint lastFrameIndex;
        uint lastPid, lastSubmits;
        /// <summary>The process that draws the VR scene, 0 = unknown.</summary>
        public int ScenePid { get { return (int)lastPid; } }
        readonly Stopwatch sinceRead = new Stopwatch();
        DateTime lastAttemptUtc = DateTime.MinValue;
        public string Status = "not connected";
        /// <summary>The headset's driver as SteamVR names it (Prop_TrackingSystemName_String), e.g. "vrlink" for Steam Link.</summary>
        public string HmdSystem, HmdModel, HmdMaker;
        public double DisplayHz = double.NaN;
        public bool Connected { get { return connected; } }
        /// <summary>The headset sleeps (taken off): no new picture is normal.</summary>
        public bool Standby;

        /// <summary>The SteamVR runtime folder from openvrpaths.vrpath, else Steam's default one.</summary>
        public static string RuntimeDir(string steamDir)
        {
            try
            {
                string f = Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\openvr\openvrpaths.vrpath");
                if (File.Exists(f))
                {
                    var o = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(f)) as Dictionary<string, object>;
                    object rt;
                    if (o != null && o.TryGetValue("runtime", out rt) && rt is object[] && ((object[])rt).Length > 0)
                    {
                        string p = ((object[])rt)[0] as string;
                        if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) return p;
                    }
                }
            }
            catch { }
            return Path.Combine(steamDir, @"steamapps\common\SteamVR");
        }

        /// <summary>Connects when SteamVR runs (at most every 10 s); returns true when it just connected.</summary>
        public bool Connect(string steamDir)
        {
            if (connected || (DateTime.UtcNow - lastAttemptUtc).TotalSeconds < 10) return false;
            lastAttemptUtc = DateTime.UtcNow;
            try
            {
                if (!dllLoaded)
                {
                    string dll = Path.Combine(RuntimeDir(steamDir), @"bin\win64\openvr_api.dll");
                    if (!File.Exists(dll)) { Status = "openvr_api.dll not found in the SteamVR runtime"; return false; }
                    if (LoadLibrary(dll) == IntPtr.Zero) { Status = "openvr_api.dll could not be loaded (error " + Marshal.GetLastWin32Error() + ")"; return false; }
                    dllLoaded = true;
                }
                int err = 0;
                VR_InitInternal2(ref err, AppBackground, null);
                if (err != 0) { Status = "SteamVR refused the connection (error " + err + ")"; return false; }
                connected = true;
                IntPtr sys = Table(SystemVersion), cmp = Table(CompositorVersion);
                if (sys == IntPtr.Zero || cmp == IntPtr.Zero)
                {
                    Status = "this SteamVR has no " + (sys == IntPtr.Zero ? SystemVersion : CompositorVersion);
                    Disconnect();
                    return false;
                }
                pollNextEvent = Fn<PollNextEventFn>(sys, SysPollNextEvent);
                acknowledgeQuit = Fn<AcknowledgeQuitFn>(sys, SysAcknowledgeQuitExiting);
                getFloatProp = Fn<GetFloatPropFn>(sys, SysGetFloatProp);
                getStringProp = Fn<GetStringPropFn>(sys, SysGetStringProp);
                getFrameTimings = Fn<GetFrameTimingsFn>(cmp, CmpGetFrameTimings);
                getCumulativeStats = Fn<GetCumulativeStatsFn>(cmp, CmpGetCumulativeStats);
                lastFrameIndex = 0;
                lastPid = 0;
                Standby = false;
                ReadHmd();
                Status = "connected";
                return true;
            }
            catch (DllNotFoundException) { Status = "openvr_api.dll not available"; }
            catch (EntryPointNotFoundException) { Status = "openvr_api.dll too old"; }
            catch (Exception ex) { Status = "OpenVR failed: " + ex.Message; Disconnect(); }
            return false;
        }

        static IntPtr Table(string version)
        {
            int err = 0;
            IntPtr p = VR_GetGenericInterface("FnTable:" + version, ref err);
            return err == 0 ? p : IntPtr.Zero;
        }

        static T Fn<T>(IntPtr table, int index) where T : class
        {
            IntPtr f = Marshal.ReadIntPtr(table, index * IntPtr.Size);
            if (f == IntPtr.Zero) throw new InvalidOperationException("missing OpenVR function " + index);
            return Marshal.GetDelegateForFunctionPointer(f, typeof(T)) as T;
        }

        void ReadHmd()
        {
            HmdSystem = Prop(1000);   // Prop_TrackingSystemName_String
            HmdModel = Prop(1001);    // Prop_ModelNumber_String
            HmdMaker = Prop(1005);    // Prop_ManufacturerName_String
            int err = 0;
            float hz = getFloatProp(0, 2002, ref err);   // Prop_DisplayFrequency_Float
            DisplayHz = err == 0 && hz > 0 ? Math.Round(hz, 2) : double.NaN;
        }

        string Prop(int prop)
        {
            var sb = new StringBuilder(256);
            int err = 0;
            getStringProp(0, prop, sb, (uint)sb.Capacity, ref err);
            return err == 0 && sb.Length > 0 ? sb.ToString() : null;
        }

        public void Disconnect()
        {
            if (!connected) return;
            connected = false;
            try { VR_ShutdownInternal(); } catch { }
            Status = "not connected";
        }

        /// <summary>
        /// Handles SteamVR's events and adds the compositor's last second: vr_fps (frames the compositor showed),
        /// vr_app_fps (frames the application submitted), vr_dropped, vr_mispresent, vr_reproj (frames reprojected
        /// because the application was late), vr_motion (frames shown with motion smoothing), vr_app_gpu_ms (mean and
        /// max), vr_cmp_gpu_ms, vr_cmp_cpu_ms, vr_frame_ms (application frame interval), vr_hz. Returns false when
        /// SteamVR asked to quit (the connection is closed then).
        /// </summary>
        public bool Fill(Dictionary<string, double> row)
        {
            if (!connected) return true;
            try
            {
                while (pollNextEvent(ev, EventSize))
                {
                    int kind = Marshal.ReadInt32(ev, 0);
                    if (kind == VREvent_EnterStandby) Standby = true;
                    else if (kind == VREvent_LeaveStandby) Standby = false;
                    else if (kind == VREvent_Quit)
                    {
                        try { acknowledgeQuit(); } catch { }
                        Disconnect();
                        Status = "closed: SteamVR is quitting";
                        return false;
                    }
                }
                double sec = sinceRead.IsRunning ? Math.Max(0.1, sinceRead.Elapsed.TotalSeconds) : 1;   // a late tick covers more than a second
                sinceRead.Restart();
                Marshal.WriteInt32(frames, 0, FrameTimingSize);
                uint n = getFrameTimings(frames, MaxFrames);
                // The compositor restarted (its frame numbers start again): read from here on, as on the first read.
                if (n > 0 && lastFrameIndex != 0 && (uint)Marshal.ReadInt32(frames + (int)(n - 1) * FrameTimingSize, 4) < lastFrameIndex) lastFrameIndex = 0;
                int count = 0, dropped = 0, mis = 0, reproj = 0, motion = 0, appFrames = 0, ownFrames = 0;
                double appGpu = 0, appGpuMax = double.NaN, intervalMax = 0, cmpGpu = 0, cmpCpu = 0, interval = 0, firstAt = 0, lastAt = 0;
                uint newest = lastFrameIndex;
                for (int i = 0; i < n; i++)
                {
                    IntPtr f = frames + i * FrameTimingSize;
                    uint index = (uint)Marshal.ReadInt32(f, 4);
                    if (lastFrameIndex != 0 && index <= lastFrameIndex) continue;
                    if (index > newest) newest = index;
                    if (lastFrameIndex == 0) continue;   // first read: only remember where we are
                    lastAt = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(f, 24));
                    if (count++ == 0) firstAt = lastAt;
                    int presents = Marshal.ReadInt32(f, 8);
                    mis += Marshal.ReadInt32(f, 12);
                    dropped += Marshal.ReadInt32(f, 16);
                    int flags = Marshal.ReadInt32(f, 20);
                    if ((flags & 0x03) != 0) reproj++;    // ReprojectionReason_Cpu | ReprojectionReason_Gpu
                    if ((flags & 0x08) != 0) motion++;    // ReprojectionMotion
                    cmpGpu += Single(f, 44);
                    cmpCpu += Single(f, 48);
                    if (presents == 1 && Single(f, 56) <= 0) ownFrames++;   // SteamVR's own scene, no game: 0 ms would look like a perfect game
                    else if (presents == 1)               // first time this application frame is shown
                    {
                        appFrames++;
                        double g = Single(f, 32) + Single(f, 36);   // before and after its submit; offset 40 also counts the compositor
                        appGpu += g;
                        if (double.IsNaN(appGpuMax) || g > appGpuMax) appGpuMax = g;
                        interval += Single(f, 56);
                        intervalMax = Math.Max(intervalMax, Single(f, 56));
                    }
                }
                // No new frame since the last read is a picture that stands still, not an unknown value.
                if (lastFrameIndex != 0) row["vr_fps"] = Rate(count, sec, (int)n, firstAt, lastAt);
                lastFrameIndex = newest;
                if (count > 0)
                {
                    row["vr_dropped"] = dropped;
                    row["vr_mispresent"] = mis;
                    row["vr_reproj"] = reproj;
                    row["vr_motion"] = motion;
                    row["vr_cmp_gpu_ms"] = cmpGpu / count;
                    row["vr_cmp_cpu_ms"] = cmpCpu / count;
                    if (appFrames > 0)
                    {
                        row["vr_app_gpu_ms"] = appGpu / appFrames;
                        row["vr_app_gpu_ms_max"] = appGpuMax;
                        row["vr_frame_ms"] = interval / appFrames;
                        row["vr_frame_ms_max"] = intervalMax;
                    }
                }
                getCumulativeStats(cumulative, CumulativeSize);
                uint pid = (uint)Marshal.ReadInt32(cumulative, 0), submits = (uint)Marshal.ReadInt32(cumulative, 60);
                if (pid != 0 && pid == lastPid && submits >= lastSubmits && (appFrames > 0 || ownFrames == 0)) row["vr_app_fps"] = Math.Round((submits - lastSubmits) / sec);
                lastPid = pid;
                lastSubmits = submits;
                if (++fills % 10 == 0)   // the streamer may change the refresh rate during a session
                {
                    int err = 0;
                    float hz = getFloatProp(0, 2002, ref err);   // Prop_DisplayFrequency_Float
                    if (err == 0 && hz > 0) DisplayHz = Math.Round(hz, 2);
                }
                if (!double.IsNaN(DisplayHz)) row["vr_hz"] = DisplayHz;
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("openvr", "OpenVR read failed", ex);
                Disconnect();
            }
            return true;
        }

        /// <summary>
        /// Frames per second from the new frames of a read. When every frame SteamVR keeps is new, some were lost: the times of
        /// the first and last one tell the rate then.
        /// </summary>
        internal static double Rate(int fresh, double sec, int kept, double firstAt, double lastAt)
        {
            return Math.Round(fresh > 1 && fresh == kept && lastAt > firstAt ? (fresh - 1) / (lastAt - firstAt) : fresh / sec);
        }

        readonly float[] one = new float[1];
        long fills;

        double Single(IntPtr p, int offset)
        {
            Marshal.Copy(p + offset, one, 0, 1);   // no allocation: about 500 floats a second
            return one[0];
        }

        public void Dispose()
        {
            Disconnect();
            Marshal.FreeHGlobal(frames);
            Marshal.FreeHGlobal(cumulative);
            Marshal.FreeHGlobal(ev);
        }
    }
}
