using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using CommLab.Fixtures;
using DBI.CommLab.Mqtt;
using DBI.CommLab.Storage;
using MQTTnet;
using MQTTnet.Formatter;
using static DesktopApp;
using static MqttSmoke;

internal static class MqttBurst
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wparam, nint lparam,
        uint flags, uint timeout, out nint result);

    public static async Task Run(string exe, bool pilot)
    {
        int events = pilot ? 1024 : 16384, topics = pilot ? 256 : 4096, bytes = 1024;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        using var app = new DesktopApp(exe);
        await using var a = await MqttBroker.StartAsync();
        await using var b = await MqttBroker.StartAsync();
        var left = Profile(a);
        var right = Profile(b, "B");
        new WorkspaceStore(app.Root).Save(new() { Brokers = [left, right] });
        app.Open();
        app.Resize(1280, 800);
        Connect(app, left, "lab/#");
        app.Invoke("Open:B");
        app.Invoke("SplitRight");
        Connect(app, right, "lab/#");
        using var pa = await a.Peer("publisherA", MqttProtocolVersion.V500, ct);
        using var pb = await b.Peer("publisherB", MqttProtocolVersion.V500, ct);
        app.RequireSideBySide("View:A", "View:B");
        var sw = Stopwatch.StartNew();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var theme = app.Find("Theme");
        var change = (InvokePattern)theme.GetCurrentPattern(InvokePattern.Pattern);
        var search = (ValuePattern)app.Find("TopicSearch:A").GetCurrentPattern(ValuePattern.Pattern);
        var window = app.Process.MainWindowHandle;
        var pings = new List<double>();
        long last = 0;
        async Task Probe()
        {
            await start.Task.WaitAsync(ct);
            do
            {
                var current = Stopwatch.GetTimestamp();
                // WM_NULL on this exact test HWND. Avoid UIA subtree enumeration in the response measurement.
                Require(SendMessageTimeout(window, 0, 0, 0, 2, 5000, out _) != 0, "Unresponsive window");
                pings.Add(Math.Round(Stopwatch.GetElapsedTime(current).TotalMilliseconds, 3));
                await Task.Delay(50, ct);
            } while (Volatile.Read(ref last) == 0);
        }
        async Task Send(IMqttClient source, byte marker)
        {
            var body = Enumerable.Repeat(marker, bytes).ToArray();
            await start.Task.WaitAsync(ct);
            for (int n = 0; n < events; n++)
            {
                await MqttBroker.Send(source, "lab/drive/" + (n % topics), body, 0, false, ct);
                if ((n & 63) == 63) await Task.Delay(8, ct);
            }
        }
        var ping = Task.Run(Probe, ct);
        var producers = Task.WhenAll(Task.Run(() => Send(pa, 65), ct), Task.Run(() => Send(pb, 66), ct))
            .ContinueWith(t =>
            {
                Interlocked.Exchange(ref last, sw.ElapsedTicks);
                t.GetAwaiter().GetResult();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var actions = new List<object>();
        app.Process.Refresh();
        long before = app.Process.WorkingSet64;
        sw.Restart();
        start.SetResult();
        for (int n = 0; n < 6; n++)
        {
            var clock = Stopwatch.StartNew();
            var value = n % 2 == 0 ? "drive/1" : "";
            search.SetValue(value);
            app.Wait(() => search.Current.Value == value, "Search unresponsive");
            double searchMs = clock.Elapsed.TotalMilliseconds;
            change.Invoke();
            app.Wait(() => theme.Current.Name == (n % 2 == 0 ? "Switch to light theme" : "Switch to dark theme"),
                "Theme change did not complete");
            actions.Add(new { searchMs, themeMs = clock.Elapsed.TotalMilliseconds - searchMs });
            if (producers.IsCompleted) break;
            await Task.Delay(120, ct);
        }
        await Task.WhenAll(producers, ping);
        double sentMs = last * 1000.0 / Stopwatch.Frequency;
        foreach (var key in new[] { "A", "B" })
        {
            app.Wait(() => app.TextOf("Counters:" + key)?.Contains($"RX {events} ") == true &&
                app.TextOf("Loss:" + key)?.Contains("Backlog 0 ") == true, "Reader did not catch up " + key, 30);
        }
        double drainedMs = sw.Elapsed.TotalMilliseconds;
        var details = new List<string>();
        foreach (var key in new[] { "A", "B" })
        {
            var counter = app.Name("Counters:" + key);
            var loss = app.Name("Loss:" + key);
            Require(counter.Contains(Math.Min(topics, MqttLimits.Topics) + " topics"), "Topic index size · " + counter);
            int Count(string label) => int.Parse(loss.Split(label + " ", StringSplitOptions.None)[1].Split(' ')[0]);
            int gap = Count("Gap"), evicted = Count("Evicted");
            Require(gap + evicted + (pilot ? events : MqttLimits.Topics) == events &&
                Count("Wire gaps") == 0 && Count("Oversize") == 0, "Unaccounted loss · " + loss);
            var needle = "lab/drive/" + (topics - 1);
            app.SetText("TopicSearch:" + key, needle);
            Select(app, "Topics:" + key, needle);
            ExpectPayload(app, key, new string(key[0], bytes));
            details.Add(counter + " · " + loss);
        }
        app.Process.Refresh();
        var snapshot = new { utc = DateTimeOffset.UtcNow, pilot, events, topics, bytes, dpi = app.Dpi, sentMs, drainedMs,
            actions, pings, before, peak = app.Process.PeakWorkingSet64, working = app.Process.WorkingSet64, privateBytes = app.Process.PrivateMemorySize64, details };
        app.Close();
        Require(a.Sends.Count == events && b.Sends.Count == events, "Wrong burst counts");
        string path = Path.Combine("artifacts", "measurements", pilot ? "ui-mqtt-pilot.json" : "ui-mqtt-full.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var report = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, report);
        Console.WriteLine(report);
    }
}
