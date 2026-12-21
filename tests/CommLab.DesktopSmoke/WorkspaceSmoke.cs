using System.IO;
using DBI.CommLab.Models;
using DBI.CommLab.Storage;
using DBI.CommLab.Workspace;
using static DesktopApp;

internal static class WorkspaceSmoke
{
    internal static PlcProfile Station(int port = 1502) => new()
    {
        Id = "plc", Name = "Packaging line", Port = port, StationId = 7, PollIntervalMs = 300,
        WatchTables =
        [
            new() { Id = "drive", Name = "Conveyor", Registers = [
                new() { Id = "motor", TagName = "Motor_Run", Address = "00001", DataType = "Bool", Value = "1", RwMode = "W" },
                new() { Id = "speed", TagName = "Line_Speed", Address = "40001", Value = "1450", RwMode = "W" }
            ] },
            new() { Id = "sensors", Name = "Sensors", Registers = [
                new() { Id = "infeed", TagName = "Infeed_OK", Address = "10002", DataType = "Bool", Value = "1" },
                new() { Id = "temp", TagName = "Temperature", Address = "30003", DataType = "Int16", Value = "26" }
            ] }
        ]
    };

    public static void Run(string executable)
    {
        using var app = new DesktopApp(executable);
        var store = new WorkspaceStore(app.Root);
        store.Save(new() { Profiles = [Station(), new() { Id = "b", Name = "Test bench" }] });
        app.Open();
        app.RequireName("PlcStatus", "Offline");
        app.RequireName("FileMenu", "File");
        app.Invoke("Open:plc:sensors");
        app.Invoke("SplitRight");
        app.RequireSideBySide("View:plc:drive", "View:plc:sensors");
        app.Invoke("RenameTable");
        app.SetText("DialogInput", "Conveyor");
        app.Invoke("Accept");
        app.Invoke("Activate:b");
        app.Invoke("Cancel");
        app.RequireName("ActiveProfile", "Packaging line");
        app.Invoke("Save");
        app.Invoke("Close:plc:drive");
        app.WaitGone("View:plc:drive");
        app.Invoke("Open:plc:drive");
        app.Invoke("SplitBelow");
        app.Wait(() => app.Bounds("View:plc:sensors").Bottom <= app.Bounds("View:plc:drive").Top + 1,
            "Split below must have vertically separate views");
        app.Resize(1280, 800);
        app.Capture("workspace-light-1280");
        app.Invoke("Theme");
        app.Resize(1024, 640);
        app.Capture("workspace-dark-1024");
        app.Invoke("SplitRight");
        app.RequireSideBySide("View:plc:sensors", "View:plc:drive");
        app.OtherDisplay(dpi =>
        {
            app.Resize(1280, 800);
            app.RequireSideBySide("View:plc:sensors", "View:plc:drive");
            app.Capture("workspace-right-" + dpi);
        });
        app.Invoke("DeleteTable");
        app.Invoke("Cancel");
        app.Invoke("Log:Errors");
        app.Invoke("Log:Output");
        app.SetText("LogFilter", "Saved changes");
        app.Wait(() => app.Find("LogRows").FindAll(System.Windows.Automation.TreeScope.Children,
            new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ControlTypeProperty,
                System.Windows.Automation.ControlType.ListItem)).Count == 1, "Filtering log must leave a single save event");
        app.SetText("LogFilter", "");
        app.NoSockets();
        app.Close();
        var saved = store.Load();
        Require(saved.Profiles[0].WatchTables.Select(t => t.Name).SequenceEqual(["Conveyor","Conveyor"]),
            "Rename was lost or Cancel deleted a table");
        var layout = store.LoadLayout(saved).Layout;
        Require(layout.Active == ViewId.Watch("plc","drive") && layout.IsSplit && layout.Dark &&
            layout.Division == Division.Right && layout.ActiveProfileId == "plc", "Invalid layout after close");
        Require(saved.Profiles[0].WatchTables[0].Registers[0].Address == "00001" &&
            saved.Profiles[0].WatchTables[0].Registers[1].Value == "1450", "Tab operation changed watch data");
        app.Open();
        app.RequireSideBySide("View:plc:sensors", "View:plc:drive");
        app.RequireName("PlcStatus", "Offline");
        app.NoSockets();
        app.Find("LogFilter").SetFocus();
        app.Key(0x75); // F6
        app.Wait(() => app.Find("Activate:plc").Current.HasKeyboardFocus, "F6 did not focus Explorer");
        app.Key(0x75);
        app.Wait(() => !app.Find("Activate:plc").Current.HasKeyboardFocus && app.FocusInsideWindow(), "F6 did not focus document");
        app.Key(0x75);
        app.Wait(() => app.Find("LogFilter").Current.HasKeyboardFocus, "F6 did not focus Output");
        app.Invoke("RenameTable");
        app.SetText("DialogInput", new string('X', 4000));
        app.Invoke("Accept");
        app.Invoke("DeleteTable");
        app.Wait(() => app.Name("DialogMessage").Contains(new string('X', 4000)), "Confirmation lost part of name");
        Require(app.Bounds("Accept").Height * 96 / app.Dpi > 24 && app.Bounds("Cancel").Height * 96 / app.Dpi > 24,
            "Confirmation crowded out its own actions");
        app.Invoke("Cancel");
        app.Invoke("DeleteTable");
        app.Invoke("Accept");
        app.WaitGone("View:plc:drive");
        Thread.Sleep(550);
        Require(app.Process.CloseMainWindow(), "Discard close declined");
        ((System.Windows.Automation.InvokePattern)app.Find("Discard").GetCurrentPattern(
            System.Windows.Automation.InvokePattern.Pattern)).Invoke();
        Require(app.Process.WaitForExit(10000) && app.Process.ExitCode == 0, "Discard exit");
        app.Process.Dispose();
        var previous = store.LoadLayout(store.Load());
        Require(previous.Layout.IsSplit && previous.Layout.All.Count() == 2 && previous.Warning == null,
            "Autosave persisted discarded deletion");
        app.Open();
        app.RequireSideBySide("View:plc:sensors", "View:plc:drive");
        app.Close();

        saved.Profiles[0].WatchTables.RemoveAt(1);
        store.Save(saved);
        app.Open();
        app.Wait(() => app.Name("StorageInfo").Contains("unavailable"), "Orphaned views must be reported");
        app.Find("View:plc:drive");
        app.WaitGone("View:plc:sensors");
        app.Close();
        var path = Path.Combine(app.Root, "layout.json");
        File.WriteAllText(path, "{");
        app.Open();
        app.Wait(() => app.Name("StorageInfo").Contains("Cannot read layout"), "Corrupt layout warning missing");
        app.Find("View:plc:drive");
        app.Close();
        Require(File.ReadAllText(path) == "{", "Overwrote corrupted layout");
        Console.WriteLine("Workspace IDs, cancel, close/reopen, both splits, missing view, corrupt layout, offline verified");
        WorkspaceKeyboard.Run();
    }
}
