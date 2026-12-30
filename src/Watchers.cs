using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Text;

namespace VRPerformanceLogger
{
    /// <summary>Start / exit of the watched processes, with exit codes when the process can be opened.</summary>
    internal sealed class ProcessWatcher
    {
        sealed class Item
        {
            public int Pid;
            public string Name;
            public long Create;
            public IntPtr Handle;
            public DateTime Start;
            public bool Main;
        }

        readonly Core core;
        readonly HashSet<string> names;
        readonly Dictionary<int, Item> items = new Dictionary<int, Item>();
        bool primed;

        public ProcessWatcher(Core core, IEnumerable<string> watch)
        {
            this.core = core;
            names = new HashSet<string>(watch.Select(Norm), StringComparer.OrdinalIgnoreCase);
        }

        public static string Norm(string n)
        {
            n = (n ?? "").Trim();
            return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n.Substring(0, n.Length - 4) : n;
        }

        public void Update(List<ProcInfo> snap)
        {
            var byPid = new Dictionary<int, ProcInfo>(snap.Count);
            foreach (var p in snap) byPid[p.Pid] = p;
            var seen = new HashSet<int>();
            foreach (var p in snap)
            {
                string n = Norm(p.Name);
                if (!names.Contains(n)) continue;
                seen.Add(p.Pid);
                Item it;
                if (items.TryGetValue(p.Pid, out it))
                {
                    if (it.Create == p.CreateTime) continue;
                    Exited(it);   // PID reused
                }
                ProcInfo parent;
                string parentName = byPid.TryGetValue(p.ParentPid, out parent) ? parent.Name : null;
                it = new Item
                {
                    Pid = p.Pid, Name = n, Create = p.CreateTime, Start = DateTime.FromFileTime(p.CreateTime),
                    Main = parentName == null || !Norm(parentName).Equals(n, StringComparison.OrdinalIgnoreCase),
                    Handle = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, p.Pid)
                };
                items[p.Pid] = it;
                if (primed) core.OnProcessStart(it.Name, it.Pid, it.Main, parentName, p.ParentPid);
            }
            foreach (var it in items.Values.Where(i => !seen.Contains(i.Pid)).ToList()) Exited(it);
            if (!primed)
            {
                primed = true;
                core.Emit("process", "initial", "info", "watched processes at start: " + string.Join(", ", items.Values.Select(i => i.Name + "(" + i.Pid + ")")), null, 10, null);
            }
        }

        void Exited(Item it)
        {
            items.Remove(it.Pid);
            long? code = null;
            DateTime at = DateTime.Now;
            if (it.Handle != IntPtr.Zero)
            {
                uint c;
                if (Native.GetExitCodeProcess(it.Handle, out c) && c != Native.STILL_ACTIVE)
                {
                    code = c;
                    long created, exited, kernel, user;   // the real end: the programs are only listed every 5 seconds
                    if (Native.GetProcessTimes(it.Handle, out created, out exited, out kernel, out user) && exited > 0) at = DateTime.FromFileTime(exited);
                }
                Native.CloseHandle(it.Handle);
            }
            core.OnProcessExit(it.Name, it.Pid, it.Main, code, at - it.Start, at);
        }

        public string[] Running() { return items.Values.Select(i => i.Name + "(" + i.Pid + (i.Main ? "" : ",child") + ")").ToArray(); }
    }

    /// <summary>Errors and warnings from the Application and System event logs, as they are written.</summary>
    internal sealed class EventWatchers : IDisposable
    {
        readonly Core core;
        readonly List<EventLogWatcher> watchers = new List<EventLogWatcher>();
        static readonly HashSet<string> Quiet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Microsoft-Windows-DistributedCOM", "Microsoft-Windows-Configuration-Change-Monitor",
            "Microsoft-Windows-Perflib"   // written because the logger opens Windows' performance counters
        };

        public EventWatchers(Core core) { this.core = core; }

        public void Start()
        {
            Add("Application", "*[System[(Level=1 or Level=2 or Level=3) or (EventID=1000 or EventID=1001 or EventID=1002)]]");
            Add("System", "*[System[(Level=1 or Level=2 or Level=3)]]");
        }

        void Add(string log, string xpath)
        {
            try
            {
                var w = new EventLogWatcher(new EventLogQuery(log, PathType.LogName, xpath));
                w.EventRecordWritten += (s, e) => { if (e.EventRecord != null) Handle(log, e.EventRecord); };
                w.Enabled = true;
                watchers.Add(w);
            }
            catch (Exception ex) { Log.Error("event log watcher " + log + " failed", ex); }
        }

        void Handle(string log, EventRecord r)
        {
            try
            {
                string provider = r.ProviderName ?? "";
                if (Quiet.Contains(provider)) return;
                string msg = null;
                try { msg = r.FormatDescription(); } catch { }
                if (string.IsNullOrEmpty(msg))
                {
                    try { msg = string.Join(" | ", r.Properties.Select(p => Convert.ToString(p.Value))); } catch { msg = ""; }
                }
                msg = Fmt.Trunc((msg ?? "").Replace("\r", " ").Replace("\n", " "), 800);
                int id = r.Id;
                string lvl = r.Level == 1 ? "critical" : r.Level == 2 ? "error" : r.Level == 3 ? "warning" : "info";
                core.OnWindowsEvent(log, provider, id, lvl, msg, r.TimeCreated);
            }
            catch (Exception ex) { Log.ErrorOnce("evt", "event handling failed", ex); }
        }

        public void Dispose() { foreach (var w in watchers) { try { w.Enabled = false; w.Dispose(); } catch { } } }
    }

    /// <summary>New crash dumps written by Windows, SteamVR, VRChat or the streamers (StreamerSource.CrashFolders).</summary>
    internal sealed class DumpWatcher : IDisposable
    {
        readonly Core core;
        readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();

        readonly string[] extra;

        public DumpWatcher(Core core, IEnumerable<string> streamerFolders)
        {
            this.core = core;
            extra = streamerFolders.ToArray();
        }

        public static string[] Folders()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string temp = Path.GetTempPath();
            return new[]
            {
                Path.Combine(local, "CrashDumps"),
                Path.Combine(temp, @"VRChat\VRChat\Crashes"),
                Path.Combine(Core.FindSteam(), "dumps"),
            };
        }

        public string[] All() { return Folders().Concat(extra).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(); }

        public void Start()
        {
            foreach (string dir in All())
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    var w = new FileSystemWatcher(dir) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName };
                    w.Created += (s, e) => OnCreated(e.FullPath);
                    w.EnableRaisingEvents = true;
                    watchers.Add(w);
                }
                catch (Exception ex) { Log.ErrorOnce("dumpw:" + dir, "cannot watch " + dir, ex); }
            }
        }

        void OnCreated(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".dmp" && ext != ".mdmp" && ext != ".txt" && ext != ".json" && ext != ".log" && ext != ".zip") return;
            core.Post(() => core.OnCrashFile(path));
        }

        public void Dispose() { foreach (var w in watchers) { try { w.EnableRaisingEvents = false; w.Dispose(); } catch { } } }
    }

    /// <summary>
    /// SteamVR's settings file (drivers' sections included) and the active streamer's settings files: snapshot at
    /// session start and a diff on every change.
    /// </summary>
    internal sealed class SettingsWatcher
    {
        sealed class Watched
        {
            public string Id, Path;
            public DateTime Mtime;
            public SortedDictionary<string, string> Flat;
            public Func<string, bool> Keep;
        }

        readonly Core core;
        readonly List<Watched> files = new List<Watched>();

        public static readonly string SteamVrSettings = Path.Combine(Core.FindSteam(), @"config\steamvr.vrsettings");

        public SettingsWatcher(Core core)
        {
            this.core = core;
            files.Add(new Watched
            {
                Id = "steamvr", Path = SteamVrSettings,
                Keep = k => (k.StartsWith("steamvr.") || k.StartsWith("steam.app.438100.") || k.StartsWith("GpuSpeed.") || k.StartsWith("power.")
                             || k.StartsWith("openvr.component.vrcompositor.") || k.StartsWith("driver_"))
                            && !k.Contains("lastVersionNotice") && !k.Contains("guidedTour") && !k.Contains("installID")
            });
        }

        /// <summary>Follows another settings file (a streamer's), every key kept.</summary>
        public void Add(string id, string path)
        {
            lock (files) if (!files.Any(f => f.Id == id)) files.Add(new Watched { Id = id, Path = path, Keep = k => true });
        }

        public void Remove(string id) { lock (files) files.RemoveAll(f => f.Id == id); }

        public IEnumerable<string> Ids { get { lock (files) return files.Select(f => f.Id).ToList(); } }

        public SortedDictionary<string, string> Current(string id)
        {
            var w = files.FirstOrDefault(f => f.Id == id);
            if (w == null) return null;
            if (w.Flat == null) Load(w, false);
            return w.Flat;
        }

        public string RawText(string id)
        {
            var w = files.FirstOrDefault(f => f.Id == id);
            try { return w != null && File.Exists(w.Path) ? ReadShared(w.Path) : null; } catch { return null; }
        }

        /// <summary>Reads a file without ever blocking the program that writes or replaces it.</summary>
        internal static string ReadShared(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8)) return sr.ReadToEnd();
        }

        public void Check()
        {
            foreach (var w in files.ToList())
            {
                try
                {
                    if (!File.Exists(w.Path)) continue;
                    DateTime mt = File.GetLastWriteTimeUtc(w.Path);
                    if (w.Flat != null && mt == w.Mtime) continue;
                    Load(w, w.Flat != null);
                }
                catch (Exception ex) { Log.ErrorOnce("settings:" + w.Id, "settings read failed " + w.Path, ex); }
            }
        }

        void Load(Watched w, bool diff)
        {
            if (!File.Exists(w.Path)) return;
            DateTime mt = File.GetLastWriteTimeUtc(w.Path);
            string text = ReadShared(w.Path);
            SortedDictionary<string, string> flat;
            try { flat = Json.Flatten(text); }
            catch { return; }   // file caught mid-write: retry next check
            var kept = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in flat) if (w.Keep(kv.Key)) kept[kv.Key] = kv.Value;
            var old = w.Flat;
            w.Flat = kept;
            w.Mtime = mt;
            if (!diff || old == null) return;
            var changes = new List<string>();
            foreach (var kv in kept)
            {
                string ov;
                if (!old.TryGetValue(kv.Key, out ov)) changes.Add(kv.Key + ": (none) -> " + kv.Value);
                else if (ov != kv.Value) changes.Add(kv.Key + ": " + ov + " -> " + kv.Value);
            }
            foreach (var kv in old) if (!kept.ContainsKey(kv.Key)) changes.Add(kv.Key + ": " + kv.Value + " -> (removed)");
            if (changes.Count == 0) return;
            core.OnSettingsChanged(w.Id, changes, text);
        }
    }
}
