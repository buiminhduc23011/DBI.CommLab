using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

// Launch suspended, so even the first browser helper belongs to our job. Inspect
// only PIDs returned by that job. Closing its last handle reclaims any stragglers.
internal sealed class OwnedDesktop : IDisposable
{
    public Process Process { get; }
    private nint _job;

    private OwnedDesktop(nint job, Process process) => (_job, Process) = (job, process);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Startup
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, W, H, Columns, Rows, Fill, Flags;
        public short Show, ReservedBytes;
        public nint Reserved2, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Handles { public nint Process, Thread; public int Id, ThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Limits
    {
        public long User, Job;
        public uint Flags;
        public nuint Min, Max;
        public uint Active;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateJobObject(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(nint job, int kind, ref Limits info, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(nint job, int kind, [Out] nint[] info, int size, nint length);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string file, StringBuilder args, nint pa, nint ta, bool inherit,
        int flags, string env, string cwd, ref Startup startup, out Handles process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(nint thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(nint process, uint code);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(nint job, uint code);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    private static void Check(bool ok)
    {
        if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public static OwnedDesktop Start(ProcessStartInfo info)
    {
        if (!Environment.Is64BitProcess || !Path.IsPathFullyQualified(info.FileName) ||
            !Path.IsPathFullyQualified(info.WorkingDirectory) || info.UseShellExecute || info.Arguments != "" ||
            info.RedirectStandardError || info.RedirectStandardOutput || info.RedirectStandardInput)
            throw new ArgumentException("Expected x64 process, explicit paths and ArgumentList.");
        static string Quote(string arg)
        {
            if (arg.Contains('"') || arg.Contains('\0')) throw new ArgumentException("Invalid argument");
            int trailing = arg.Length - arg.TrimEnd('\\').Length;
            return '"' + arg + new string('\\', trailing) + '"';
        }
        var command = new StringBuilder(string.Join(" ", info.ArgumentList.Prepend(info.FileName).Select(Quote)));
        var env = string.Join('\0', info.Environment.Where(x => x.Value != null)
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => x.Key + "=" + x.Value)) + "\0\0";
        var job = CreateJobObject(0, null);
        Check(job != 0);
        var handles = new Handles();
        Process? process = null;
        try
        {
            var limits = new Limits { Flags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            Check(SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<Limits>()));
            var startup = new Startup { Size = Marshal.SizeOf<Startup>() };
            const int suspended = 4, unicode = 0x400, noWindow = 0x08000000;
            Check(CreateProcess(info.FileName, command, 0, 0, false, suspended | unicode | noWindow, env,
                info.WorkingDirectory, ref startup, out handles));
            Check(AssignProcessToJobObject(job, handles.Process));
            process = Process.GetProcessById(handles.Id);
            _ = process.Handle; // Keep the original process alive for exit-code checks, even after rapid failure.
            Check(ResumeThread(handles.Thread) != uint.MaxValue);
            return new(job, process);
        }
        catch
        {
            if (handles.Process != 0) TerminateProcess(handles.Process, 1);
            process?.Dispose();
            CloseHandle(job);
            throw;
        }
        finally
        {
            if (handles.Thread != 0) CloseHandle(handles.Thread);
            if (handles.Process != 0) CloseHandle(handles.Process);
        }
    }

    public int[] Pids()
    {
        // JOBOBJECT_BASIC_PROCESS_ID_LIST starts with two 32-bit counts followed
        // by ULONG_PTR values. Retry if the job grew between calls.
        for (int size = 8; ; size = checked(size * 2))
        {
            var buffer = new nint[size];
            if (!QueryInformationJobObject(_job, 3, buffer, buffer.Length * IntPtr.Size, 0))
            {
                if (Marshal.GetLastWin32Error() == 234) continue; // ERROR_MORE_DATA
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            int total = (int)buffer[0], returned = (int)(buffer[0] >> 32);
            if (returned < total) continue;
            return buffer[1..(returned + 1)].Select(n => checked((int)n)).ToArray();
        }
    }

    public bool Empty => Pids().Length == 0;
    public void VerifyExit()
    {
        if (!Process.WaitForExit(SmokeTime.Close) || Process.ExitCode != 0)
            throw new InvalidOperationException("Unclean desktop shutdown.");
        if (!SpinWait.SpinUntil(() => Empty, SmokeTime.Close))
            throw new InvalidOperationException("Desktop left child processes running.");
    }

    public void Dispose()
    {
        if (_job == 0) return;
        try
        {
            if (!Empty)
            {
                Check(TerminateJobObject(_job, 1));
                if (!SpinWait.SpinUntil(() => Empty, SmokeTime.Close))
                    throw new TimeoutException("Could not reclaim the desktop process tree.");
            }
        }
        finally
        {
            CloseHandle(_job);
            _job = 0;
            Process.Dispose();
        }
    }
}
