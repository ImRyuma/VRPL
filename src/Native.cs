using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VRPerformanceLogger
{
    /// <summary>Win32 / NT calls used by the logger. All of them work without administrator rights.</summary>
    internal static class Native
    {
        [DllImport("user32.dll")]
        public static extern bool AllowSetForegroundWindow(int processId);

        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint STILL_ACTIVE = 259;

        [DllImport("ntdll.dll")]
        public static extern int NtQuerySystemInformation(int infoClass, IntPtr info, int length, out int returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        public const int SW_SHOWNORMAL = 1;

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr window, int command);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        [DllImport("iphlpapi.dll")]
        public static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int af, int tableClass, int reserved);

        [DllImport("iphlpapi.dll")]
        public static extern uint GetBestInterface(uint destAddr, out uint bestIfIndex);

        /// <summary>Fills a MIB_IF_ROW2 (1352 bytes on x64). InterfaceLuid must be 0 and InterfaceIndex set.</summary>
        [DllImport("iphlpapi.dll")]
        public static extern uint GetIfEntry2(IntPtr row);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

        [DllImport("user32.dll")]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr handle);

        // FILETIME members are two DWORDs, so the native struct is 4-byte aligned.
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct BY_HANDLE_FILE_INFORMATION
        {
            public uint FileAttributes;
            public long CreationTime;
            public long LastAccessTime;
            public long LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetFileInformationByHandle(SafeFileHandle file, out BY_HANDLE_FILE_INFORMATION info);

        public static ulong FileId(SafeFileHandle h)
        {
            BY_HANDLE_FILE_INFORMATION info;
            if (!GetFileInformationByHandle(h, out info)) return 0;
            return ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        }
    }

    internal sealed class ProcInfo
    {
        public int Pid;
        public int ParentPid;
        public string Name;          // image name, e.g. "vrserver.exe"
        public long CpuTime;         // user + kernel, 100 ns units
        public long CreateTime;      // FILETIME
        public long WorkingSet;
        public long PrivateBytes;
        public int Handles;
        public int Threads;
        public Dictionary<int, long> ThreadCpu;   // thread id -> user + kernel time, for the watched process only
    }

    /// <summary>
    /// Process list through NtQuerySystemInformation(SystemProcessInformation), the call Task Manager uses.
    /// It returns CPU time and memory for every process, elevated and SYSTEM ones included, without opening them.
    /// </summary>
    internal static class ProcessSnapshot
    {
        static IntPtr buf = IntPtr.Zero;
        static int bufSize;
        static readonly object Lock = new object();
        /// <summary>The process whose threads are read too (the game), 0 = none.</summary>
        public static volatile int WatchPid;

        public static List<ProcInfo> Take()
        {
            lock (Lock)
            {
                if (buf == IntPtr.Zero) { bufSize = 1 << 20; buf = Marshal.AllocHGlobal(bufSize); }
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    int needed;
                    int st = Native.NtQuerySystemInformation(5, buf, bufSize, out needed);
                    if (st == unchecked((int)0xC0000004)) // STATUS_INFO_LENGTH_MISMATCH
                    {
                        Marshal.FreeHGlobal(buf);
                        bufSize = Math.Max(needed + (1 << 16), bufSize * 2);
                        buf = Marshal.AllocHGlobal(bufSize);
                        continue;
                    }
                    if (st != 0) throw new InvalidOperationException("NtQuerySystemInformation failed: 0x" + st.ToString("X8"));
                    return Parse();
                }
                throw new InvalidOperationException("NtQuerySystemInformation: buffer keeps growing");
            }
        }

        // SYSTEM_PROCESS_INFORMATION layout on x64.
        static List<ProcInfo> Parse()
        {
            var list = new List<ProcInfo>(512);
            long offset = 0;
            while (true)
            {
                IntPtr p = new IntPtr(buf.ToInt64() + offset);
                int next = Marshal.ReadInt32(p, 0);
                var pi = new ProcInfo();
                pi.Threads = Marshal.ReadInt32(p, 4);
                pi.CreateTime = Marshal.ReadInt64(p, 32);
                pi.CpuTime = Marshal.ReadInt64(p, 40) + Marshal.ReadInt64(p, 48);
                int nameBytes = Marshal.ReadInt16(p, 56) & 0xFFFF;
                IntPtr namePtr = Marshal.ReadIntPtr(p, 64);
                pi.Pid = (int)Marshal.ReadInt64(p, 80);
                pi.ParentPid = (int)Marshal.ReadInt64(p, 88);
                pi.Handles = Marshal.ReadInt32(p, 96);
                pi.WorkingSet = Marshal.ReadInt64(p, 144);
                pi.PrivateBytes = Marshal.ReadInt64(p, 200);
                if (namePtr != IntPtr.Zero && nameBytes > 0) pi.Name = Marshal.PtrToStringUni(namePtr, nameBytes / 2);
                else pi.Name = pi.Pid == 0 ? "Idle" : "System";
                if (pi.Pid != 0 && pi.Pid == WatchPid)
                {
                    // SYSTEM_THREAD_INFORMATION entries follow the process: 80 bytes each, kernel and user time first, thread id at 48.
                    pi.ThreadCpu = new Dictionary<int, long>(pi.Threads);
                    for (int i = 0; i < pi.Threads; i++)
                    {
                        int at = 256 + i * 80;
                        pi.ThreadCpu[(int)Marshal.ReadInt64(p, at + 48)] = Marshal.ReadInt64(p, at) + Marshal.ReadInt64(p, at + 8);
                    }
                }
                list.Add(pi);
                if (next == 0) break;
                offset += next;
            }
            return list;
        }
    }
}
