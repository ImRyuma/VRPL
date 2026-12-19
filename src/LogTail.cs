using System;
using System.IO;
using System.Linq;
using System.Text;

namespace VRPerformanceLogger
{
    /// <summary>
    /// Follows one log file: reads the new bytes about once a second, splits lines and hands them to a parser.
    /// The file is opened with full sharing (read/write/delete) and closed after each read, so the writer can
    /// rotate or rename it at any time. A new file at the same path (rotation) is detected by its file ID.
    /// </summary>
    internal sealed class LogSource
    {
        static readonly Encoding Utf8 = new UTF8Encoding(false, false);
        const int MaxReadPerPoll = 4 << 20;

        public readonly string Id;
        public readonly string FixedPath;       // single file, or null
        public readonly string Dir, Pattern;   // newest file matching Pattern in Dir
        public Action<LogSource, string> Parse;
        public Func<string, bool> KeepRaw;      // null keeps every line in the raw copy
        public Func<string, bool> Accept;       // extra file-name filter for Pattern sources

        public string CurrentPath;
        public StreamWriter Raw;                // set while a session is recording
        ulong fileId;
        long pos = -1;
        byte[] carry = new byte[0];
        DateTime lastResolveUtc = DateTime.MinValue;

        /// <summary>Forgets the read position: the next poll starts at the end of the newest file (a streamer followed again).</summary>
        public void SkipToEnd()
        {
            CurrentPath = FixedPath;
            lastResolveUtc = DateTime.MinValue;
            pos = -1;
            fileId = 0;
            carry = new byte[0];
        }

        public LogSource(string id, string fixedPath, Action<LogSource, string> parse)
        {
            Id = id; FixedPath = fixedPath; Parse = parse; CurrentPath = fixedPath;
        }

        public LogSource(string id, string dir, string pattern, Action<LogSource, string> parse)
        {
            Id = id; Dir = dir; Pattern = pattern; Parse = parse;
        }

        void Resolve()
        {
            if (FixedPath != null) return;
            if (CurrentPath != null && (DateTime.UtcNow - lastResolveUtc).TotalSeconds < 10) return;
            lastResolveUtc = DateTime.UtcNow;
            string newest = Newest();
            if (newest == null || string.Equals(newest, CurrentPath, StringComparison.OrdinalIgnoreCase)) return;
            bool first = CurrentPath == null;
            CurrentPath = newest;
            fileId = 0;
            carry = new byte[0];
            pos = first ? -1 : 0;   // a newer file appeared while running: read it from the start
            if (!first) Log.Info(Id + ": now following " + newest);
        }

        string Newest()
        {
            try
            {
                if (!Directory.Exists(Dir)) return null;
                var f = new DirectoryInfo(Dir).GetFiles(Pattern).Where(x => Accept == null || Accept(x.Name))
                    .OrderByDescending(x => x.LastWriteTimeUtc).FirstOrDefault();
                return f == null ? null : f.FullName;
            }
            catch { return null; }
        }

        FileStream Open(string path)
        {
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        public void Poll()
        {
            Resolve();
            if (CurrentPath == null) return;
            FileStream fs = Open(CurrentPath);
            if (fs == null) return;
            using (fs)
            {
                ulong id = Native.FileId(fs.SafeFileHandle);
                long len = fs.Length;
                if (pos < 0) { pos = len; fileId = id; return; }          // first open: start at the end
                if (fileId != 0 && id != 0 && id != fileId) { pos = 0; carry = new byte[0]; }   // rotated
                fileId = id;
                if (len < pos) { pos = 0; carry = new byte[0]; }            // truncated
                if (len == pos) return;
                int toRead = (int)Math.Min(len - pos, MaxReadPerPoll);
                fs.Seek(pos, SeekOrigin.Begin);
                byte[] buf = new byte[carry.Length + toRead];
                Buffer.BlockCopy(carry, 0, buf, 0, carry.Length);
                int got = 0;
                while (got < toRead)
                {
                    int n = fs.Read(buf, carry.Length + got, toRead - got);
                    if (n <= 0) break;
                    got += n;
                }
                pos += got;
                Split(buf, carry.Length + got);
            }
        }

        void Split(byte[] buf, int total)
        {
            int start = 0;
            for (int i = 0; i < total; i++)
            {
                if (buf[i] != (byte)'\n') continue;
                int end = i;
                if (end > start && buf[end - 1] == (byte)'\r') end--;
                Handle(Utf8.GetString(buf, start, end - start));
                start = i + 1;
            }
            int rest = total - start;
            if (rest > (1 << 20)) { Handle(Utf8.GetString(buf, start, rest)); rest = 0; start = total; }
            carry = new byte[rest];
            Buffer.BlockCopy(buf, start, carry, 0, rest);
        }

        void Handle(string line)
        {
            if (line.Length == 0) return;
            var raw = Raw;
            if (raw != null && (KeepRaw == null || KeepRaw(line)))
            {
                try { raw.WriteLine(line); } catch { }
            }
            if (Parse == null) return;
            try { Parse(this, line); }
            catch (Exception ex) { Log.ErrorOnce("parse:" + Id, "parser failed on " + Id + " line: " + Fmt.Trunc(line, 200), ex); }
        }

        /// <summary>Last maxBytes of the current file, keeping only the lines the raw filter keeps.</summary>
        public string ReadTailFiltered(int maxBytes)
        {
            string text = ReadTail(maxBytes);
            if (string.IsNullOrEmpty(text) || KeepRaw == null) return text;
            var sb = new StringBuilder(text.Length);
            foreach (string line in text.Split('\n'))
            {
                string l = line.TrimEnd('\r');
                if (l.Length > 0 && KeepRaw(l)) sb.Append(l).Append('\n');
            }
            return sb.ToString();
        }

        /// <summary>Last maxBytes of the current file as text (for incident snapshots and session context).</summary>
        public string ReadTail(int maxBytes)
        {
            Resolve();
            if (CurrentPath == null) return null;
            FileStream fs = Open(CurrentPath);
            if (fs == null) return null;
            using (fs)
            {
                long len = fs.Length;
                long from = Math.Max(0, len - maxBytes);
                fs.Seek(from, SeekOrigin.Begin);
                var buf = new byte[len - from];
                int got = 0;
                while (got < buf.Length)
                {
                    int n = fs.Read(buf, got, buf.Length - got);
                    if (n <= 0) break;
                    got += n;
                }
                int skip = 0;
                if (from > 0) { while (skip < got && buf[skip] != (byte)'\n') skip++; skip++; }
                if (skip >= got) return "";
                return Utf8.GetString(buf, skip, got - skip);
            }
        }

        /// <summary>Feeds the last maxBytes of the file through the parser (self-test only).</summary>
        public int ParseTail(int maxBytes)
        {
            string text = ReadTail(maxBytes);
            if (text == null) return -1;
            int n = 0;
            foreach (string line in text.Split('\n'))
            {
                string l = line.TrimEnd('\r');
                if (l.Length == 0) continue;
                n++;
                if (Parse != null) Parse(this, l);
            }
            return n;
        }
    }
}
