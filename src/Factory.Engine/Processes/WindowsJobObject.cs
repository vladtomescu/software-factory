using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Factory.Engine.Processes;

/// <summary>A Windows job object: it holds a process and every descendant, also a descendant whose parent already exited.</summary>
/// <remarks>Kill-on-close also ends the members when the engine dies, because the operating system closes the handle then. The handle is not inheritable, so a child cannot keep the object alive. A member that may not start processes still gets its console host from Windows.</remarks>
internal sealed class WindowsJobObject : IDisposable
{
    private const int ExtendedLimitInformationClass = 9;
    private const uint KillOnJobClose = 0x00002000;
    private const uint ActiveProcessLimitFlag = 0x00000008;
    private const uint KilledExitCode = 1;

    private readonly SafeFileHandle _handle;

    private WindowsJobObject(SafeFileHandle handle)
    {
        _handle = handle;
    }

    /// <exception cref="Win32Exception">Windows refused to create or configure the object.</exception>
    /// <param name="killOnClose">True ends the members when the handle closes.</param>
    /// <param name="mayStartProcesses">False makes Windows refuse each process that a member starts.</param>
    public static WindowsJobObject Create(bool killOnClose, bool mayStartProcesses = true)
    {
        SafeFileHandle handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        if (killOnClose || !mayStartProcesses)
        {
            ExtendedLimitInformation limits = new() { Basic = new BasicLimitInformation { LimitFlags = (killOnClose ? KillOnJobClose : 0) | (mayStartProcesses ? 0 : ActiveProcessLimitFlag), ActiveProcessLimit = 1 } };
            if (!SetInformationJobObject(handle, ExtendedLimitInformationClass, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
            {
                int error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw new Win32Exception(error);
            }
        }

        return new WindowsJobObject(handle);
    }

    /// <summary>Puts a started process in the object. Returns false when Windows refuses, for example because the process already exited.</summary>
    public bool TryAssign(Process process)
    {
        return AssignProcessToJobObject(_handle, process.SafeHandle);
    }

    /// <summary>Ends every process in the object. Returns false when Windows refuses.</summary>
    public bool TryKill()
    {
        return TerminateJobObject(_handle, KilledExitCode);
    }

    public void Dispose()
    {
        _handle.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimitInformation information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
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
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}
