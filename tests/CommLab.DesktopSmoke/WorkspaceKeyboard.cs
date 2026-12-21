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
        Exception? failure = null;
        var sta = new Thread(() =>
        {
            var root = Directory.CreateTempSubdirectory("commlab-wpf-");
            var old = Environment.GetEnvironmentVariable("DBI_COMMLAB_TEST_DATA");
            Environment.SetEnvironmentVariable("DBI_COMMLAB_TEST_DATA", root.FullName);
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
                var limit = new DispatcherTimer { Interval = TimeSpan.FromSeconds(40) };
                limit.Tick += (_, _) => { failure = new TimeoutException("Window shortcut probe"); app.Shutdown(); };
                limit.Start();
                window.Loaded += async (_, _) =>
                {
                    try
                    {
                        while (!window.IsEnabled) await Task.Delay(25);
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        await Exercise(window, store);
                    }
                    catch (Exception ex) { failure = ex; }
                    finally { limit.Stop(); app.Shutdown(); }
                };
                app.Run(window);
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                Environment.SetEnvironmentVariable("DBI_COMMLAB_TEST_DATA", old);
                root.Delete(true);
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (!sta.Join(TimeSpan.FromSeconds(60))) throw new TimeoutException("STA did not stop");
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
        Shortcut(window, Key.Right, control: false, target: horizontal);
        Shortcut(window, Key.Up, control: false, target: vertical);
        window.UpdateLayout();
        Require(session.Layout.ExplorerWidth > w && session.Layout.OutputHeight > h, "Keyboard resize did not persist");
        var width = session.Layout.ExplorerWidth;
        var height = session.Layout.OutputHeight;
        Shortcut(window, Key.W);
        window.UpdateLayout();
        Require(Math.Abs(shell.ColumnDefinitions[0].ActualWidth - width) < 1 &&
            Math.Abs(body.RowDefinitions[2].ActualHeight - height) < 1, "Compact resize lost on render");
        ((ICommand)commands["Reset"]!).Execute(null);
        Require(Member<System.Collections.IDictionary>(window, "_views").Count == 1, "Reset leaked controls");
        Console.WriteLine("Actual Ctrl+W/S/Tab/Shift+Tab, compact keyboard sizing, stable controls and reset verified");
    }
}
