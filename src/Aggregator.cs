using System;
using System.Collections.Generic;

namespace VRPerformanceLogger
{
    /// <summary>
    /// Turns the 1 Hz samples into metrics.csv rows of sample_sec seconds (1 to 30). Detection, incidents and the
    /// session statistics keep using every second; only the rows written to disk are combined: averages, except
    /// counters (summed), peaks (max), floors (min), settings and states (last value) and bit masks (OR).
    /// "span_s" says how many seconds a row covers (more when a sampler was blocked), "drv_fps_min" keeps the worst second's frame rate.
    /// </summary>
    internal sealed class MetricsAggregator
    {
        public const int MinSec = 1, MaxSec = 30;
        int sampleSec = 1;
        public int SampleSec
        {
            get { return sampleSec; }
            set { sampleSec = Math.Max(MinSec, Math.Min(MaxSec, value)); }
        }

        readonly Dictionary<string, double> acc = new Dictionary<string, double>();
        readonly Dictionary<string, int> n = new Dictionary<string, int>();
        int seconds;
        DateTime first;

        /// <summary>First second of the row returned last.</summary>
        public DateTime LastStart;

        /// <summary>Adds one second; returns the finished row when the window is full (its start in LastStart), else null.</summary>
        public Dictionary<string, double> Add(DateTime now, Dictionary<string, double> row)
        {
            double covered;
            int span = row.TryGetValue("span_s", out covered) && covered > 1 ? (int)covered : 1;
            if (seconds == 0) first = now.AddSeconds(1 - span);
            double fps;
            if (row.TryGetValue("drv_fps", out fps)) Fold("drv_fps_min", fps);
            foreach (var kv in row) Fold(kv.Key, kv.Value);
            seconds += span;
            return seconds >= sampleSec ? Flush() : null;
        }

        /// <summary>The row built from the seconds collected so far (end of a session), or null when there are none.</summary>
        public Dictionary<string, double> Flush()
        {
            if (seconds == 0) return null;
            var o = new Dictionary<string, double>();
            foreach (var kv in acc)
            {
                string k = kv.Key;
                o[k] = Columns.SumOver.Contains(k) || Columns.MaxOver.Contains(k) || Columns.MinOver.Contains(k) || Columns.LastOf.Contains(k)
                       || Columns.OrOver.Contains(k) ? kv.Value : kv.Value / n[k];
            }
            o["span_s"] = seconds;
            LastStart = first;
            acc.Clear(); n.Clear(); seconds = 0;
            return o;
        }

        public void Reset() { acc.Clear(); n.Clear(); seconds = 0; }

        void Fold(string k, double v)
        {
            if (double.IsNaN(v) || k == "span_s") return;
            double o;
            if (!acc.TryGetValue(k, out o)) { acc[k] = v; n[k] = 1; return; }
            n[k]++;
            if (Columns.SumOver.Contains(k)) acc[k] = o + v;
            else if (Columns.MaxOver.Contains(k)) acc[k] = Math.Max(o, v);
            else if (Columns.MinOver.Contains(k)) acc[k] = Math.Min(o, v);
            else if (Columns.LastOf.Contains(k)) acc[k] = v;
            else if (Columns.OrOver.Contains(k)) acc[k] = (double)((ulong)o | (ulong)v);
            else acc[k] = o + v;
        }
    }
}
