using CommLab.Fixtures;
using DBI.CommLab.Models;
using DBI.CommLab.Runtime;

namespace CommLab.Tests;

public sealed class PlcMonitorTests
{
    private static PlcProfile Station(ModbusSimulator peer) => new()
    {
        Name = "Pump", Host = "127.0.0.1", Port = peer.Port, StationId = 7,
        WatchTables =
        [
            new() { Id = "table:a", Registers = [new() { Id = "same", Address = "00001", RwMode = "W", DataType = "Bool" }] },
            new() { Id = "t", Registers = [new() { Id = "same", Address = "40001", RwMode = "W", DataType = "Int16" }] }
        ]
    };

    [Fact]
    public async Task ReadsAllTablesWithScopedIdsAndKeepsLastValueOnStop()
    {
        await using var peer = new ModbusSimulator();
        await using var monitor = new PlcMonitor();
        var profile = Station(peer);
        peer.Coils[0] = true;
        var first = profile.WatchTables[0].Registers[0];
        var second = profile.WatchTables[1].Registers[0];
        Assert.False(monitor.CanWrite(profile, first));
        await monitor.StartAsync(profile);
        Assert.Equal(PlcState.Connected, monitor.State);
        Assert.Equal(2, peer.Reads);
        Assert.Equal(2, monitor.Requests);
        Assert.Equal("1", first.Value);
        Assert.Equal("1450", second.Value);
        Assert.Equal("Good", first.Quality);
        Assert.NotEqual("-", second.LastUpdate);
        Assert.True(monitor.CanWrite(profile, first));
        await Assert.ThrowsAsync<InvalidOperationException>(() => monitor.StartAsync(Station(peer)));
        peer.Words[0] = 997;
        await monitor.PollAsync();
        Assert.Equal("997", second.Value);
        await monitor.StopAsync();
        await monitor.PollAsync();
        Assert.Equal(4, peer.Reads);
        Assert.Equal("N/A", second.Quality);
        Assert.Equal("997", second.Value);
        Assert.False(monitor.CanWrite(profile, first));
        Assert.Empty(peer.Writes);
    }

    [Fact]
    public async Task ConfirmationIsSingleUseAndReadbackRequiresRealReply()
    {
        await using var peer = new ModbusSimulator();
        await using var monitor = new PlcMonitor();
        var profile = Station(peer);
        var row = profile.WatchTables[1].Registers[0];
        await monitor.StartAsync(profile);
        var change = monitor.Prepare(profile, row, "1900");
        Assert.Contains("Pump", change.Summary);
        Assert.Contains("127.0.0.1:" + peer.Port, change.Summary);
        Assert.Contains("unit 7", change.Summary);
        Assert.Contains("40001", change.Summary);
        Assert.Contains("Int16", change.Summary);
        Assert.Contains("1900", change.Summary);
        Assert.Empty(peer.Writes);
        var status = await monitor.ConfirmAsync(change);
        Assert.Equal(WriteOutcome.ReadBack, status);
        Assert.Equal("1900", row.Value);
        Assert.Equal(WriteOutcome.Blocked, await monitor.ConfirmAsync(change));
        Assert.Equal((7, 6, 0, 1900), Assert.Single(peer.Writes));
        peer.DropReadReply = true;
        Assert.Equal(WriteOutcome.Acknowledged, await monitor.ConfirmAsync(monitor.Prepare(profile, row, "1555")));
        Assert.Equal("1900", row.Value);
        Assert.NotEqual("Good", row.Quality);
        Assert.Equal(2, peer.Writes.Count);
        Assert.True(monitor.Errors > 0);
    }

    [Fact]
    public async Task FailedAckDoesNotCauseRetryOrOptimisticChange()
    {
        await using var peer = new ModbusSimulator { DropWriteReply = true };
        await using var monitor = new PlcMonitor();
        var profile = Station(peer);
        var row = profile.WatchTables[1].Registers[0];
        await monitor.StartAsync(profile);
        var change = monitor.Prepare(profile, row, "1520");
        Assert.Equal(WriteOutcome.Unknown, await monitor.ConfirmAsync(change));
        Assert.Equal("1450", row.Value);
        await monitor.PollAsync();
        Assert.Equal(WriteOutcome.Blocked, await monitor.ConfirmAsync(change));
        Assert.Equal((7, 6, 0, 1520), Assert.Single(peer.Writes));
    }

    [Theory]
    [InlineData("read-only")]
    [InlineData("address")]
    [InlineData("type")]
    [InlineData("profile")]
    [InlineData("route")]
    [InlineData("deleted")]
    [InlineData("cancel")]
    [InlineData("stop")]
    [InlineData("restart")]
    public async Task ChangedOrCancelledTargetsNeverWrite(string edit)
    {
        await using var peer = new ModbusSimulator();
        await using var monitor = new PlcMonitor();
        var profile = Station(peer);
        var row = profile.WatchTables[1].Registers[0];
        Assert.Throws<InvalidOperationException>(() => monitor.Prepare(profile, row, "1500"));
        await monitor.StartAsync(profile);
        Assert.False(monitor.CanWrite(Station(peer), row));
        Assert.Throws<ArgumentException>(() => monitor.Prepare(profile, row, "70000"));
        var change = monitor.Prepare(profile, row, "1500");
        switch (edit)
        {
            case "read-only": row.RwMode = "R"; break;
            case "address": row.Address = "40004"; break;
            case "type": row.DataType = "UInt16"; break;
            case "profile": profile.Name += "-test"; break;
            case "route": profile.StationId = 5; break;
            case "deleted": profile.WatchTables[1].Registers.Clear(); break;
            case "cancel": monitor.Cancel(change); break;
            case "stop": await monitor.StopAsync(); break;
            case "restart": await monitor.StopAsync(); await monitor.StartAsync(profile); break;
        }
        Assert.Equal(WriteOutcome.Blocked, await monitor.ConfirmAsync(change));
        Assert.Empty(peer.Writes);
    }

    [Fact]
    public async Task FailedWriteAfterRemovingAnotherTableStillDisarmsSession()
    {
        var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var peer = new ModbusSimulator { PauseWrites = pause.Task, DropWriteReply = true };
        await using var monitor = new PlcMonitor();
        var profile = Station(peer);
        var row = profile.WatchTables[1].Registers[0];
        await monitor.StartAsync(profile);
        var writing = monitor.ConfirmAsync(monitor.Prepare(profile, row, "1900"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (peer.Writes.IsEmpty) await Task.Delay(5, deadline.Token);
        profile.WatchTables.RemoveAt(0);
        monitor.Edited(profile);
        pause.SetResult();
        Assert.Equal(WriteOutcome.Unknown, await writing);
        Assert.Equal(PlcState.Offline, monitor.State);
        Assert.False(monitor.CanWrite(profile, row));
        Assert.Equal("N/A", row.Quality);
        Assert.Equal("1450", row.Value);
        Assert.Single(peer.Writes);
    }

    [Fact]
    public async Task LostReadbackAfterEditingAnotherTableStillDisarmsSession()
    {
        await using var peer = new ModbusSimulator();
        await using var monitor = new PlcMonitor();
        var profile = Station(peer);
        var row = profile.WatchTables[1].Registers[0];
        await monitor.StartAsync(profile);
        var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.PauseReads = pause.Task;
        peer.DropReadReply = true;
        var previous = peer.Reads;
        var writing = monitor.ConfirmAsync(monitor.Prepare(profile, row, "1100"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (peer.Reads == previous) await Task.Delay(5, deadline.Token);
        profile.WatchTables.RemoveAt(0);
        monitor.Edited(profile);
        pause.SetResult();
        Assert.Equal(WriteOutcome.Acknowledged, await writing);
        Assert.Equal(PlcState.Offline, monitor.State);
        Assert.False(monitor.CanWrite(profile, row));
        Assert.Equal("N/A", row.Quality);
        Assert.Equal("1450", row.Value);
        Assert.Single(peer.Writes);
    }

    [Fact]
    public async Task EffectiveFloatShownAndUnderflowNeverWrites()
    {
        await using var peer = new ModbusSimulator();
        await using var monitor = new PlcMonitor();
        var profile = Station(peer);
        var row = profile.WatchTables[1].Registers[0];
        row.DataType = "Float";
        await monitor.StartAsync(profile);
        foreach (var invalid in new[] { "1e-50", "-0.001e-245", "-1e-46", "1e-99999999" })
            Assert.Throws<ArgumentException>(() => monitor.Prepare(profile, row, invalid));
        Assert.Empty(peer.Writes);
        var rounded = monitor.Prepare(profile, row, "16777217");
        Assert.Contains("16777216", rounded.Summary);
        Assert.Contains("1.5", monitor.Prepare(profile, row, "\u00a01.5\u2009").Summary);
        var change = monitor.Prepare(profile, row, "1e-45");
        Assert.Equal(WriteOutcome.ReadBack, await monitor.ConfirmAsync(change));
        Assert.Equal(1, peer.Words[1]);
        Assert.Equal(WriteOutcome.ReadBack, await monitor.ConfirmAsync(monitor.Prepare(profile, row, "0.000E-99")));
        Assert.Equal(0, peer.Words[1]);
        Assert.Equal(2, peer.Writes.Count);
    }

    [Fact]
    public async Task LostTransportCannotRemainWritableWhenTagsAreEditedDuringRead()
    {
        await using var peer = new ModbusSimulator();
        await using var monitor = new PlcMonitor();
        var profile = Station(peer);
        var row = profile.WatchTables[1].Registers[0];
        await monitor.StartAsync(profile);
        var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.DropReadReply = true;
        peer.PauseReads = pause.Task;
        var reading = monitor.PollAsync();
        monitor.Edited(profile);
        pause.SetResult();
        await reading;
        Assert.Equal(PlcState.Offline, monitor.State);
        Assert.False(monitor.CanWrite(profile, row));
        Assert.Equal("N/A", row.Quality);
        Assert.Equal("1450", row.Value);
        Assert.NotNull(monitor.LastError);
    }

    [Fact]
    public async Task OldReadAndQueuedWriteDiscardedAfterEditingAnotherAddress()
    {
        await using var peer = new ModbusSimulator();
        await using var monitor = new PlcMonitor();
        var profile = Station(peer);
        var row = profile.WatchTables[1].Registers[0];
        await monitor.StartAsync(profile);
        var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.PauseReads = pause.Task;
        peer.Words[0] = 232;
        peer.Words[1] = 993;
        var reading = monitor.PollAsync();
        await monitor.PollAsync();
        Assert.Equal(1, monitor.Skipped);
        var write = monitor.ConfirmAsync(monitor.Prepare(profile, row, "1900"));
        row.Address = "40002";
        monitor.Edited(profile);
        pause.SetResult();
        await reading;
        Assert.Equal(WriteOutcome.Blocked, await write);
        Assert.Empty(peer.Writes);
        Assert.NotEqual("232", row.Value);
        await monitor.PollAsync();
        Assert.Equal("993", row.Value);
    }

    [Fact]
    public async Task OneUnsupportedAddressDoesNotDisableOtherWatchesOrBecomeWritable()
    {
        await using var peer = new ModbusSimulator();
        await using var monitor = new PlcMonitor();
        var profile = Station(peer);
        var table = profile.WatchTables[0];
        var broken = new Register { Address = "HR105537", RwMode = "W", Value = "50" };
        var input = new Register { Address = "30001", RwMode = "W" };
        table.Registers.AddRange([broken, input]);
        await monitor.StartAsync(profile);
        Assert.Equal("Bad", broken.Quality);
        Assert.Equal("50", broken.Value);
        Assert.Equal("1450", input.Value);
        Assert.False(monitor.CanWrite(profile, broken));
        Assert.False(monitor.CanWrite(profile, input));
        Assert.Equal("Good", table.Registers[0].Quality);
        Assert.Empty(peer.Writes);
    }
}
