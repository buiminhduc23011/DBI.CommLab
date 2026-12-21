using System.Diagnostics;
using CommLab.Fixtures;
using DBI.CommLab.Models;
using DBI.CommLab.Runtime;

namespace CommLab.Tests;

public sealed class PlcTransportTests
{
    private static PlcProfile NewProfile(ModbusSimulator peer, string protocol = "Modbus TCP") => new()
    {
        Host = "127.0.0.1", Port = peer.Port, StationId = 7, Protocol = protocol,
        WatchTables = [new() { Registers =
            [new() { TagName = "Speed", Address = protocol == "Modbus TCP" ? "40001" : "D0", Value = "101", RwMode = "W" }] }]
    };

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task WrongReadEnvelopeNeverBecomesGood(int index)
    {
        await using var peer = new ModbusSimulator { FlipResponseByte = index };
        var profile = NewProfile(peer);
        var row = profile.WatchTables[0].Registers[0];
        await using var monitor = new PlcMonitor();
        await monitor.StartAsync(profile);
        Assert.NotEqual("Good", row.Quality);
        Assert.Equal("101", row.Value);
        Assert.False(monitor.CanWrite(profile, row));
        Assert.Empty(peer.Writes);
    }

    [Theory]
    [InlineData("Modbus TCP", 0)]
    [InlineData("Modbus TCP", 2)]
    [InlineData("Modbus TCP", 6)]
    [InlineData("Modbus TCP", 7)]
    [InlineData("Modbus TCP", 9)]
    [InlineData("Modbus TCP", 11)]
    [InlineData("Delta AS", 0)]
    [InlineData("Delta DVP", 9)]
    public async Task WrongWriteReceiptIsUnknown(string protocol, int index)
    {
        await using var peer = new ModbusSimulator();
        var profile = NewProfile(peer, protocol);
        var row = profile.WatchTables[0].Registers[0];
        await using var monitor = new PlcMonitor();
        await monitor.StartAsync(profile);
        peer.FlipResponseByte = index;
        var receipt = await monitor.ConfirmAsync(monitor.Prepare(profile, row, "100"));
        Assert.Equal(WriteOutcome.Unknown, receipt);
        Assert.Single(peer.Writes);
        Assert.False(monitor.CanWrite(profile, row));
    }

    [Fact]
    public async Task WriteTimeoutNeedsExplicitReconnectAndNeverRetries()
    {
        var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var peer = new ModbusSimulator { PauseWrites = blocker.Task };
        var profile = NewProfile(peer);
        var row = profile.WatchTables[0].Registers[0];
        await using var monitor = new PlcMonitor();
        await monitor.StartAsync(profile);
        var result = await monitor.ConfirmAsync(monitor.Prepare(profile, row, "203")).WaitAsync(TimeSpan.FromSeconds(10));
        blocker.TrySetResult();
        Assert.Equal(WriteOutcome.Unknown, result);
        Assert.Equal(PlcState.Offline, monitor.State);
        Assert.Equal("1450", row.Value);
        Assert.Equal("N/A", row.Quality);
        await monitor.PollAsync();
        Assert.Equal(1, peer.Connections);
        Assert.Single(peer.Writes);
    }

    [Theory]
    [InlineData("Modbus TCP", 6)]
    [InlineData("Delta AS", 16)]
    public async Task SegmentedTcpReadAndWrite(string protocol, int fc)
    {
        await using var peer = new ModbusSimulator { SplitReply = true };
        var profile = NewProfile(peer, protocol);
        var row = profile.WatchTables[0].Registers[0];
        await using var monitor = new PlcMonitor();
        await monitor.StartAsync(profile);
        Assert.Equal("1450", row.Value);
        Assert.Equal(WriteOutcome.ReadBack, await monitor.ConfirmAsync(monitor.Prepare(profile, row, "88")));
        Assert.Equal("88", row.Value);
        Assert.Equal(fc, Assert.Single(peer.Writes).Function);
    }

    [Fact]
    public async Task BrokenSocketTakesSessionOfflineAndDisablesWrites()
    {
        await using var peer = new ModbusSimulator();
        var profile = NewProfile(peer);
        var row = profile.WatchTables[0].Registers[0];
        await using var monitor = new PlcMonitor();
        await monitor.StartAsync(profile);
        var pending = monitor.Prepare(profile, row, "99");
        peer.DropReadReply = true;
        await monitor.PollAsync();
        Assert.Equal("1450", row.Value);
        Assert.Equal("N/A", row.Quality);
        Assert.Equal(PlcState.Offline, monitor.State);
        Assert.Equal(WriteOutcome.Blocked, await monitor.ConfirmAsync(pending));
        Assert.Empty(peer.Writes);
    }

    [Fact]
    public async Task LongWatchCycleReportsRealRequestsAndPreservesOrder()
    {
        await using var peer = new ModbusSimulator();
        var profile = NewProfile(peer);
        var tags = profile.WatchTables[0].Registers;
        tags.Clear();
        for (int i = 8000; i > 0; --i)
        {
            tags.Add(new() { TagName = "T" + i, Address = (i + 40000).ToString() });
            peer.Words[i - 1] = (ushort)i;
        }
        await using var monitor = new PlcMonitor();
        await monitor.StartAsync(profile);
        long before = GC.GetTotalAllocatedBytes();
        var clock = Stopwatch.StartNew();
        await monitor.PollAsync();
        Console.WriteLine($"8000 tags · {monitor.Requests} requests · {clock.Elapsed.TotalMilliseconds:F1} ms · allocated {GC.GetTotalAllocatedBytes() - before} bytes");
        Assert.Equal(64, monitor.Requests);
        Assert.Equal(128, peer.Reads);
        Assert.Equal("8000", tags[0].Value);
        Assert.Equal("1", tags[^1].Value);
        Assert.All(tags, r => Assert.Equal("Good", r.Quality));
    }
}
