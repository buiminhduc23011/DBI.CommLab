using System.Diagnostics;
using System.IO;
using System.Windows.Automation;

if (args.Length != 2 || args[0] != "--case" || args[1] != "startup")
{
    Console.Error.WriteLine("Expected --case startup");
    return 2;
}

var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name
    ?? throw new InvalidOperationException("Cannot locate build configuration.");
var executable = Path.GetFullPath(Path.Combine("desktop", "DBI.CommLab", "bin", configuration, "net10.0-windows", "DBI.CommLab.exe"));
if (!File.Exists(executable))
{
    Console.Error.WriteLine($"Desktop executable missing: {executable}");
    return 1;
}

static TimeSpan Deadline(string variable, int seconds)
{
    var value = Environment.GetEnvironmentVariable(variable);
    return value is null ? TimeSpan.FromSeconds(seconds)
        : int.TryParse(value, out var n) && n > 0 && n <= int.MaxValue / 1000
            ? TimeSpan.FromSeconds(n) : throw new ArgumentException($"Invalid {variable}");
}
var openLimit = Deadline("COMMLAB_SMOKE_START_SECONDS", 20);
var closeLimit = Deadline("COMMLAB_SMOKE_CLOSE_SECONDS", 10);
var temporary = Directory.CreateTempSubdirectory("commlab-smoke-").FullName;
Process? process = null;
try
{
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = temporary };
    start.Environment["DBI_COMMLAB_TEST_DATA"] = temporary;
    process = Process.Start(start) ?? throw new InvalidOperationException("Could not start desktop application.");
    var timeout = Stopwatch.StartNew();
    while (timeout.Elapsed < openLimit)
    {
        process.Refresh();
        if (process.HasExited) throw new InvalidOperationException("Desktop application exited before showing a window.");
        if (process.MainWindowHandle != IntPtr.Zero && process.MainWindowTitle == "DBI.CommLab") break;
        await Task.Delay(100);
    }
    if (process.MainWindowHandle == IntPtr.Zero || process.MainWindowTitle != "DBI.CommLab")
        throw new TimeoutException("Desktop window with expected title did not appear.");
    var window = AutomationElement.FromHandle(process.MainWindowHandle);
    var statusId = new PropertyCondition(AutomationElement.AutomationIdProperty, "PlcStatus");
    while (window.FindFirst(TreeScope.Descendants, statusId)?.Current.Name != "Offline")
    {
        if (timeout.Elapsed >= openLimit) throw new InvalidOperationException("Expected offline PLC status at startup.");
        await Task.Delay(50);
    }
    NetworkCheck.RequireOffline(process.Id);
    var launch = timeout.ElapsedMilliseconds;
    timeout.Restart();
    if (!process.CloseMainWindow() || !process.WaitForExit(closeLimit) || process.ExitCode != 0)
        throw new InvalidOperationException("Desktop application did not close cleanly.");
    Console.WriteLine($"PASS startup offline · open {launch} ms, close {timeout.ElapsedMilliseconds} ms");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
finally
{
    if (process is { HasExited: false })
    {
        process.Kill(entireProcessTree: true);
        process.WaitForExit();
    }
    process?.Dispose();
    Directory.Delete(temporary, recursive: true);
}
