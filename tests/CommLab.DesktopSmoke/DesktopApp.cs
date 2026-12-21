using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

internal sealed class DesktopApp(string executable) : IDisposable
{
    private Process? _process;
    public string Root { get; } = Directory.CreateTempSubdirectory("commlab-desktop-").FullName;
    public Process Process => _process ?? throw new InvalidOperationException("No app.");
    public AutomationElement Window => AutomationElement.FromHandle(Process.MainWindowHandle);
    public static string Screens => Path.GetFullPath(Path.Combine("artifacts", "screenshots"));

    public static void Require(bool check, string message)
    {
        if (!check) throw new InvalidDataException(message);
    }

    public void Open()
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = Root };
        start.Environment["Storage__SqlitePath"] = Path.Combine(Root, "legacy.db");
        start.Environment["DBI_COMMLAB_TEST_DATA"] = Root;
        _process = Process.Start(start) ?? throw new InvalidOperationException("Process did not start.");
        Wait(() =>
        {
            Process.Refresh();
            return Process.MainWindowHandle != IntPtr.Zero && Process.MainWindowTitle == "DBI.CommLab";
        }, "Expected DBI.CommLab window", 20);
        RequireName("PlcStatus", "Offline");
        Wait(() => Window.Current.IsEnabled, "Workspace did not finish loading", 20);
        NoSockets();
    }

    public void NoSockets() => NetworkCheck.RequireOffline(Process.Id);

    public void Close()
    {
        Wait(() => Window.Current.IsEnabled && Maybe("Modal") == null, "Window still busy on close");
        Require(Process.CloseMainWindow(), "Close was declined");
        Require(Process.WaitForExit(10000), "Window did not exit after close");
        Require(Process.ExitCode == 0, $"Window exit code {Process.ExitCode}");
        Process.Dispose();
        _process = null;
    }

    public void Dispose()
    {
        if (_process is { HasExited: false })
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
        }
        _process?.Dispose();
        Directory.Delete(Root, recursive: true);
    }

    public void Wait(Func<bool> check, string message, int seconds = 10)
    {
        var sw = Stopwatch.StartNew();
        do
        {
            if (Process.HasExited) throw new InvalidOperationException($"App exited ({Process.ExitCode}) during {message}");
            try { if (check()) return; }
            catch (ElementNotAvailableException) { }
            catch (COMException) { }
            Thread.Sleep(50);
        }
        while (sw.Elapsed.TotalSeconds < seconds);
        throw new TimeoutException(message + " · owner enabled " + IsOwnerEnabled +
            " · modal " + TextOf("Modal") + " · available controls " + string.Join(" ", Ids().Take(100)));
    }

    public IEnumerable<string> Ids() => Window.FindAll(TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition)
        .Cast<AutomationElement>().Select(e => e.Current.AutomationId).Where(s => !string.IsNullOrEmpty(s));

    public AutomationElement? Maybe(string id, AutomationElement? parent = null)
    {
        var match = new PropertyCondition(AutomationElement.AutomationIdProperty, id);
        var scope = parent ?? Window;
        var found = scope.FindFirst(TreeScope.Descendants, match);
        if (found != null || parent != null) return found;
        // Windows can expose a modal in its own UIA tree when activation or DPI changes.
        // Only query the enabled popup of this process, never another desktop window.
        var owner = Process.MainWindowHandle;
        var popup = GetWindow(owner, 6); // GW_ENABLEDPOPUP
        if (popup == 0 || popup == owner || GetWindowThreadProcessId(popup, out var pid) == 0 || pid != Process.Id)
            return null;
        var dialog = AutomationElement.FromHandle(popup);
        if (dialog.Current.AutomationId != "Modal") return null;
        return id == "Modal" ? dialog : dialog.FindFirst(TreeScope.Descendants, match);
    }

    public bool IsOwnerEnabled => IsWindowEnabled(Process.MainWindowHandle);

    public AutomationElement Find(string id)
    {
        AutomationElement? result = null;
        Wait(() => (result = Maybe(id)) != null, $"Missing control {id}");
        return result!;
    }

    public string? TextOf(string id) => Maybe(id)?.Current.Name;
    public string Name(string id) => Find(id).Current.Name;
    public Rect Bounds(string id) => Find(id).Current.BoundingRectangle;
    public void RequireName(string id, string name) => Wait(() => TextOf(id) == name, $"Expected {id} = {name}");
    public void WaitGone(string id) => Wait(() => (id != "Modal" || IsOwnerEnabled) &&
        Maybe(id) == null, $"Still visible {id}");

    public void Invoke(string id)
    {
        var control = Find(id);
        Wait(() => (control = Maybe(id))?.Current.IsEnabled == true, "Disabled " + id);
        if (id is "Accept" or "Cancel" or "Discard")
            Wait(() => !IsOwnerEnabled && Maybe("Modal") is { Current.BoundingRectangle.Height: > 0 } &&
                       (control = Maybe(id)) is { Current.IsEnabled: true, Current.IsOffscreen: false },
                "Dialog did not finish opening for " + id);
        Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} · Invoke {id}");
        ((InvokePattern)control!.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        if (id is "Cancel" or "Discard")
            Wait(() => IsOwnerEnabled && Maybe("Modal") == null, "Modal did not close");
    }

    public void SetText(string id, string text)
    {
        var element = Find(id);
        Wait(() => element.Current.IsEnabled && element.Current.BoundingRectangle.Width > 0, "Field not ready " + id);
        ((ValuePattern)element.GetCurrentPattern(ValuePattern.Pattern)).SetValue(text);
    }

    public bool FocusInsideWindow() => AutomationElement.FocusedElement?.Current.ProcessId == Process.Id;

    public void Key(int key)
    {
        // Address only our own HWND. Never inject global input into the user's desktop.
        var handle = Process.MainWindowHandle;
        Require(PostMessage(handle, 0x100, key, 1) && PostMessage(handle, 0x101, key, unchecked((int)0xc0000001)),
            "Could not post key to the isolated test window.");
        Thread.Sleep(150);
        Console.WriteLine($"Keyboard {key} · focus inside app {FocusInsideWindow()}");
    }

    public void Resize(int width, int height)
    {
        var context = SetThreadDpiAwarenessContext(-4);
        try
        {
            EnsureRestored();
            var initial = Window.Current.BoundingRectangle;
            Console.WriteLine($"Resize {initial} at {Dpi} dpi to {width}×{height} DIP");
            var w = (int)Math.Round(width * Dpi / 96d);
            var h = (int)Math.Round(height * Dpi / 96d);
            Require(SetWindowPos(Process.MainWindowHandle, 0, 0, 0, w, h, 0x16), "Resize failed");
            Thread.Sleep(200);
            EnsureRestored();
            var bounds = Window.Current.BoundingRectangle;
            Require(Math.Abs(bounds.Width - w) <= 2 && Math.Abs(bounds.Height - h) <= 2,
                $"Window size {w} × {h}, got {bounds} at {Dpi} dpi");
        }
        finally { SetThreadDpiAwarenessContext(context); }
    }

    private delegate bool MonitorVisitor(nint display, nint dc, ref MonitorRect bounds, nint parameter);
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorVisitor callback, nint parameter);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, int flags);
    public int Dpi => (int)GetDpiForWindow(Process.MainWindowHandle);

    public void OtherDisplay(Action<int> inspect)
    {
        var context = SetThreadDpiAwarenessContext(-4);
        try
        {
            var monitors = new List<MonitorRect>();
            Require(EnumDisplayMonitors(0, 0, (nint display, nint dc, ref MonitorRect rect, nint parameter) =>
                { monitors.Add(rect); return true; }, 0), "Cannot enumerate displays");
            var current = Window.Current.BoundingRectangle;
            int firstDpi = Dpi;
            var hwnd = Process.MainWindowHandle;
            foreach (var display in monitors)
            {
                if (current.Contains(display.Left + (display.Right - display.Left) / 2, display.Top + (display.Bottom - display.Top) / 2)) continue;
                Require(SetWindowPos(hwnd, 0, display.Left + 10, display.Top + 10, 0, 0, 0x15), "Cannot move owned window");
                Thread.Sleep(500);
                Console.WriteLine($"Additional display {display.Right - display.Left}×{display.Bottom - display.Top} at {Dpi} dpi");
                if (Dpi != firstDpi) inspect(Dpi);
                Require(SetWindowPos(hwnd, 0, (int)current.Left, (int)current.Top, 0, 0, 0x15), "Cannot return owned window");
                Wait(() => Dpi == firstDpi, "Original display DPI was not restored");
            }
        }
        finally { SetThreadDpiAwarenessContext(context); }
    }

    public void RequireSideBySide(string first, string second) =>
        Wait(() => Maybe(first)?.Current.BoundingRectangle is { Width: > 0 } a &&
            Maybe(second)?.Current.BoundingRectangle is { Width: > 0 } b && a.Right <= b.Left + 1,
            $"Views {first} and {second} must be side by side");

    public void Capture(string label)
    {
        // Capture only the owned HWND, even when it is covered by another window.
        EnsureRestored();
        Thread.Sleep(300);
        var hwnd = Process.MainWindowHandle;
        var rect = Window.Current.BoundingRectangle;
        int w = (int)rect.Width, h = (int)rect.Height;
        var source = GetDC(hwnd);
        var dc = CreateCompatibleDC(source);
        var bitmap = CreateCompatibleBitmap(source, w, h);
        var previous = SelectObject(dc, bitmap);
        try
        {
            Require(PrintWindow(hwnd, dc, 2), "PrintWindow failed");
            var frame = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(frame));
            Directory.CreateDirectory(Screens);
            using var output = File.Create(Path.Combine(Screens, label + ".png"));
            png.Save(output);
            Console.WriteLine($"{label} · {w}×{h} · {GetDpiForWindow(hwnd)} dpi");
        }
        finally
        {
            SelectObject(dc, previous);
            DeleteObject(bitmap);
            DeleteDC(dc);
            ReleaseDC(hwnd, source);
        }
    }

    public void CaptureTheme(string label, bool dark)
    {
        RequireName("Theme", dark ? "Switch to light theme" : "Switch to dark theme");
        var clock = Stopwatch.StartNew();
        do
        {
            Capture(label);
            if (MatchesPalette(label, dark)) return;
        } while (clock.Elapsed < TimeSpan.FromSeconds(5));
        throw new InvalidDataException("Wrong background on " + label);
    }

    private static bool MatchesPalette(string label, bool dark)
    {
        using var input = File.OpenRead(Path.Combine(Screens, label + ".png"));
        var frame = BitmapFrame.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var image = new FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgr32, null, 0);
        var pixel = new byte[4];
        image.CopyPixels(new Int32Rect(image.PixelWidth / 2, image.PixelHeight / 2, 1, 1), pixel, 4, 0);
        return dark ? pixel[0] == 50 && pixel[1] == 40 && pixel[2] == 32 : pixel.Take(3).All(p => p == 255);
    }

    private void EnsureRestored()
    {
        var handle = Process.MainWindowHandle;
        if (!IsIconic(handle)) return;
        ShowWindowAsync(handle, 4); // SW_SHOWNOACTIVATE. Restore only the app owned by this test.
        Wait(() => !IsIconic(handle) && Window.Current.BoundingRectangle.Width > 800, "Test window is minimized");
    }

    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, int msg, nint wparam, nint lparam);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint dc, int w, int h);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint bitmap);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
}
