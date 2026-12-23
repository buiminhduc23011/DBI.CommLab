using System.IO;
using CommLab.Fixtures;

try
{
    if (args is ["--case", "ownership" or "ownership-child" or "ownership-leaf"])
    {
        await OwnershipSmoke.Run(args[1]);
        return 0;
    }
    if (args is ["--case", "workspace-keys-child"])
    {
        WorkspaceKeyboard.Child();
        return 0;
    }
    if (args is ["--case", "packaged-plc-mqtt" or "verify-package" or "package-pilot", "--exe", var path])
    {
        var exe = Path.GetFullPath(path);
        var pilot = args[1] == "package-pilot";
        PackageChecks.Verify(exe, "artifacts/manifest.json", pilot);
        if (args[1] != "verify-package")
        {
            await StartupSmoke.Run(exe);
            await MqttSmoke.CrossProtocol(exe, packaged: true);
        }
        Console.WriteLine("PASS " + args[1]);
        return 0;
    }
    if (args is not ["--case", var name])
    {
        Console.Error.WriteLine("Expected --case <name>. Packaged cases also require --exe <path>.");
        return 2;
    }
    var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name
        ?? throw new InvalidOperationException("Cannot locate build configuration.");
    var executable = Path.GetFullPath(Path.Combine("desktop", "DBI.CommLab", "bin", configuration,
        "net10.0-windows", "DBI.CommLab.exe"));
    string[] cases = name == "all" ? ["ownership", "startup", "workspace", "plc", "mqtt", "cross-protocol"] : [name];
    foreach (var test in cases)
    {
        Console.WriteLine($"BEGIN {test} · {DateTimeOffset.UtcNow:O}");
        switch (test)
        {
            case "ownership": await OwnershipSmoke.Run(test); break;
            case "startup": await StartupSmoke.Run(executable); break;
            case "workspace": WorkspaceSmoke.Run(executable); break;
            case "workspace-keys": WorkspaceKeyboard.Run(); break;
            case "plc":
                PlcSmoke.Density(executable);
                PlcSmoke.Shrink(executable);
                await PlcSmoke.RoundTrip(executable);
                break;
            case "plc-density": PlcSmoke.Density(executable); break;
            case "plc-long": PlcSmoke.Density(executable, true); break;
            case "plc-resize": PlcSmoke.Shrink(executable); break;
            case "plc-io": await PlcSmoke.RoundTrip(executable); break;
            case "mqtt":
                await MqttSmoke.Run(executable);
                await MqttSmoke.Targets(executable);
                await MqttSmoke.Reconnect(executable);
                break;
            case "mqtt-targets": await MqttSmoke.Targets(executable); break;
            case "mqtt-reconnect": await MqttSmoke.Reconnect(executable); break;
            case "mqtt-burst": case "mqtt-burst-pilot": await MqttBurst.Run(executable, test == "mqtt-burst-pilot"); break;
            case "cross-protocol": await MqttSmoke.CrossProtocol(executable); break;
            default:
                Console.Error.WriteLine("Unknown desktop smoke case " + test);
                return 2;
        }
        Console.WriteLine("PASS " + test);
    }
    if (name == "all") Console.WriteLine("PASS all");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 1;
}
