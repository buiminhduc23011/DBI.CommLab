using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using CommLab.Fixtures;
using DBI.CommLab.Mqtt;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

if (args is not ["--calibrate" or "--pilot" or "--full"])
{
    Console.Error.WriteLine("Expected --calibrate, --pilot or --full");
    return 2;
}
bool calibration = args[0] == "--calibrate";
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
var token = deadline.Token;
using var process = Process.GetCurrentProcess();
var results = new List<object>();
var samples = args[0] switch
{
    "--calibrate" => new[] { (128, 16, 32, 0, 0), (512, 128, 512, 0, 0), (2048, 1024, 1024, 0, 0),
        (256, 64, 32768, 0, 0), (24, 8, 524288, 0, 0) },
    "--pilot" => [(96, 16, 32, 2, 50), (2600, 1200, 1024, 0, -1), (288, 32, 32768, 0, 250),
        (6, 6, 524289, 0, -1)],
    _ => [(256, 16, 32, 5, 50), (1024, 128, 512, 1, 50), (2048, 1024, 1024, 0, 50),
        (8192, 4096, 1024, 0, 250), (16384, 4096, 1024, 0, -1), (1024, 256, 32768, 0, 250),
        (128, 1, 524288, 0, -1), (80, 8, 524289, 0, -1), (24, 8, 1048576, 0, 50)]
};
foreach (var (events, topics, size, intervalMs, displayMs) in samples)
{
    GC.Collect();
    process.Refresh();
    long startBytes = process.WorkingSet64;
    var pair = await Task.WhenAll(Enumerable.Range(0, 2).Select(index => calibration
        ? Calibrate(index, events, topics, size, token)
        : Measure(index, events, topics, size, intervalMs, displayMs, token)));
    process.Refresh();
    results.Add(new { events, topics, size, intervalMs, displayMs, pair, startBytes, workingSet = process.WorkingSet64,
        privateBytes = process.PrivateMemorySize64, peakWorkingSet = process.PeakWorkingSet64 });
}
var summary = new { mode = args[0], time = DateTimeOffset.UtcNow, os = Environment.OSVersion.VersionString,
    runtime = RuntimeInformation.FrameworkDescription, logicalCpus = Environment.ProcessorCount,
    cpu = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"), ramAvailableToGC = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
    scope = "Two loopback brokers and two pairs of client and publisher, in-process, no disk history", results };
Directory.CreateDirectory("artifacts/measurements");
var path = $"artifacts/measurements/mqtt-{args[0][2..]}.json";
await File.WriteAllTextAsync(path, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }), token);
Console.WriteLine("PASS " + path);
return 0;

static async Task<object> Measure(int index, int events, int topics, int size, int intervalMs, int displayMs, CancellationToken token)
{
    await using var broker = await MqttBroker.StartAsync();
    await using var session = new MqttSession(new() { Port = broker.Port, ClientId = "receiver" + index });
    using var sender = await broker.Peer("source", MqttProtocolVersion.V500, token);
    if (!(await session.ConnectAsync(token)).Success || !(await session.SubscribeAsync(new("lab/+/value", 0), token)).Success)
        throw new InvalidDataException("Connect or SUBACK failed.");
    var sent = new long[events];
    var payload = new byte[size];
    payload[4] = (byte)index;
    var cursor = session.Inbox.Tail;
    var history = new MqttHistory();
    var age = new List<double>();
    long missing = 0, peakPending = 0, maxToBroker = 0;
    int displayed = 0, updates = 0;
    double maxDrainMs = 0;
    var elapsed = Stopwatch.StartNew();
    async Task Produce()
    {
        for (int i = 0; i < events; i++)
        {
            token.ThrowIfCancellationRequested();
            BitConverter.TryWriteBytes(payload, i);
            sent[i] = Stopwatch.GetTimestamp();
            await MqttBroker.Send(sender, "lab/" + (i % topics) + "/value", payload, 0, false, token);
            maxToBroker = Math.Max(maxToBroker, i + 1 - session.Inbox.Stats.Received);
            if (intervalMs > 0) await Task.Delay(intervalMs, token);
        }
        while (session.Inbox.Stats.Received < events)
        {
            if (session.Status.State != MqttState.Connected || elapsed.Elapsed.TotalSeconds > 45)
                throw new TimeoutException($"Received {session.Inbox.Stats.Received}/{events}, {session.Status.Last.Code}");
            await Task.Delay(4, token);
        }
    }
    void Drain()
    {
        var start = Stopwatch.GetTimestamp();
        peakPending = Math.Max(peakPending, session.Inbox.Tail.Sequence - cursor.Sequence);
        var page = session.Inbox.Read(cursor);
        if (page.Reset || page.Items.Count > MqttLimits.BatchCount || page.Items.Sum(x => x.Cost) > MqttLimits.BatchBytes)
            throw new InvalidDataException("Invalid batch");
        missing += page.Missing;
        foreach (var item in page.Items)
        {
            int i = checked((int)item.Sequence - 1);
            if (i != missing + displayed || item.Length != size || item.Topic != "lab/" + (i % topics) + "/value"
                || item.Complete != (size <= MqttLimits.PayloadBytes) || !item.Complete && item.Payload.Length != 0
                || item.Complete && (item.Payload.Span[4] != index || BitConverter.ToInt32(item.Payload.Span) != i))
                throw new InvalidDataException("Arrival mismatch");
            age.Add(Stopwatch.GetElapsedTime(sent[i]).TotalMilliseconds);
            history.Add(item);
            displayed++;
        }
        updates++;
        cursor = page.Next;
        maxDrainMs = Math.Max(maxDrainMs, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        if (history.Bytes > MqttLimits.StoreBytes || history.Topics.Count > MqttLimits.Topics ||
            history.Count > MqttLimits.Events) throw new InvalidDataException("History exceeded budget");
    }

    var produce = Produce();
    if (displayMs > 0)
        while (!produce.IsCompleted)
        {
            await Task.Delay(displayMs, token);
            Drain();
        }
    await produce;
    double elapsedMs = elapsed.Elapsed.TotalMilliseconds;
    while (cursor.Sequence < events)
    {
        token.ThrowIfCancellationRequested();
        if (displayMs > 0) await Task.Delay(displayMs, token);
        Drain();
    }
    var stats = session.Inbox.Stats;
    var incoming = session.Incoming;
    if (stats.Received != events || stats.ReceivedBytes != (long)size * events || missing + displayed != events ||
        stats.Oversize != (size > MqttLimits.PayloadBytes ? events : 0) || displayed == 0 || session.Status.WireGaps != 0 ||
        stats.Count > MqttLimits.Events || stats.Bytes > MqttLimits.StoreBytes || incoming.PeakCount > MqttLimits.BatchCount ||
        incoming.PeakBytes > MqttLimits.BatchBytes || displayMs == -1 && (missing != stats.Evicted ||
            (events > MqttLimits.Events || size <= MqttLimits.PayloadBytes && (long)size * events > MqttLimits.StoreBytes) && missing == 0))
        throw new InvalidDataException("Capacity or loss accounting failure.");
    age.Sort();
    var p95Ms = age[(int)(age.Count * .95)];
    Console.WriteLine($"B{index} {events}×{size}B {topics} topics {elapsedMs:F1}ms p95 {p95Ms:F2}ms missed {missing} in {incoming.PeakBytes}B");
    await session.DisconnectAsync();
    return new { index, elapsedMs, displayed, missing, updates, incoming, stats, maxToBroker, peakPending, maxDrainMs,
        p95Ms, maxAgeMs = age[^1], historyTopics = history.Topics.Count, history.Count, history.Bytes, history.Evicted,
        history.EvictedBytes, history.EvictedTopics };
}

static async Task<object> Calibrate(int index, int events, int topics, int size, CancellationToken token)
{
    await using var broker = await MqttBroker.StartAsync();
    using var receiver = await broker.Peer("observer", MqttProtocolVersion.V500, token);
    using var sender = await broker.Peer("source", MqttProtocolVersion.V500, token);
    var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var arrivals = new long[events];
    var sent = new long[events];
    var owned = new byte[events][];
    var count = 0;
    receiver.ApplicationMessageReceivedAsync += e =>
    {
        var item = e.ApplicationMessage;
        var now = Stopwatch.GetTimestamp();
        var data = System.Buffers.BuffersExtensions.ToArray(item.Payload);
        var n = count;
        if (n >= events || data.Length != size || data[4] != index || BitConverter.ToInt32(data) != n ||
            item.Topic != "lab/" + (n % topics) + "/value")
            all.TrySetException(new InvalidDataException("Missing, duplicated or mixed packet"));
        else
        {
            owned[n] = data;
            arrivals[n] = now;
            if (Interlocked.Increment(ref count) == events) all.TrySetResult();
        }
        return Task.CompletedTask;
    };
    var sub = await receiver.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter("lab/+/value",
        MqttQualityOfServiceLevel.AtLeastOnce).Build(), token);
    if ((int)sub.Items.Single().ResultCode != 1) throw new InvalidDataException("SUBACK");
    var payload = new byte[size];
    payload[4] = (byte)index;
    var clock = Stopwatch.StartNew();
    int backlog = 0;
    for (int i = 0; i < events; i++)
    {
        BitConverter.TryWriteBytes(payload, i);
        sent[i] = Stopwatch.GetTimestamp();
        await MqttBroker.Send(sender, "lab/" + (i % topics) + "/value", payload, 0, false, token);
        backlog = Math.Max(backlog, i + 1 - Volatile.Read(ref count));
    }
    await all.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
    var elapsed = clock.Elapsed.TotalMilliseconds;
    var latency = arrivals.Select((v, i) => Stopwatch.GetElapsedTime(sent[i], v).TotalMilliseconds).Order().ToArray();
    var delays = new[] { 16, 50, 100, 250 };
    var ticks = delays.Select(ms => new { ms, busiest = arrivals.GroupBy(t =>
        (int)(Stopwatch.GetElapsedTime(sent[0], t).TotalMilliseconds / ms)).Max(g => g.Count()) }).ToArray();
    var p95 = latency[(int)(latency.Length * .95)];
    var retained = owned.Sum(p => p.Length);
    Console.WriteLine($"B{index} {events}×{size}B {topics} topics {elapsed:F1}ms p95 {p95:F2}ms backlog {backlog} max50 {ticks[1].busiest}");
    return new { index, elapsed, backlog, p95, maximumMs = latency[^1], ticks, retained, messagesPerSecond = events * 1000d / elapsed };
}
