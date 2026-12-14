using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Novior.MentorAgent.Scanner.Cdp;

/// <summary>
/// Story 1636, slice B — on Windows, the scan's browser runs in a job object of its own that closes it when the job is
/// closed (<c>page.scan-browser</c>). The application holds the only handle to the job: when it ends in any way, also
/// killed without stopping, Windows closes the handle, and with it the browser and its DevTools port. Elsewhere, or when
/// Windows refuses the job, there is none, and the next scan closes a browser left by an application that died
/// (<see cref="ScanLeftovers"/>).
/// </summary>
internal sealed class BrowserJob : IDisposable
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    private readonly SafeJobHandle _handle;
    private readonly Dictionary<int, SafeProcessWaitHandle> _held = new();

    private BrowserJob(SafeJobHandle handle) => _handle = handle;

    /// <summary>
    /// Puts <paramref name="process"/> in a new job that closes it with the job; <see langword="null"/> when this is not
    /// Windows or Windows refuses it.
    /// </summary>
    internal static BrowserJob? TryContain(Process process)
    {
        if (!OperatingSystem.IsWindows()) return null;
        return Contain(process);
    }

    [SupportedOSPlatform("windows")]
    private static BrowserJob? Contain(Process process)
    {
        // Not inheritable: the browser must not hold the job open itself.
        var handle = CreateJobObject(IntPtr.Zero, null);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        var limits = new JobObjectExtendedLimit();
        limits.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
        if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<JobObjectExtendedLimit>())
            || !AssignProcessToJobObject(handle, process.Handle))
        {
            handle.Dispose();
            return null;
        }
        return new BrowserJob(handle);
    }

    /// <summary>Closes the job, and with it whatever of the browser still runs; and the handles held to its processes.</summary>
    public void Dispose()
    {
        lock (_held)
        {
            foreach (var process in _held.Values) process.Dispose();
            _held.Clear();
        }
        _handle.Dispose();
    }

    /// <summary>Whether the job is closed, and with it whatever of the browser was left in it.</summary>
    internal bool IsClosed => _handle.IsClosed;

    /// <summary>
    /// BUG-284: ends whatever of the browser still runs in the job, keeping the job open; BUG-297: and holds a handle to each
    /// of its processes, so that <see cref="Ended"/> can tell when they have ended. The handles are opened before the job
    /// is ended, while the processes run, so that an id used again by another process cannot pass for one of them; and
    /// once more after, for a process started in between. A job already closed has nothing left to end.
    /// </summary>
    internal void TerminateAndHold()
    {
        if (!OperatingSystem.IsWindows() || _handle.IsClosed) return;
        Hold();
        TerminateJobObject(_handle, 1);
        Hold();
    }

    /// <summary>
    /// BUG-297: whether each of the job's processes has ended, so that none of them holds a file of the profile any more.
    /// A process leaves the job's count (<see cref="IsEmpty"/>) when it starts to end, but lets its files go only once it
    /// has ended, which on a very busy machine came seconds later. A job closed counts as ended: there is nothing more to
    /// wait for.
    /// </summary>
    internal bool Ended
    {
        get
        {
            if (!OperatingSystem.IsWindows() || _handle.IsClosed) return true;
            lock (_held)
            {
                foreach (var process in _held.Values)
                    if (WaitForSingleObject(process, 0) == WaitTimeout) return false;
            }
            return IsEmpty;
        }
    }

    private void Hold()
    {
        lock (_held)
        {
            foreach (var id in ProcessIds())
            {
                if (_held.ContainsKey(id)) continue;
                var process = OpenProcess(Synchronize, false, (uint)id);
                if (process.IsInvalid) process.Dispose();   // ended already: nothing to wait for
                else _held[id] = process;
            }
        }
    }

    /// <summary>The ids of the job's processes; none when this is not Windows, the job is closed or Windows does not answer.</summary>
    internal IReadOnlyList<int> ProcessIds()
    {
        if (!OperatingSystem.IsWindows() || _handle.IsClosed) return [];
        for (var capacity = 16; capacity <= 4096; capacity *= 4)
        {
            var size = ProcessIdListOffset + capacity * IntPtr.Size;
            var list = Marshal.AllocHGlobal(size);
            try
            {
                if (QueryInformationJobObject(_handle, JobObjectBasicProcessIdList, list, (uint)size, IntPtr.Zero))
                {
                    var ids = new int[Marshal.ReadInt32(list, sizeof(uint))];   // NumberOfProcessIdsInList
                    for (var i = 0; i < ids.Length; i++)
                        ids[i] = (int)Marshal.ReadIntPtr(list, ProcessIdListOffset + i * IntPtr.Size);
                    return ids;
                }
                if (Marshal.GetLastPInvokeError() != ErrorMoreData) return [];
            }
            finally
            {
                Marshal.FreeHGlobal(list);
            }
        }
        return [];
    }

    /// <summary>
    /// BUG-284: whether the job counts none of its processes. A process leaves the count when it starts to end, before it
    /// lets its files go: <see cref="Ended"/> waits for that too (BUG-297). A job closed, or one Windows does not answer
    /// about, counts as empty: there is nothing more to wait for.
    /// </summary>
    internal bool IsEmpty
    {
        get
        {
            if (!OperatingSystem.IsWindows() || _handle.IsClosed) return true;
            var info = new JobObjectBasicAccounting();
            return !QueryInformationJobObject(_handle, JobObjectBasicAccountingInformation, ref info,
                       (uint)Marshal.SizeOf<JobObjectBasicAccounting>(), IntPtr.Zero)
                   || info.ActiveProcesses == 0;
        }
    }

    private const int JobObjectBasicAccountingInformation = 1;
    private const int JobObjectBasicProcessIdList = 3;
    private const int ProcessIdListOffset = 8;   // two DWORDs, then the ids, each a ULONG_PTR
    private const int ErrorMoreData = 234;
    private const uint Synchronize = 0x00100000;
    private const uint WaitTimeout = 0x102;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeJobHandle job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeJobHandle job, int infoClass, ref JobObjectBasicAccounting info,
        uint length, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeJobHandle job, int infoClass, IntPtr info, uint length,
        IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessWaitHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit,
        uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessWaitHandle handle, uint milliseconds);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicAccounting
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeJobHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeJobHandle job, int infoClass, ref JobObjectExtendedLimit info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    private sealed class SafeJobHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    private sealed class SafeProcessWaitHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimit
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimit
    {
        public JobObjectBasicLimit BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}
