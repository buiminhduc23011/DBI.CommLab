using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DBI.CommLab;
using DBI.CommLab.Models;
using DBI.CommLab.Storage;
using DBI.CommLab.Workspace;
using static DesktopApp;

internal static class WorkspaceKeyboard
{
    // Only the isolated harness thread's keyboard state changes. Never use SendInput or attach input queues.
    [DllImport("user32.dll")] private static extern bool GetKeyboardState(byte[] keys);
    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] keys);

    private static void Shortcut(Window window, Key key, bool shift = false, bool control = true, UIElement? target = null)
    {
        byte[] original = new byte[256];
        Require(GetKeyboardState(original), "Cannot read private key state");
        var keys = new byte[256];
        if (shift) keys[0x10] = keys[0xA0] = 0x80;
        if (control) keys[0x11] = keys[0xA2] = 0x80;
        try
        {
            Require(SetKeyboardState(keys), "Cannot set private key state");
            var source = target ?? window;
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), Environment.TickCount, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            source.RaiseEvent(args);
            if (!args.Handled) { args.RoutedEvent = Keyboard.KeyDownEvent; source.RaiseEvent(args); }
            Require(args.Handled, "Key was not dispatched " + key);
            args.RoutedEvent = Keyboard.KeyUpEvent;
            args.Handled = false;
            source.RaiseEvent(args);
        }
        finally { Require(SetKeyboardState(original), "Cannot restore private key state"); }
    }

    private static T Member<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory("commlab-wpf-");
        try
        {
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing process path");
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = root.FullName };
            if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(WorkspaceKeyboard).Assembly.Location);
            start.ArgumentList.Add("--case");
            start.ArgumentList.Add("workspace-keys-child");
            start.Environment["DBI_COMMLAB_TEST_DATA"] = root.FullName;
            var marker = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(root.FullName, ".owned"), marker);
            start.Environment["COMMLAB_CHILD_NONCE"] = marker;
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Unable to start keyboard test");
            try
            {
                var budget = SmokeTime.Start + SmokeTime.Close;
                if (!child.WaitForExit((int)Math.Min(int.MaxValue, budget.TotalMilliseconds)))
                    throw new TimeoutException($"Keyboard test exceeded {budget.TotalSeconds:N0} seconds");
                Require(child.ExitCode == 0, "Keyboard fixture failed");
            }
            finally
            {
                if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(); }
            }
        }
        finally { root.Delete(true); }
    }

    public static void Child()
    {
        var root = new DirectoryInfo(Environment.CurrentDirectory);
        Require(root.FullName == WorkspaceStore.DefaultRoot() && root.Name.StartsWith("commlab-wpf-") &&
            File.ReadAllText(Path.Combine(root.FullName, ".owned")) == Environment.GetEnvironmentVariable("COMMLAB_CHILD_NONCE"),
            "Child must be launched by the fixture parent");
        Exception? failure = null;
        var sta = new Thread(() =>
        {
            try
            {
                var store = new WorkspaceStore(root.FullName);
                var profile = WorkspaceSmoke.Station();
                for (int i = 2; i < 100; i++) profile.WatchTables.Add(new WatchTable { Name = "Tank " + i });
                var doc = new WorkspaceDocument { Profiles = [profile] };
                store.Save(doc);
                var layout = WorkspaceLayout.Default(doc);
                foreach (var table in profile.WatchTables) layout.Open(ViewId.Watch("plc", table.Id));
                layout.Open(ViewId.Watch("plc","drive"));
                store.SaveLayout(layout);
                var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.Resources = new ResourceDictionary { Source = new Uri("pack://application:,,,/DBI.CommLab;component/UI/Styles.xaml") };
                var window = new MainWindow();
                window.Loaded += async (_, _) =>
                {
                    try
                    {
                        if (Environment.GetEnvironmentVariable("COMMLAB_STALL_KEYBOARD_TEST") == "1")
                            Thread.Sleep(Timeout.Infinite);
                        while (!window.IsEnabled) await Task.Delay(25);
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        await Exercise(window, store);
                    }
                    catch (Exception ex) { failure = ex; }
                    finally { app.Shutdown(); }
                };
                app.Run(window);
            }
            catch (Exception ex) { failure = ex; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (failure != null) throw new InvalidOperationException("Workspace keyboard failure", failure);
    }

    private static async Task Exercise(MainWindow window, WorkspaceStore store)
    {
        var session = Member<WorkspaceSession>(window, "_session");
        var commands = Member<System.Collections.IDictionary>(window, "_actions");
        var drive = ViewId.Watch("plc","drive");
        var sensors = ViewId.Watch("plc","sensors");
        var buttons = Member<Dictionary<ViewId,Button>>(window, "_tabs");
        var original = buttons[drive];
        var view = Member<Dictionary<ViewId, FrameworkElement>>(window, "_views")[drive];
        var grid = Member<DataGrid>(view, "_grid");
        foreach (var theme in new[] { false, true })
        {
            if (theme) ((ICommand)commands["Theme"]!).Execute(null);
            window.UpdateLayout();
            foreach (int column in new[] { 1, 3, 6 })
            {
                var text = grid.Columns[column].GetCellContent(grid.Items[0]) as TextBlock;
                Require(text != null && text.FontFamily.Source == "Consolas" && text.FontStyle == FontStyles.Normal &&
                    text.FontWeight == FontWeights.Normal, $"Numeric column {column} lost upright font in theme {theme}");
            }
        }
        ((ICommand)commands["Theme"]!).Execute(null);
        window.UpdateLayout();
        var idle = buttons.Values.Last();
        var untouched = idle.ReadLocalValue(Control.ForegroundProperty);
        var explorer = (StackPanel)window.FindName("ExplorerItems");
        var firstItem = explorer.Children[1];
        Require(session.Layout.Active == drive && buttons.Count == 100, "No fixture loaded");
        Shortcut(window, Key.Tab);
        Require(session.Layout.Active == sensors, "Ctrl+Tab did not advance");
        Shortcut(window, Key.Tab, true);
        Require(session.Layout.Active == drive, "Ctrl+Shift+Tab did not reverse");
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.StartNew();
        for (int i = 0; i < 6; i++)
        {
            Shortcut(window, Key.Tab, i % 2 == 1);
            window.UpdateLayout();
        }
        Console.WriteLine($"100 tabs · {start.Elapsed.TotalMilliseconds / 6:F2} ms · {(GC.GetAllocatedBytesForCurrentThread() - before) / 6} bytes per switch");
        Require(original == buttons[drive] && firstItem == explorer.Children[1], "Navigation rebuilt stable controls");
        Require(ReferenceEquals(untouched, idle.ReadLocalValue(Control.ForegroundProperty)),
            "Navigation rewrote the theme reference on an unrelated tab");
        Shortcut(window, Key.W);
        Require(session.Layout.Active == sensors && !buttons.ContainsKey(drive) &&
            session.ActiveProfile!.WatchTables.Count == 100, "Ctrl+W did not close only the view");
        session.ActiveProfile!.WatchTables[0].Name = "Keyboard save";
        session.Dirty = true;
        Shortcut(window, Key.S);
        while (!window.IsEnabled) await Task.Delay(25);
        Require(store.Load().Profiles[0].WatchTables[0].Name == "Keyboard save" && !session.Dirty,
            "Ctrl+S did not persist changes");

        window.Width = 1024;
        window.UpdateLayout();
        var shell = (Grid)window.FindName("Shell");
        var body = (Grid)window.FindName("Body");
        var horizontal = shell.Children.OfType<GridSplitter>().Single();
        var vertical = body.Children.OfType<GridSplitter>().Single();
        var w = shell.ColumnDefinitions[0].ActualWidth;
        var h = body.RowDefinitions[2].ActualHeight;
        for (int i = 0; i < 23; i++) Shortcut(window, Key.Right, control: false, target: horizontal);
        for (int i = 0; i < 13; i++) Shortcut(window, Key.Up, control: false, target: vertical);
        window.UpdateLayout();
        Require(session.Layout.ExplorerWidth > w && session.Layout.OutputHeight > h, "Keyboard resize did not persist");
        var width = session.Layout.ExplorerWidth;
        var height = session.Layout.OutputHeight;
        Shortcut(window, Key.W);
        window.UpdateLayout();
        Require(Math.Abs(shell.ColumnDefinitions[0].ActualWidth - width) < 1 &&
            Math.Abs(body.RowDefinitions[2].ActualHeight - height) < 1, "Compact resize lost on render");
        ((ICommand)commands["SplitRight"]!).Execute(null);
        foreach (var axis in new[] { "SplitRight", "SplitBelow" })
        {
            ((ICommand)commands[axis]!).Execute(null);
            window.UpdateLayout();
            var panes = (Grid)window.FindName("Panes");
            var grip = panes.Children.OfType<GridSplitter>().Single();
            var right = axis == "SplitRight";
            Shortcut(window, right ? Key.Right : Key.Down, control: false, target: grip);
            window.UpdateLayout();
            var fraction = right ? panes.ColumnDefinitions[0].ActualWidth / (panes.ActualWidth - grip.ActualWidth)
                : panes.RowDefinitions[0].ActualHeight / (panes.ActualHeight - grip.ActualHeight);
            Require(Math.Abs(session.Layout.Fraction - fraction) < .0001, "Last split key lost " + axis);
        }
        for (int i = 0; i < 20; i++)
        {
            Shortcut(window, Key.Right, control: false, target: horizontal);
            Shortcut(window, Key.Up, control: false, target: vertical);
        }
        window.UpdateLayout();
        Require(body.TranslatePoint(new(), shell).X + body.ActualWidth <= shell.ActualWidth + 1 &&
            body.RowDefinitions[0].ActualHeight >= 249 && body.ActualWidth >= 554, "Panels overflow");
        window.Width = 1280;
        window.Height = 800;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        for (int i = 0; i < 26; i++)
        {
            Shortcut(window, Key.Right, control: false, target: horizontal);
            Shortcut(window, Key.Up, control: false, target: vertical);
        }
        window.UpdateLayout();
        double largeWidth = shell.ColumnDefinitions[0].ActualWidth;
        double largeHeight = body.RowDefinitions[2].ActualHeight;
        Require(largeWidth > 550 && largeHeight > 300, "Could not apply large panel preferences");
        window.Width = 1024;
        window.Height = 640;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        var client = (FrameworkElement)window.Content;
        var edge = body.TranslatePoint(new(body.ActualWidth, body.RowDefinitions.Sum(r => r.ActualHeight)), client);
        Require(edge.X <= client.ActualWidth + 1 && edge.Y <= client.ActualHeight + 1,
            $"Shrunk viewport lost panel bounds {edge} against client {client.RenderSize}");
        window.Width = 1280;
        window.Height = 800;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(Math.Abs(shell.ColumnDefinitions[0].ActualWidth - largeWidth) < 1 &&
            Math.Abs(body.RowDefinitions[2].ActualHeight - largeHeight) < 1, "Expansion did not restore preferred sizes");
        ((ICommand)commands["Reset"]!).Execute(null);
        Require(Member<System.Collections.IDictionary>(window, "_views").Count == 1, "Reset leaked controls");
        session.Layout.Dark = true;
        session.MarkLayoutChanged();
        var reload = typeof(MainWindow).GetMethod("ReloadWorkspaceAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        using (File.Open(Path.Combine(store.Root, ".writer"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await (Task)reload.Invoke(window, null)!;
        Require(Member<WorkspaceSession>(window, "_session") == session && session.LayoutPending,
            "Locked reload lost pending layout");
        await (Task)reload.Invoke(window, null)!;
        Require(new WorkspaceSession(store).Layout.Dark, "Reload skipped pending changes");
        Console.WriteLine("Actual Ctrl+W/S/Tab/Shift+Tab, compact keyboard sizing, stable controls and reset verified");
    }
}
