using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MiniPty.Internal;

/// <summary>
/// A pseudo-console's host process, sampled to tell a host with nothing to do from one that is busy, held back, or
/// suspended (<see cref="IPtyBackend.HostRestStamp"/>).
/// </summary>
/// <remarks>
/// It asks for the host's threads only, 20–60 µs in all. <c>Process.Threads</c> has the same states but lists every thread
/// of the machine for them: 18 ms with 2,100 processes, on a timer that every session shares.
/// </remarks>
internal sealed unsafe partial class WindowsConsoleHost : SafeHandleZeroOrMinusOneIsInvalid
{
    private const int ThreadSystemThreadInformation = 40;
    private const uint ThreadQueryInformation = 0x0040;
    private const uint StateTerminated = 4;
    private const uint StateWaiting = 5;

    // The KWAIT_REASON values of a thread that has work but is kept from it. A reason missing here can lose output, and one
    // too many can only delay its end. Hosts with nothing to do showed Executive, UserRequest, WrUserRequest, WrQueue, and
    // WrAlertByThreadId on build 26300.
    private const ulong HeldBackReasons =
        // Suspended: Suspended, WrSuspended.
        1ul << 5 | 1ul << 12
        // Waits for memory: FreePage, PageIn, PoolAllocation, their Wr counterparts, WrVirtualMemory, WrPageOut,
        // WrProcessInSwap, WrCalloutStack, WrPhysicalFault, WrMdlCache.
        | 1ul << 1 | 1ul << 2 | 1ul << 3 | 1ul << 8 | 1ul << 9 | 1ul << 10 | 1ul << 18 | 1ul << 19 | 1ul << 23 | 1ul << 25 | 1ul << 39 | 1ul << 41
        // Over its CPU limit: WrCpuRateControl. A process capped at 1% showed ready threads instead on build 26300.
        | 1ul << 24
        // Inside the kernel, waits for another thread: WrResource, WrPushLock, WrMutex, WrFastMutex, WrGuardedMutex,
        // WrRundown, WrRcu.
        | 1ul << 27 | 1ul << 28 | 1ul << 29 | 1ul << 34 | 1ul << 35 | 1ul << 36 | 1ul << 42;

    private WindowsConsoleHost(IntPtr process) : base(ownsHandle: true) => SetHandle(process);

    /// <summary>Opens a handle of its own for <paramref name="process"/>, or returns null when that fails.</summary>
    internal static WindowsConsoleHost? TryOpen(IntPtr process)
    {
        var self = WindowsExitWatcher.GetCurrentProcess();
        return WindowsExitWatcher.DuplicateHandle(self, process, self, out var own, 0, false, WindowsExitWatcher.DuplicateSameAccess)
            ? new WindowsConsoleHost(own)
            : null;
    }

    /// <summary>
    /// The context switches of the host's threads so far while every one of them waits for something to do, or -1. Also -1
    /// when the threads cannot be read, so that the caller waits for the host's exit instead.
    /// </summary>
    internal long GetRestStamp()
    {
        var pinned = false;
        var thread = IntPtr.Zero;
        try
        {
            DangerousAddRef(ref pinned);
            long threads = 0, switches = 0;
            while (true)
            {
                var status = NtGetNextThread(handle, thread, ThreadQueryInformation, 0, 0, out var next);
                if (thread != IntPtr.Zero)
                    WindowsInterop.CloseHandle(thread);

                // The enumeration ends with a warning status. A process without threads is exiting, which is reported.
                thread = status == 0 ? next : IntPtr.Zero;
                if (status != 0)
                    return status == unchecked((int)0x8000001A) && threads > 0 ? threads << 48 | switches : -1;

                SystemThreadInformation info;
                if (NtQueryInformationThread(thread, ThreadSystemThreadInformation, &info, sizeof(SystemThreadInformation), IntPtr.Zero) != 0)
                    return -1;

                if (info.ThreadState == StateTerminated)
                    continue;

                if (info.ThreadState != StateWaiting || (info.WaitReason < 64 && (HeldBackReasons >> (int)info.WaitReason & 1) != 0))
                    return -1;

                threads++;
                switches += info.ContextSwitches;
            }
        }
        catch (ObjectDisposedException)
        {
            return -1;
        }
        finally
        {
            if (thread != IntPtr.Zero)
                WindowsInterop.CloseHandle(thread);

            if (pinned)
                DangerousRelease();
        }
    }

    protected override bool ReleaseHandle()
    {
        WindowsInterop.CloseHandle(handle);
        return true;
    }

    /// <summary><c>SYSTEM_THREAD_INFORMATION</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemThreadInformation
    {
        public long KernelTime;
        public long UserTime;
        public long CreateTime;
        public uint WaitTime;
        public IntPtr StartAddress;
        public IntPtr UniqueProcess;
        public IntPtr UniqueThread;
        public int Priority;
        public int BasePriority;
        public uint ContextSwitches;
        public uint ThreadState;
        public uint WaitReason;
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtGetNextThread(IntPtr process, IntPtr thread, uint access, uint attributes, uint flags, out IntPtr next);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationThread(IntPtr thread, int informationClass, void* information, int length, IntPtr returnLength);
}
