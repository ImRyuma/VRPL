using System;
using System.Collections.Generic;
using System.Linq;

namespace VRPerformanceLogger
{
    /// <summary>
    /// What one streaming program (NewLink, PICO Connect, ALVR, Virtual Desktop, Steam Link...) tells about the stream.
    /// Exactly one source is active at a time: the one set by config.ini "streamer", or with "auto" the first one whose
    /// processes run (see StreamerRegistry). A source fills the metrics columns it knows and leaves the others empty, so
    /// every session keeps the same columns whatever streamed it; SteamVR's own frame timing (OpenVrBaseline) is
    /// recorded for every streamer.
    /// </summary>
    internal abstract class StreamerSource
    {
        protected Core C;
        /// <summary>Log files of this streamer, tailed while it is the active source.</summary>
        public readonly List<LogSource> Logs = new List<LogSource>();

        /// <summary>config.ini value ("newlink", "pico"...).</summary>
        public abstract string Id { get; }
        public abstract string Name { get; }

        /// <summary>Image names (without .exe) whose presence means this streamer is in use, for "auto".</summary>
        public virtual string[] DetectProcesses { get { return new string[0]; } }
        /// <summary>Substrings of the headset's SteamVR driver name (Prop_TrackingSystemName_String) that mean this streamer.</summary>
        public virtual string[] HmdSystemHints { get { return new string[0]; } }
        /// <summary>Lowercase process names (without .exe) whose crash or failed exit becomes an incident.</summary>
        public virtual string[] KeyProcesses { get { return new string[0]; } }
        /// <summary>Folders where this streamer writes crash dumps.</summary>
        public virtual string[] CrashFolders { get { return new string[0]; } }
        /// <summary>Processes that encode the stream on the GPU (their use is not counted in other_enc).</summary>
        public virtual string[] EncoderExes { get { return new[] { "vrserver.exe" }; } }
        /// <summary>The streamer's own PC process: streamer_cpu, streamer_mb, streamer_enc. Null when it lives in vrserver.</summary>
        public virtual string PcExe { get { return null; } }
        /// <summary>Process holding a TCP connection to the headset: the headset IP is its peer. Null when unknown (UDP only).</summary>
        public virtual string HeadsetPeerExe { get { return "vrserver.exe"; } }
        /// <summary>Extra logcat filter tags ("Tag:Level ") followed over adb.</summary>
        public virtual string LogcatTags { get { return ""; } }
        /// <summary>Settings files of this streamer (id, path): snapshot at session start and a diff on every change.</summary>
        public virtual KeyValuePair<string, string>[] SettingsFiles { get { return new KeyValuePair<string, string>[0]; } }

        /// <summary>True when this streamer is in use right now (processes, files it writes).</summary>
        public virtual bool Detect(List<ProcInfo> snap)
        {
            if (snap == null) return false;
            var names = DetectProcesses;
            return snap.Any(p => names.Any(n => string.Equals(p.Name, n + ".exe", StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>Gives the source its core without making it active (the self-test feeds it samples).</summary>
        internal void Bind(Core core) { C = core; }

        /// <summary>Becomes the active source: open what it reads.</summary>
        public virtual void Attach(Core core) { C = core; }
        /// <summary>Another source takes over (or the logger stops).</summary>
        public virtual void Detach() { }

        /// <summary>Called once a second on the core thread, recording or not.</summary>
        public virtual void Tick(DateTime utc) { }

        /// <summary>Adds this second's values to the row (only columns not already set). Called while recording.</summary>
        public virtual void Fill(Dictionary<string, double> row, DateTime utc) { }

        /// <summary>
        /// True while the streamer runs VR without SteamVR (NewLink's OpenXR runtime): a session is recorded meanwhile, as
        /// while vrserver.exe runs. Called once a second, recording or not.
        /// </summary>
        public virtual bool HoldsSession(DateTime utc) { return false; }

        /// <summary>Whether pictures go to the headset right now; null when the streamer does not tell (SteamVR's frame timing decides).</summary>
        public virtual bool? IsStreaming(Dictionary<string, double> row) { return null; }

        /// <summary>A session starts (mid = SteamVR was already running): rebuild state from the logs if needed.</summary>
        public virtual void OnSessionStart(bool mid) { }

        /// <summary>One headset logcat line (adb); true when it was this streamer's statistics.</summary>
        public virtual bool HmdLine(string line) { return false; }

        /// <summary>A watched process started (name without .exe).</summary>
        public virtual void OnProcessStart(string name, bool main) { }

        /// <summary>A watched process exited; true when the streamer handled it (no generic incident).</summary>
        public virtual bool OnProcessExit(string key, bool main, long? code, string detail) { return false; }

        /// <summary>Extra JSON fields for session.json "static.streamer" (version, settings...), without braces; or null.</summary>
        public virtual string StaticFields(SortedDictionary<string, string> steamSettings) { return null; }

        /// <summary>One line for the viewer's summary ("1632 px - 150 Mb/s - HEVC"), or null.</summary>
        public virtual string StreamSummary(SortedDictionary<string, string> steamSettings) { return null; }

        /// <summary>
        /// sessions.csv settings columns: resolution, bitrate_mbps, codec, auto_bitrate, asw, frame_buffer, sharpen,
        /// super_res, color_mode, quic, hand_tracking. Missing keys stay empty.
        /// </summary>
        public virtual void IndexCells(SortedDictionary<string, string> steamSettings, Dictionary<string, string> cells) { }

        protected static string Get(SortedDictionary<string, string> d, string k)
        {
            string v;
            return d != null && d.TryGetValue(k, out v) ? v : "";
        }
    }

    /// <summary>No streamer: the headset is wired, or the streamer is not supported. SteamVR's frame timing only.</summary>
    internal sealed class NoStreamer : StreamerSource
    {
        public override string Id { get { return "none"; } }
        public override string Name { get { return "none"; } }
        public override string[] EncoderExes { get { return new string[0]; } }
        public override string HeadsetPeerExe { get { return null; } }
    }

    /// <summary>The known sources, and the "auto" choice.</summary>
    internal static class StreamerRegistry
    {
        public static readonly string[] Ids = { "auto", "newlink", "pico", "alvr", "vd", "steamlink", "none" };

        /// <summary>In the order "auto" tries them.</summary>
        public static StreamerSource[] All()
        {
            return new StreamerSource[] { new NewLinkStreamer(), new PicoStreamer(), new AlvrStreamer(), new VirtualDesktopStreamer(), new SteamLinkStreamer(), new NoStreamer() };
        }

        /// <summary>
        /// "auto": the source the headset's SteamVR driver name points to (the most direct sign of what streams);
        /// else the first source whose processes or files show it in use; else none. A fixed setting always returns
        /// that source.
        /// </summary>
        public static StreamerSource Choose(string setting, StreamerSource[] all, List<ProcInfo> snap, string hmdSystem)
        {
            if (setting != "auto")
                return all.FirstOrDefault(s => s.Id == setting) ?? all.First(s => s.Id == "none");
            // NewLink's driver names the headset family (pico, oculus, vive), not itself: its fresh live files come first.
            foreach (var s in all) if (s.Id == "newlink" && s.Detect(snap)) return s;
            if (!string.IsNullOrEmpty(hmdSystem))
            {
                string h = hmdSystem.ToLowerInvariant();
                foreach (var s in all) if (s.HmdSystemHints.Any(x => h.Contains(x))) return s;
            }
            foreach (var s in all) if (s.Id != "none" && s.Detect(snap)) return s;
            return all.First(s => s.Id == "none");
        }
    }
}
