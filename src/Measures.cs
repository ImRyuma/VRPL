using System;
using System.Collections.Generic;
using System.Linq;

namespace VRPerformanceLogger
{
    /// <summary>
    /// What is collected: "essential" (what the freeze alerts and their causes need), "standard", "full" or "custom" (a list of
    /// items). An item is one tick of the window's list: a metrics column and those that go with it, or a kind of file.
    /// </summary>
    internal static class Measures
    {
        public static readonly string[] Modes = { "essential", "standard", "full", "custom" };

        public sealed class Item
        {
            public string Group, Id;      // the viewer's group and curve, whose names the window shows
            public string[] Columns;
            public int Level;             // 0 from essential on, 1 from standard on, 2 full only
        }

        // "level group: item+column+column ...". Not listed: Always.
        static readonly string[] Table =
        {
            "0 perf: drv_fps+drv_fps_min+drv_fps_avg+enc_cfg_w+enc_cfg_kbps+enc_cfg_fps+enc_cfg_codec hmd_fps enc_skip_net",
            "1 perf: drv_enc_fps enc_wait enc_skip_busy hmd_replaced",
            "2 perf: hmd_app_fps hmd_stale+hmd_tear",
            "0 latency: enc_avg100_ms net_queue_ms",
            "1 latency: enc_lat_ms hmd_total_ms hmd_decode_ms drv_rtt_ms",
            "2 latency: hmd_render_ms hmd_encode_ms hmd_transport_ms hmd_slack_ms",
            "0 network: ping_avg+ping_max+ping_loss net_tx_mbps+net_rx_mbps+net_err+tcp_retrans+udp_tx_pps+udp_rx_err pose_gap_ms",
            "1 network: drv_kbps hmd_kbps hmd_rssi+hmd_tx_link+hmd_rx_link+hmd_freq",
            "2 network: frame_kb",
            "0 gpu: gpu_util+gpu_mem_util+pstate+throttle gpu_temp vram_mb",
            "1 gpu: enc_util+dec_util+nvenc_sess+nvenc_fps+nvenc_lat_us gpu_w+gpu_pwr_pct gpu_clk+mem_clk gpu_shared_mb",
            "2 gpu: gpu_fan_rpm",
            "0 system: cpu+ac_power ram_free_mb commit_pct",
            "1 system: other_cpu+other_enc game_thread cpu_mhz",
            "2 system: vrserver_cpu+vrserver_mb+vrserver_enc+vrcomp_cpu+vrcomp_mb+vrcomp_gpu+streamer_cpu+streamer_mb+streamer_enc",
            "0 steamvr: vr_dropped+vr_mispresent vr_reproj+vr_motion vr_app_gpu_ms+vr_app_gpu_ms_max vr_frame_ms+vr_frame_ms_max",
            "1 steamvr: vr_app_fps vr_cmp_gpu_ms+vr_cmp_cpu_ms",
            "1 vrchat: vrchat_cpu vrchat_gpu vrchat_mb vrc_players vrc_avatar_loads vrc_avatar_dl_mb",
            "2 vrchat: vrc_err+vrs_spam",
            "1 headset: hmd_batt+hmd_charging+hmd_batt_temp_c+batt_hmd+batt_left+batt_right+hmd_ctl_left+hmd_ctl_right hmd_thermal hmd_temp_c",
            "2 headset: hmd_load hmd_gpu_pct+hmd_cpu_pct+hmd_cpu_lvl+hmd_gpu_lvl",
            "2 context: pose_rec+sync_fail+dashboard+dash_open getframe_slow+task_delay_ms+audio_ovf+svc_err+drv_err",
            "1 files: logs",
            "2 files: programs"
        };

        /// <summary>What says that a session runs and that pictures are shown: in every mode.</summary>
        public static readonly string[] Always = { "span_s", "streaming", "vr_fps", "vr_hz", "gpu_vendor" };

        /// <summary>Columns that need every running program to be looked at.</summary>
        static readonly string[] OfPrograms = { "other_cpu", "game_thread", "vrserver_cpu", "vrchat_cpu", "vrchat_gpu", "vrchat_mb" };
        static readonly string[] OfProgramsGpu = { "other_cpu", "vrserver_cpu", "vrchat_gpu" };

        public static readonly List<Item> Items = Read();
        static readonly Dictionary<string, Item> ById = Items.ToDictionary(i => i.Id);

        static List<Item> Read()
        {
            var list = new List<Item>();
            foreach (string line in Table)
            {
                int colon = line.IndexOf(':');
                foreach (string item in line.Substring(colon + 1).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var c = item.Split('+');
                    list.Add(new Item { Group = line.Substring(2, colon - 2), Id = c[0], Columns = c, Level = line[0] - '0' });
                }
            }
            return list;
        }

        /// <summary>The items of a mode; custom: those of the user's list that exist.</summary>
        public static string[] Of(string mode, IEnumerable<string> custom)
        {
            if (mode == "custom") return custom.Where(ById.ContainsKey).Distinct().ToArray();
            int level = Array.IndexOf(Modes, mode);
            return Items.Where(i => i.Level <= level).Select(i => i.Id).ToArray();
        }

        // Replaced as a whole: the window's thread and the headset's read it while the recording thread changes it.
        static volatile HashSet<string> on = new HashSet<string>(Items.Select(i => i.Id));
        static volatile HashSet<string> off = new HashSet<string>();

        public static void Use(string[] items)
        {
            var now = new HashSet<string>(items);
            off = new HashSet<string>(Items.Where(i => !now.Contains(i.Id)).SelectMany(i => i.Columns));
            on = now;
        }

        /// <summary>The columns that are not collected: they stay empty.</summary>
        public static HashSet<string> Off { get { return off; } }

        public static bool On(string item) { return on.Contains(item); }
        public static bool AnyOf(string group) { var o = on; return Items.Any(i => i.Group == group && o.Contains(i.Id)); }
        public static bool Programs { get { return OfPrograms.Any(On); } }
        public static bool ProgramsGpu { get { return OfProgramsGpu.Any(On); } }
        public static bool Headset { get { var o = on; return Items.Any(i => o.Contains(i.Id) && i.Columns.Any(c => c.StartsWith("hmd_", StringComparison.Ordinal))); } }
    }
}
