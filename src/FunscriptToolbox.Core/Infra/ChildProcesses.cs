using log4net;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FunscriptToolbox.Core.Infra
{
    /// <summary>
    /// The programs started by the application (ffmpeg, see <see cref="Ffmpeg"/>; Whisper): ended with the application, and those that can
    /// be paused suspended / resumed by the system (the 'Pause' of a step that costs nothing, see SubtitleGeneratorContext.PauseFreeWorkIfRequested).
    /// Windows: they are in a 'job' that ends them when the application ends, even after a crash: a suspended one is never left frozen
    /// (its file open, its memory of the graphic card kept). Linux / macOS: SIGSTOP / SIGCONT (not tested).
    /// Measured (RTX 4090, ffmpeg decoding an 8K video): suspended, the decoder goes from 100 % to 0 % at once and the process continues
    /// fine when resumed, but its memory of the graphic card (~3.3 GB) stays allocated until it ends.
    /// </summary>
    public static class ChildProcesses
    {
        private static readonly ILog rs_log = LogManager.GetLogger(typeof(ChildProcesses));
        private static readonly object rs_gate = new object();
        private static IntPtr s_job = IntPtr.Zero;
        private static bool s_jobFailed;

        /// <summary>The process (just started) ends with the application (Windows: its job). Not fatal when it can't be done (logged).</summary>
        public static void EndWithApplication(Process process)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;
            try
            {
                var job = GetJob();
                if (job != IntPtr.Zero && !AssignProcessToJobObject(job, process.Handle))
                    rs_log.Warn($"Can't put the process {process.Id} in the job of the application (error {Marshal.GetLastWin32Error()}): it may stay if the application ends.");
            }
            catch (Exception ex)
            {
                rs_log.Warn($"Can't put the process in the job of the application: {ex.Message}");
            }
        }

        public static void Suspend(Process process)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var status = NtSuspendProcess(process.Handle);
                if (status != 0) throw new InvalidOperationException($"Can't suspend the process {process.Id} (status 0x{status:X8}).");
            }
            else
            {
                Signal(process, RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? 17 : 19); // SIGSTOP
            }
        }

        public static void Resume(Process process)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var status = NtResumeProcess(process.Handle);
                if (status != 0) throw new InvalidOperationException($"Can't resume the process {process.Id} (status 0x{status:X8}).");
            }
            else
            {
                Signal(process, RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? 19 : 18); // SIGCONT
            }
        }

        private static void Signal(Process process, int signal)
        {
            if (kill(process.Id, signal) != 0)
                throw new InvalidOperationException($"Can't send the signal {signal} to the process {process.Id} (error {Marshal.GetLastWin32Error()}).");
        }

        private static IntPtr GetJob()
        {
            lock (rs_gate)
            {
                if (s_job != IntPtr.Zero || s_jobFailed)
                    return s_job;
                var job = CreateJobObject(IntPtr.Zero, null);
                if (job == IntPtr.Zero)
                {
                    s_jobFailed = true;
                    rs_log.Warn($"Can't create the job of the application (error {Marshal.GetLastWin32Error()}): the programs it starts may stay if it ends.");
                    return IntPtr.Zero;
                }
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                var size = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                var pointer = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, pointer, false);
                    if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, pointer, (uint)size))
                    {
                        s_jobFailed = true;
                        rs_log.Warn($"Can't set the job of the application (error {Marshal.GetLastWin32Error()}): the programs it starts may stay if it ends.");
                        CloseHandle(job);
                        return IntPtr.Zero;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(pointer);
                }
                // (never closed: the system closes it when the application ends, and then ends the processes in it)
                s_job = job;
                return s_job;
            }
        }

        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
        private const int JobObjectExtendedLimitInformation = 9;

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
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
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpInfo, uint cbInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("ntdll.dll")]
        private static extern int NtSuspendProcess(IntPtr processHandle);

        [DllImport("ntdll.dll")]
        private static extern int NtResumeProcess(IntPtr processHandle);

        [DllImport("libc", SetLastError = true)]
        private static extern int kill(int pid, int sig);
    }
}
