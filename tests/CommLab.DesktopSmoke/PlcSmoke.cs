using System.Windows.Automation;
using CommLab.Fixtures;
using DBI.CommLab.Models;
using DBI.CommLab.Storage;
using static DesktopApp;
using static WorkspaceSmoke;

internal static class PlcSmoke
{
    public static GridPattern Table(DesktopApp app, string id = "drive") =>
        (GridPattern)app.Find("Grid:plc:" + id).GetCurrentPattern(GridPattern.Pattern);

    public static AutomationElement Cell(DesktopApp app, int row, int column, string table = "drive") =>
        Table(app, table).GetItem(row, column);

    public static string Value(AutomationElement cell) =>
        cell.TryGetCurrentPattern(ValuePattern.Pattern, out var v) && v is ValuePattern p
            ? p.Current.Value : cell.Current.Name;

    public static void Expect(DesktopApp app, int row, int column, string text, string table = "drive") =>
        app.Wait(() => Value(Cell(app, row, column, table)) == text, $"{table} [{row},{column}] must show {text}");

    private static void CheckRows(DesktopApp app, string id, int count, bool scroll)
    {
        var table = Table(app, id);
        var grid = app.Find("Grid:plc:" + id);
        if (scroll && count == 500) app.Capture("plc-scroll-top");
        var scrolls = grid.TryGetCurrentPattern(ScrollPattern.Pattern, out var pattern)
            && ((ScrollPattern)pattern).Current.VerticallyScrollable;
        var add = app.Bounds("Add:plc:" + id);
        Require(table.Current.RowCount == count, $"Expected {count} rows for {id}");
        double scale = app.Dpi / 96d;
        double end = count == 0 || scroll ? grid.Current.BoundingRectangle.Bottom :
            table.GetItem(count - 1, 0).Current.BoundingRectangle.Bottom;
        double gap = (add.Top - end) / scale;
        double height = count == 0 ? 0 : table.GetItem(0, 0).Current.BoundingRectangle.Height / scale;
        Console.WriteLine($"{id} · {app.Dpi} dpi · {count} rows · scroll {scrolls} · gap {gap:F2} · row {height:F2} · grid {grid.Current.BoundingRectangle} · pattern {pattern}");
        Require(scrolls == scroll, "Incorrect vertical scroll extent");
        Require(add.Height > 0 && gap is >= -1 and <= 6 && add.Bottom <= app.Window.Current.BoundingRectangle.Bottom,
            "Add button missing or detached from data");
        if (count == 2)
        {
            Require(height is >= 24 and <= 29, "Density regression");
            for (var col = 0; col < 7; col++)
            {
                var cell = table.GetItem(1, col).Current.BoundingRectangle;
                Require(cell.Width / scale >= new[] { 100, 80, 57, 66, 70, 41, 96 }[col] &&
                    cell.Right <= grid.Current.BoundingRectangle.Right + 1, $"Column {col} clipped");
            }
        }
    }

    public static void Density(string executable, bool longOnly = false)
    {
        using var app = new DesktopApp(executable);
        var store = new WorkspaceStore(app.Root);
        var profile = Station();
        profile.WatchTables.Add(new() { Id = "empty", Name = "Empty" });
        profile.WatchTables.Add(new() { Id = "long", Name = "Production", Registers =
            Enumerable.Range(1, 500).Select(n => new Register { Id = n.ToString(), Address = (40000 + n).ToString(),
                TagName = "Mixer_" + n, Value = n.ToString() }).ToList() });
        store.Save(new() { Profiles = [profile] });
        app.Open();
        void Matrix(int dpi)
        {
            bool dark = false;
            foreach (var width in new[] { 1024, 1280 })
            {
                app.Resize(width, width == 1024 ? 640 : 800);
                foreach (var theme in new[] { "light", "dark" })
                {
                    var requested = theme == "dark";
                    if (requested != dark) { app.Invoke("Theme"); dark = requested; }
                    string label = $"plc-{theme}-{width}-{dpi}";
                    app.CaptureTheme(label, requested);
                    CheckRows(app, "drive", 2, false);
                }
            }
            if (dark)
            {
                app.Invoke("Theme");
                app.CaptureTheme($"plc-light-1280-{dpi}", false);
            }
        }
        if (longOnly)
        {
            LongTable(app);
            app.Close();
            return;
        }
        Matrix(app.Dpi);
        app.OtherDisplay(Matrix);
        app.Invoke("Open:plc:empty");
        app.Find("Add:plc:empty");
        CheckRows(app, "empty", 0, false);
        app.Invoke("Add:plc:empty");
        app.SetText("TagName", "Spindle");
        app.SetText("TagAddress", "40001");
        app.SetText("TagCount", "101");
        app.Invoke("Accept");
        app.Wait(() => app.TextOf("DialogError")?.Contains("100") == true, "Missing range error");
        app.Wait(() => app.Maybe("Modal") != null && !app.IsOwnerEnabled, "Bad count dismissed Add");
        app.SetText("TagCount", "2");
        Require(Value(app.Find("TagCount")) == "2", "Could not correct count");
        app.Invoke("Accept");
        app.WaitGone("Modal");
        CheckRows(app, "empty", 2, false);
        Expect(app, 1, 1, "40002", "empty");
        app.Invoke("Save");
        LongTable(app);
        app.NoSockets();
        app.Close();
        var saved = store.Load().Profiles.Single();
        Require(saved.WatchTables[2].Registers.Count == 2 && saved.WatchTables[3].Registers.Count == 500, "Wrong saved row count");
    }

    private static void LongTable(DesktopApp app)
    {
        app.Invoke("Open:plc:long");
        app.Wait(() => app.Maybe("Grid:plc:long")?.Current.BoundingRectangle.Height > 100, "No long grid");
        CheckRows(app, "long", 500, true);
        var visible = (int)Math.Floor((app.Bounds("Grid:plc:long").Height * 96 / app.Dpi - 30) / 28d);
        Require(visible > 3, "Not enough space for boundary test");
        var scroll = (ScrollPattern)app.Find("Grid:plc:long").GetCurrentPattern(ScrollPattern.Pattern);
        scroll.SetScrollPercent(ScrollPattern.NoScroll, 100);
        app.Wait(() => !Cell(app, 499, 0, "long").Current.IsOffscreen, "Cannot reach last row");
        var bottom = Cell(app, 499, 0, "long");
        Require(Value(bottom) == "Mixer_500", "Wrong virtualized row");
        for (int attempt = 0; attempt < 3; attempt++)
        {
            bottom.SetFocus();
            app.Key(0x2d); // Insert
            app.Find("TagName");
            app.Invoke("Cancel");
            app.Wait(() => app.Window.Current.IsEnabled, "Add dialog did not close");
            Thread.Sleep(150);
            if (app.FocusInsideWindow())
            {
                var inside = AutomationElement.FocusedElement;
                Console.WriteLine("After Insert · " + (inside?.Current.ProcessId == app.Process.Id ? inside.Current.AutomationId : "other window"));
                if (app.Find("Add:plc:long").Current.HasKeyboardFocus) break;
                if (app.FocusInsideWindow()) break;
            }
            Console.WriteLine("Window lost activation during Insert. Repeat the keyboard gesture on our own window.");
        }
        app.Wait(() => app.Find("Add:plc:long").Current.HasKeyboardFocus, "Insert lost focus");
        app.Capture("plc-scroll-bottom");
        foreach (var length in new[] { visible, visible + 1 })
        {
            app.Invoke("NewTable");
            app.SetText("DialogInput", "Rows " + length);
            app.Invoke("Accept");
            app.WaitGone("Modal");
            app.Wait(() => app.Ids().Any(name => name.StartsWith("Grid:plc:") && name != "Grid:plc:long"),
                "No fresh table");
            var id = app.Ids().Single(name => name.StartsWith("Grid:plc:"))["Grid:plc:".Length..];
            app.Invoke("Add:plc:" + id);
            app.SetText("TagCount", length.ToString());
            app.Invoke("Accept");
            app.WaitGone("Modal");
            CheckRows(app, id, length, length > visible);
        }
        app.Invoke("Save");
        app.Wait(() => app.Window.Current.IsEnabled && string.IsNullOrEmpty(app.TextOf("SaveState")), "Boundary rows not saved");
    }

    public static void Shrink(string executable)
    {
        using var app = new DesktopApp(executable);
        var station = Station();
        foreach (var table in station.WatchTables)
            table.Registers.AddRange(Enumerable.Range(1, 101).Select(n => new Register
                { Id = "m" + n, TagName = "Mixer_" + n, Address = (40100 + n).ToString() }));
        new WorkspaceStore(app.Root).Save(new() { Profiles = [station] });
        app.Open();
        app.Invoke("Open:plc:sensors");
        app.Invoke("Tab:plc:drive");
        app.Invoke("Output");
        void Verify(string id)
        {
            app.Wait(() =>
            {
                var view = app.Bounds("View:plc:" + id);
                var grid = app.Bounds("Grid:plc:" + id);
                var add = app.Bounds("Add:plc:" + id);
                return add.Bottom <= view.Bottom + 1 && grid.Bottom <= add.Top + 1 && add.Height * 96 / app.Dpi >= 25 &&
                    grid.Height * 96 / app.Dpi >= 56;
            }, $"Grid clipped after shrinking {id}", 3);
            var scroll = (ScrollPattern)app.Find("Grid:plc:" + id).GetCurrentPattern(ScrollPattern.Pattern);
            scroll.SetScrollPercent(ScrollPattern.NoScroll, 100);
            app.Wait(() => Cell(app, 102, 0, id).Current.BoundingRectangle.Bottom <= app.Bounds("Add:plc:" + id).Top + 1 &&
                !Cell(app, 102, 0, id).Current.IsOffscreen, "Cannot reach bottom after shrinking");
        }
        app.Resize(1280, 800);
        Verify("drive");
        app.Resize(1024, 640);
        Verify("drive");
        app.Invoke("Output");
        Verify("drive");
        app.Invoke("SplitBelow");
        Verify("drive");
        Verify("sensors");
        app.Capture("plc-split-short");
        app.NoSockets();
        app.Close();
    }

    public static async Task RoundTrip(string executable)
    {
        await using var peer = new ModbusSimulator();
        using var app = new DesktopApp(executable);
        var store = new WorkspaceStore(app.Root);
        var profile = Station(peer.Port);
        profile.WatchTables[0].Registers[1].Value = "999";
        store.Save(new() { Profiles = [profile] });
        app.Open();
        app.Invoke("PlcSettings");
        app.SetText("PlcPort", "65536");
        app.Invoke("Accept");
        app.Wait(() => app.TextOf("DialogError")?.Contains("65535") == true, "Accepted bad port");
        app.Invoke("Cancel");
        app.Invoke("Open:plc:sensors");
        app.Invoke("SplitRight");
        app.Resize(1280, 800);
        app.RequireSideBySide("View:plc:drive", "View:plc:sensors");
        Cell(app, 1, 0).SetFocus();
        Require(!app.Find("Write:plc:drive").Current.IsEnabled && peer.Connections == 0, "Write enabled offline or implicit connect");
        app.Invoke("Start");
        app.RequireName("PlcStatus", "Connected");
        Expect(app, 1, 3, "1450");
        Expect(app, 1, 4, "Good");
        Expect(app, 1, 3, "0", "sensors");
        Cell(app, 1, 0, "sensors").SetFocus();
        Require(!app.Find("Write:plc:sensors").Current.IsEnabled, "Read-only row enabled write");
        peer.Words[2] = 142;
        Expect(app, 1, 3, "142", "sensors");
        Cell(app, 1, 0).SetFocus();
        app.Key(0x71); // F2
        app.SetText("CellEditor", "Do_not_commit");
        app.Capture("plc-editing");
        peer.Words[0] = 1280;
        Expect(app, 1, 3, "1280");
        Require(Value(app.Find("CellEditor")) == "Do_not_commit", "Read overwrote draft");
        app.Key(0x1b);
        Expect(app, 1, 0, "Line_Speed");
        Cell(app, 1, 0).SetFocus();
        app.Key(0x71);
        app.SetText("CellEditor", "Line_Actual");
        app.Key(0x0d);
        Expect(app, 1, 0, "Line_Actual");
        Cell(app, 1, 0).SetFocus();
        void Prepare()
        {
            app.Invoke("Write:plc:drive");
            app.SetText("WriteValue", "1150");
            app.Invoke("Accept");
            app.Wait(() => app.TextOf("DialogMessage")?.Contains("1150") == true, "No write confirmation");
            var message = app.Name("DialogMessage");
            foreach (var expected in new[] { profile.Name, "127.0.0.1:" + peer.Port, "unit 7", "40001", "Int16", "1150" })
                Require(message.Contains(expected), "Missing write target " + expected);
        }
        Prepare();
        app.Invoke("Cancel");
        Require(peer.Writes.IsEmpty, "Cancel wrote to simulator");
        Prepare();
        app.Invoke("Accept");
        app.WaitGone("Modal");
        Expect(app, 1, 3, "1150");
        app.Capture("plc-online");
        app.Invoke("Close:plc:sensors");
        var count = peer.Reads;
        app.Wait(() => peer.Reads > count + 4, "Closing a table stopped polling");
        Cell(app, 1, 1).SetFocus();
        app.Key(0x71);
        app.SetText("CellEditor", "00000");
        app.Key(0x0d);
        app.Wait(() => !string.IsNullOrWhiteSpace(app.TextOf("StorageInfo")), "Invalid address was not rejected");
        Require(Value(app.Find("CellEditor")) == "00000", "Invalid draft lost");
        app.Invoke("Open:plc:sensors");
        Require(app.Maybe("CellEditor") != null && app.Maybe("Grid:plc:sensors") == null, "Invalid draft lost on navigation");
        app.Invoke("Stop");
        app.RequireName("PlcStatus", "Offline");
        app.Find("CellEditor").SetFocus();
        app.Key(0x1b);
        Expect(app, 1, 1, "40001");
        Expect(app, 1, 3, "1150");
        Expect(app, 1, 4, "N/A");
        app.Invoke("Save");
        app.Wait(() => app.Window.Current.IsEnabled && string.IsNullOrEmpty(app.TextOf("SaveState")), "Save not complete");
        app.Close();
        app.Open();
        Expect(app, 1, 3, "1150");
        Expect(app, 1, 4, "N/A");
        app.Close();
        Require(peer.Connections == 1 && peer.Writes.SequenceEqual([(7, 6, 0, 1150)]), "Unexpected PLC IO");
        Console.WriteLine($"PLC simulator · {peer.Connections} connection · {peer.Reads} reads · {peer.Writes.Count} write");
    }
}
