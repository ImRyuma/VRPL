using System;
using System.Collections.Generic;
using System.IO;

namespace VRPerformanceLogger
{
    /// <summary>
    /// Virtual Desktop (Guy Godin). Its PC streamer shows its statistics only in the headset's performance overlay and
    /// publishes no documented log format or local API for them, so this source records what is reliable without one:
    /// it is detected, its streamer process is measured (streamer_cpu, streamer_mb, streamer_enc, other_enc without it),
    /// its crashes become incidents and the headset IP comes from its TCP connection. The stream itself is measured
    /// by SteamVR's frame timing (vr_* columns), like for any streamer.
    /// TODO: stream statistics (frame rate, latency, bitrate) if Virtual Desktop ever writes them to a file or a local
    /// API; the headset IP when the streamer only keeps UDP sockets open; VDXR (its OpenXR runtime) sessions bypass
    /// SteamVR entirely, so neither SteamVR's frame timing nor a SteamVR session applies to them.
    /// </summary>
    internal sealed class VirtualDesktopStreamer : StreamerSource
    {
        public override string Id { get { return "vd"; } }
        public override string Name { get { return "Virtual Desktop"; } }
        public override string[] DetectProcesses { get { return new[] { "VirtualDesktop.Streamer" }; } }
        public override string[] HmdSystemHints { get { return new[] { "virtualdesktop", "virtual desktop" }; } }
        public override string[] KeyProcesses { get { return new[] { "virtualdesktop.streamer", "virtualdesktop.service" }; } }
        public override string[] EncoderExes { get { return new[] { "VirtualDesktop.Streamer.exe" }; } }
        public override string PcExe { get { return "VirtualDesktop.Streamer.exe"; } }
        public override string HeadsetPeerExe { get { return "VirtualDesktop.Streamer.exe"; } }
        // TODO: Virtual Desktop's crash dump folder (Windows' own %LOCALAPPDATA%\CrashDumps is always watched).
    }

    /// <summary>
    /// Steam Link (Valve's headset app, streaming through SteamVR's own "vrlink" driver inside vrserver.exe). The driver
    /// logs to Steam\logs\driver_vrlink.txt in SteamVR's log format: its warnings and errors become events and its
    /// errors count in drv_err. It is detected from the headset's driver name ("vrlink"), because the driver is loaded
    /// with every SteamVR start, whatever streams. The stream is measured by SteamVR's frame timing (vr_* columns).
    /// TODO: Steam Link's own statistics (bitrate, latency, decode time) are only shown in its headset overlay; parse
    /// them here if driver_vrlink.txt turns out to log them during a stream (no sample was available when this was written).
    /// </summary>
    internal sealed class SteamLinkStreamer : StreamerSource
    {
        public SteamLinkStreamer()
        {
            string steam = Core.FindSteam();
            Logs.Add(new LogSource("vrlink", Path.Combine(steam, @"logs\driver_vrlink.txt"), Parsers.SteamLink));
        }

        public override string Id { get { return "steamlink"; } }
        public override string Name { get { return "Steam Link"; } }
        public override string[] HmdSystemHints { get { return new[] { "vrlink" }; } }
        public override string HeadsetPeerExe { get { return null; } }   // UDP only
        public override bool Detect(List<ProcInfo> snap) { return false; }   // only the headset's driver name tells
    }
}
