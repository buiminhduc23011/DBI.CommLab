# Windows x64. No shell parsing of the child command, and no process lookup by name.
$ErrorActionPreference = 'Stop'
$inputData = $env:COMMLAB_OWNED_PROCESS | ConvertFrom-Json
$env:COMMLAB_OWNED_PROCESS = $null
if (!$inputData.file -or !$inputData.milliseconds -or ![Environment]::Is64BitProcess) {
    throw 'A Windows x64 command and deadline are required.'
}

Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public static class OwnedProcess
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Startup
    {
        public int Size;
        public string Reserved, Desktop, Title;
        public int X, Y, W, H, Columns, Rows, Fill, Flags;
        public short Show, ReservedBytes;
        public IntPtr Reserved2, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public IntPtr Process, Thread; public int ProcessId, ThreadId; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long User, Job;
        public uint Flags;
        public UIntPtr Min, Max;
        public uint Active;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Limits
    {
        public BasicLimits Basic;
        public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public long User, Kernel, PeriodUser, PeriodKernel;
        public uint Faults, Total, Active, Terminated;
    }

    [DllImport("kernel32.dll", SetLastError=true, CharSet=CharSet.Unicode)]
    static extern IntPtr CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool SetInformationJobObject(IntPtr job, int kind, ref Limits info, int size);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool QueryInformationJobObject(IntPtr job, int kind, out Accounting info, int size, IntPtr n);
    [DllImport("kernel32.dll", SetLastError=true, CharSet=CharSet.Unicode)]
    static extern bool CreateProcess(string file, StringBuilder args, IntPtr pa, IntPtr ta, bool inherit,
        int flags, IntPtr env, string cwd, ref Startup startup, out ProcessInfo process);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError=true)] static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError=true)] static extern uint WaitForSingleObject(IntPtr obj, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool GetExitCodeProcess(IntPtr process, out uint code);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool TerminateJobObject(IntPtr job, uint code);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool TerminateProcess(IntPtr process, uint code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);

    static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    static uint Active(IntPtr job)
    {
        Accounting info;
        Check(QueryInformationJobObject(job, 1, out info, Marshal.SizeOf(typeof(Accounting)), IntPtr.Zero));
        return info.Active;
    }

    public static string Run(string file, string command, string cwd, uint limit)
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        Check(job != IntPtr.Zero);
        var pi = new ProcessInfo();
        try
        {
            var limits = new Limits();
            limits.Basic.Flags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            Check(SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(typeof(Limits))));
            var startup = new Startup { Size = Marshal.SizeOf(typeof(Startup)), Flags = 1, Show = 0 };
            // CREATE_SUSPENDED ensures even a very early grandchild belongs to our job.
            Check(CreateProcess(file, new StringBuilder(command), IntPtr.Zero, IntPtr.Zero, true, 4 | 0x08000000,
                IntPtr.Zero, cwd, ref startup, out pi));
            if (!AssignProcessToJobObject(job, pi.Process))
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error());
                TerminateProcess(pi.Process, 1);
                WaitForSingleObject(pi.Process, limit);
                throw error;
            }
            Check(ResumeThread(pi.Thread) != uint.MaxValue);
            var result = WaitForSingleObject(pi.Process, limit);
            Check(result == 0 || result == 258);
            uint code = 0;
            if (result == 0) Check(GetExitCodeProcess(pi.Process, out code));
            // Terminate only members of this job, even if the direct parent has already gone.
            if (Active(job) != 0)
            {
                Check(TerminateJobObject(job, 1));
                while (Active(job) != 0) Thread.Sleep(10);
            }
            return result == 258 ? "timeout" : "exit " + code;
        }
        finally
        {
            if (pi.Thread != IntPtr.Zero) CloseHandle(pi.Thread);
            if (pi.Process != IntPtr.Zero) CloseHandle(pi.Process);
            CloseHandle(job);
        }
    }
}
'@
$code = [OwnedProcess]::Run($inputData.file, $inputData.command, $inputData.cwd, $inputData.milliseconds)
Write-Output ("COMMLAB_RESULT " + $code)
exit 0
