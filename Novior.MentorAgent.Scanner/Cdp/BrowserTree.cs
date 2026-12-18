using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Novior.MentorAgent.Scanner.Cdp;

/// <summary>
/// BUG-309: the scan's browser and the processes it started, found by their parent, also those its job does not hold
/// (<see cref="BrowserJob"/>). On a busy machine the browser could start its helpers before it was put in its job, and
/// they stayed out of it; the browser's sandbox does not let them be put in it afterwards. The profile is deleted only
/// once none of them runs: a handle to each, opened while it runs, tells when it has ended. Elsewhere than on Windows
/// it holds none.
/// </summary>
internal sealed class BrowserTree : IDisposable
{
    private readonly int _rootId;
    private readonly long _rootStart;
    private readonly Dictionary<int, SafeKernelHandle> _held = new();
    private bool _disposed;

    private BrowserTree(int rootId, long rootStart)
    {
        _rootId = rootId;
        _rootStart = rootStart;
    }

    /// <summary>
    /// The processes <paramref name="browser"/> started, and theirs, that run now; none when this is not Windows or the
    /// browser cannot be asked when it started.
    /// </summary>
    internal static BrowserTree Of(Process browser)
    {
        if (!OperatingSystem.IsWindows()) return new BrowserTree(0, long.MaxValue);
        try
        {
            if (!GetProcessTimes(browser.SafeHandle, out var created, out _, out _, out _))
                return new BrowserTree(0, long.MaxValue);
            var tree = new BrowserTree(browser.Id, created);
            tree.Hold();
            return tree;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return new BrowserTree(0, long.MaxValue);
        }
    }

    /// <summary>The ids of the processes held.</summary>
    internal IReadOnlyCollection<int> ProcessIds
    {
        get
        {
            lock (_held) return _held.Keys.ToArray();
        }
    }

    /// <summary>
    /// Holds a handle to each process of the browser's that runs now and is not held yet. A process started before the
    /// browser is not one of its own, whatever its parent's id says: that id was another process's before.
    /// </summary>
    internal void Hold()
    {
        if (!OperatingSystem.IsWindows() || _rootStart == long.MaxValue) return;
        lock (_held)
        {
            if (_disposed) return;
            foreach (var id in Descendants())
            {
                if (_held.ContainsKey(id)) continue;
                var process = OpenProcess(Synchronize | QueryLimitedInformation, false, (uint)id);
                if (process.IsInvalid || !GetProcessTimes(process, out var created, out _, out _, out _) || created < _rootStart)
                    process.Dispose();   // ended already, or not the browser's
                else
                    _held[id] = process;
            }
        }
    }

    /// <summary>Whether each process held has ended, so that none of them holds a file of the profile any more.</summary>
    internal bool Ended
    {
        get
        {
            lock (_held)
            {
                foreach (var process in _held.Values)
                    if (WaitForSingleObject(process, 0) == WaitTimeout) return false;
            }
            return true;
        }
    }

    /// <summary>Lets the handles go.</summary>
    public void Dispose()
    {
        lock (_held)
        {
            foreach (var process in _held.Values) process.Dispose();
            _held.Clear();
            _disposed = true;
        }
    }

    // The browser's descendants that run now, from a snapshot of the system's processes and their parents.
    private List<int> Descendants()
    {
        var children = new Dictionary<int, List<int>>();
        using (var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0))
        {
            if (snapshot.IsInvalid) return [];
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
            {
                var parent = (int)entry.ParentProcessId;
                var id = (int)entry.ProcessId;
                if (id == parent) continue;
                if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
                list.Add(id);
            }
        }

        var found = new List<int>();
        var seen = new HashSet<int> { _rootId };
        var next = new Queue<int>([_rootId]);
        while (next.TryDequeue(out var parent))
        {
            if (!children.TryGetValue(parent, out var list)) continue;
            foreach (var id in list)
            {
                if (!seen.Add(id)) continue;
                found.Add(id);
                next.Enqueue(id);
            }
        }
        return found;
    }

    private const uint SnapProcess = 0x2;
    private const uint Synchronize = 0x00100000;
    private const uint QueryLimitedInformation = 0x1000;
    private const uint WaitTimeout = 0x102;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeKernelHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeKernelHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeKernelHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeKernelHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeHandle process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeKernelHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    private sealed class SafeKernelHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }
}
