using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace AudioBalance.Engine.Interop;

/// <summary>
/// Process parentage, via a Toolhelp32 snapshot.
///
/// This exists because of a bug found on the first real run. Modern applications are
/// multi-process: Discord runs six processes, Steam runs nine. The audio session can
/// belong to any one of them - Discord's was on a child, not the process you see in
/// Task Manager - and an application can own several sessions at once.
///
/// Process loopback capture takes a whole process *tree*, so we hear all of it. But
/// muting was per-session, so we muted one stream and left the rest playing, and the
/// result was every source audible twice: once from Windows, once from us.
///
/// So the engine needs to know which processes belong to the same application, both to
/// present one row per application and to mute every session that application owns.
///
/// Toolhelp32 rather than WMI: System.Management is a separate NuGet package on .NET 8,
/// and this keeps the engine dependency-free. It is also considerably faster, which
/// matters because this runs on every poll.
/// </summary>
internal static class ProcessTree
{
    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>One process: its parent and its image name.</summary>
    public readonly record struct Entry(int ProcessId, int ParentProcessId, string ImageName);

    /// <summary>
    /// Takes a snapshot of every running process. Call once per poll and pass the
    /// result around - taking a fresh snapshot per lookup would be wasteful and, worse,
    /// inconsistent, since processes come and go between calls.
    /// </summary>
    public static Dictionary<int, Entry> Snapshot()
    {
        var result = new Dictionary<int, Entry>();
        IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == InvalidHandle) return result;

        try
        {
            var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32FirstW(snapshot, ref entry)) return result;

            do
            {
                result[(int)entry.th32ProcessID] = new Entry(
                    (int)entry.th32ProcessID,
                    (int)entry.th32ParentProcessID,
                    entry.szExeFile);
            }
            while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return result;
    }

    /// <summary>
    /// Walks up from a process to the topmost ancestor still running the same
    /// executable, and calls that the application root.
    ///
    /// "Same executable name" is the grouping rule because it is the one that matches
    /// how these applications are actually built: Discord's helpers are Discord.exe,
    /// Firefox's content processes are firefox.exe, Chrome's renderers are chrome.exe.
    /// Walking all the way to the session leader instead would group every application
    /// under explorer.exe, which is obviously useless.
    /// </summary>
    public static int GetApplicationRoot(int processId, Dictionary<int, Entry> snapshot)
    {
        if (!snapshot.TryGetValue(processId, out Entry current)) return processId;

        int root = processId;
        var guard = new HashSet<int> { processId };   // PID reuse can, in theory, create a cycle

        while (snapshot.TryGetValue(current.ParentProcessId, out Entry parent) &&
               string.Equals(parent.ImageName, current.ImageName, StringComparison.OrdinalIgnoreCase) &&
               guard.Add(parent.ProcessId))
        {
            root = parent.ProcessId;
            current = parent;
        }

        return root;
    }

    /// <summary>The root plus every process descended from it, at any depth.</summary>
    public static HashSet<int> GetTree(int rootProcessId, Dictionary<int, Entry> snapshot)
    {
        var tree = new HashSet<int> { rootProcessId };

        // Repeat until nothing new is added, because the snapshot is not ordered
        // parent-before-child and a single pass would miss grandchildren.
        bool added = true;
        while (added)
        {
            added = false;
            foreach (Entry entry in snapshot.Values)
            {
                if (tree.Contains(entry.ProcessId)) continue;
                if (!tree.Contains(entry.ParentProcessId)) continue;
                tree.Add(entry.ProcessId);
                added = true;
            }
        }

        return tree;
    }
}
