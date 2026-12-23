using System.Diagnostics;
using System.Runtime.InteropServices;
using DBI.CommLab.Models;
using DBI.CommLab.Storage;

internal static class StartupClose
{
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, int msg, nint w, nint l);

    public static void Run(string executable, string root, TimeSpan limit)
    {
        var store = new WorkspaceStore(root);
        var table = new WatchTable();
        for (int i = 0; i < 8001; i++)
            table.Registers.Add(new Register { Address = (40001 + i).ToString(), TagName = "Startup_" + i });
        store.Save(new() { Profiles = [new() { WatchTables = [table] }] });
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = root };
        start.Environment["DBI_COMMLAB_TEST_DATA"] = root;
        using var process = Process.Start(start)!;
        try
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < limit && !process.HasExited)
            {
                process.Refresh();
                if (process.MainWindowHandle != 0 && process.MainWindowTitle == "DBI.CommLab") break;
                Thread.Sleep(5);
            }
            if (process.HasExited || process.MainWindowHandle == 0 || !PostMessage(process.MainWindowHandle, 0x10, 0, 0))
                throw new InvalidOperationException("Cannot request an early close.");
            if (!process.WaitForExit(limit) || process.ExitCode != 0)
                throw new InvalidOperationException("Close during startup was dropped.");
            Console.WriteLine($"Early close with 8,001 rows · {timer.ElapsedMilliseconds} ms");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
        }
    }
}
