using System.Diagnostics;
using System.IO;
using System.Windows.Automation;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;

if (args is ["--case", "workspace-keys"] or ["--case", "workspace-keys-child"])
{
    try
    {
        if (args[1] == "workspace-keys-child") WorkspaceKeyboard.Child();
        else WorkspaceKeyboard.Run();
        return 0;
    }
    catch (Exception error) { Console.Error.WriteLine(error); return 1; }
}

if (args.Length != 2 || args[0] != "--case" || args[1] is not ("startup" or "workspace" or "plc" or "plc-density" or "plc-io" or "plc-long" or "plc-resize" or "mqtt" or "mqtt-targets" or "mqtt-reconnect" or "cross-protocol" or "mqtt-burst" or "mqtt-burst-pilot"))
{
    Console.Error.WriteLine("Expected --case startup, workspace, plc, plc-density, plc-io, mqtt or cross-protocol");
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

if (args[1] != "startup")
{
    try
    {
        if (args[1] == "workspace") WorkspaceSmoke.Run(executable);
        if (args[1] is "plc" or "plc-density") PlcSmoke.Density(executable);
        if (args[1] == "plc-long") PlcSmoke.Density(executable, true);
        if (args[1] is "plc" or "plc-resize") PlcSmoke.Shrink(executable);
        if (args[1] is "plc" or "plc-io") await PlcSmoke.RoundTrip(executable);
        if (args[1] == "mqtt") await MqttSmoke.Run(executable);
        if (args[1] is "mqtt" or "mqtt-targets") await MqttSmoke.Targets(executable);
        if (args[1] is "mqtt" or "mqtt-reconnect") await MqttSmoke.Reconnect(executable);
        if (args[1] is "mqtt-burst" or "mqtt-burst-pilot") await MqttBurst.Run(executable, args[1] == "mqtt-burst-pilot");
        if (args[1] == "cross-protocol") await MqttSmoke.CrossProtocol(executable);
        Console.WriteLine("PASS " + args[1]);
        return 0;
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
}

var openLimit = SmokeTime.Start;
var closeLimit = SmokeTime.Close;
var temporary = Directory.CreateTempSubdirectory("commlab-smoke-").FullName;
Process? process = null;
try
{
    using var trap = new TcpListener(IPAddress.Loopback, 0);
    trap.Start();
    var db = Path.Combine(temporary, "data", "plc-test-studio.db");
    Directory.CreateDirectory(Path.GetDirectoryName(db)!);
    using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()))
    {
        sqlite.Open();
        using var command = sqlite.CreateCommand();
        command.CommandText = """
            CREATE TABLE connections(id TEXT PRIMARY KEY, name TEXT, protocol TEXT, driver_key TEXT,
                endpoint_json TEXT, status TEXT, created_at TEXT, updated_at TEXT);
            INSERT INTO connections VALUES('trap','PLC','Modbus TCP','fluentmodbus',$endpoint,'connected','','');
            """;
        command.Parameters.AddWithValue("$endpoint", System.Text.Json.JsonSerializer.Serialize(new
            { host = "127.0.0.1", port = ((IPEndPoint)trap.LocalEndpoint).Port }));
        command.ExecuteNonQuery();
        if (Version.Parse(sqlite.ServerVersion) < new Version(3, 50, 2)) throw new InvalidOperationException("Unsafe SQLite binary.");
        Console.WriteLine($"SQLite {sqlite.ServerVersion} · isolated persisted connected fixture");
    }
    var before = File.ReadAllBytes(db);
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = temporary };
    start.Environment["Storage__SqlitePath"] = db;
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
    while (!window.Current.IsEnabled || window.FindFirst(TreeScope.Descendants, statusId)?.Current.Name != "Offline")
    {
        if (timeout.Elapsed >= openLimit) throw new InvalidOperationException("Expected offline PLC status at startup.");
        await Task.Delay(50);
    }
    NetworkCheck.RequireOffline(process.Id);
    var launch = timeout.ElapsedMilliseconds;
    timeout.Restart();
    if (!process.CloseMainWindow() || !process.WaitForExit(closeLimit) || process.ExitCode != 0)
        throw new InvalidOperationException("Desktop application did not close cleanly.");
    if (trap.Pending() || !before.SequenceEqual(File.ReadAllBytes(db)))
        throw new InvalidOperationException("Startup reconnected or changed the legacy database.");
    var closed = timeout.ElapsedMilliseconds;
    StartupClose.Run(executable, temporary, openLimit);
    Console.WriteLine($"PASS startup offline · open {launch} ms, close {closed} ms");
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
