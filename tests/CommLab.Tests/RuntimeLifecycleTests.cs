using Backend.Drivers;
using CommLab.Fixtures;
using DBI.CommLab.Runtime;

namespace CommLab.Tests;

public class RuntimeLifecycleTests
{
    private static PlcConnectionConfig Config(int port = 502) =>
        new("factory", "Line 1", "Modbus TCP", "fluentmodbus", new PlcEndpoint("127.0.0.1", port, null, null, 7));
    private static readonly ReadItemRequest[] Items = [new("speed", "40001", "Int16"), new("run", "00001", "Bool")];

    [Fact]
    public async Task SimulatorCloseDuringNextAcceptReleasesEveryListener()
    {
        for (int i = 0; i < 40; i++)
        {
            var simulator = new ModbusSimulator();
            var port = simulator.Port;
            try
            {
                using var socket = new System.Net.Sockets.TcpClient();
                await socket.ConnectAsync(System.Net.IPAddress.Loopback, port);
            }
            finally { await simulator.DisposeAsync(); }
            using var fresh = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
            fresh.Start();
        }
    }

    [Fact]
    public async Task OfflineThenOneLoopbackConnectionAndExactlyOneWrite()
    {
        await using var server = new ModbusSimulator();
        await using var runtime = new PlcRuntime();
        var endpoint = Config(server.Port);
        Assert.Equal(PlcState.Offline, runtime.State);
        Assert.Equal(0, server.Connections);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ReadAsync(0, Items));
        var generation = await runtime.ConnectAsync(endpoint);
        Assert.Equal(generation, await runtime.ConnectAsync(endpoint));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ConnectAsync(endpoint with { Id = "other" }));
        var first = await runtime.ReadAsync(generation, Items);
        Assert.Equal("1450", first.Items[0].Value?.ToString());
        Assert.Equal(false, first.Items[1].Value);
        Assert.Empty(server.Writes);
        var result = await runtime.WriteAsync(generation, new("00001", "Bool", ["true"]));
        Assert.True(result.Success, result.Error);
        Assert.Equal(true, (await runtime.ReadAsync(generation, Items)).Items[1].Value);
        Assert.Equal((7, 5, 0, 65280), Assert.Single(server.Writes));
        Assert.Equal(1, server.Connections);
        await runtime.DisconnectAsync();
        await runtime.DisconnectAsync();
        Assert.Equal(PlcState.Offline, runtime.State);
        var next = await runtime.ConnectAsync(endpoint);
        Assert.True(next > generation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.WriteAsync(generation, new("00001", "Bool", ["false"])));
        Assert.Single(server.Writes);
        await runtime.DisposeAsync();
        await runtime.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => runtime.ConnectAsync(endpoint));
    }

    [Fact]
    public async Task StopCancelsQueuedWriteAndRejectsLateReadEvenWhenDriverIgnoresCancellation()
    {
        var adapter = new DelayedDriver();
        await using var runtime = new PlcRuntime(_ => adapter);
        var gen = await runtime.ConnectAsync(Config());
        var read = runtime.ReadAsync(gen, [Items[0]]);
        await adapter.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var write = runtime.WriteAsync(gen, new("00001", "Bool", ["true"]));
        var stop = runtime.DisconnectAsync();
        Assert.Equal(PlcState.Stopping, runtime.State);
        adapter.Release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        await stop;
        Assert.Equal(0, adapter.Writes);
        Assert.Equal(1, adapter.Disconnects);
        Assert.True(runtime.StaleResults > 0);
    }

    [Fact]
    public async Task CancelOpeningRejectsLateConnectAndReleasesOnce()
    {
        var adapter = new DelayedDriver { BlockConnect = true };
        await using var runtime = new PlcRuntime(_ => adapter);
        using var cancel = new CancellationTokenSource();
        var opening = runtime.ConnectAsync(Config(), cancel.Token);
        await adapter.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var duplicate = runtime.ConnectAsync(Config());
        cancel.Cancel();
        adapter.Release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => duplicate);
        await runtime.DisconnectAsync();
        Assert.Equal(1, adapter.Connects);
        Assert.Equal(1, adapter.Disconnects);
        Assert.Equal(PlcState.Offline, runtime.State);
    }

    [Fact]
    public async Task DisposeDuringOpeningWaitsForDriverAndNeverReactivatesSession()
    {
        var adapter = new DelayedDriver { BlockConnect = true };
        var runtime = new PlcRuntime(_ => adapter);
        var opening = runtime.ConnectAsync(Config());
        await adapter.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var closing = runtime.DisposeAsync().AsTask();
        Assert.False(closing.IsCompleted);
        adapter.Release.TrySetResult();
        await closing;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        Assert.Null(runtime.Active);
        Assert.Equal(1, adapter.Disconnects);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => runtime.ConnectAsync(Config()));
    }

    [Fact]
    public async Task NoRetryWhenResponseIsLost()
    {
        await using var server = new ModbusSimulator { DropWriteReply = true };
        await using var runtime = new PlcRuntime();
        var gen = await runtime.ConnectAsync(Config(server.Port));
        var response = await runtime.WriteAsync(gen, new("40002", "UInt16", ["37"]));
        Assert.False(response.Success);
        Assert.Equal((7, 6, 1, 37), Assert.Single(server.Writes));
    }

    [Theory]
    [InlineData("10001", "Bool")]
    [InlineData("DI1", "Bool")]
    [InlineData("30001", "Int32")]
    [InlineData("IR0", "Int16")]
    [InlineData("C0", "Bool")]
    [InlineData("C65537", "Bool")]
    [InlineData("HR105536", "Int32")]
    public async Task RejectsReadOnlyOrOutOfRangeModbusWritesBeforeTransmission(string address, string type)
    {
        await using var server = new ModbusSimulator();
        await using var runtime = new PlcRuntime();
        var gen = await runtime.ConnectAsync(Config(server.Port));
        var response = await runtime.WriteAsync(gen, new(address, type, ["1"]));
        Assert.False(response.Success);
        Assert.Empty(server.Writes);
        Assert.Equal(1450, server.Words[0]);
        Assert.False(server.Coils[0]);
    }

    [Theory]
    [InlineData("C1", "Bool", 5, 0)]
    [InlineData("C65536", "Bool", 5, 65535)]
    [InlineData("HR0", "Int16", 6, 0)]
    [InlineData("HR105535", "Int32", 16, 65534)]
    public async Task ModbusWritableAliasesWithinPduAddressSpace(string address, string type, int fc, int offset)
    {
        await using var server = new ModbusSimulator();
        await using var runtime = new PlcRuntime();
        var gen = await runtime.ConnectAsync(Config(server.Port));
        var result = await runtime.WriteAsync(gen, new(address, type, ["1"]));
        Assert.True(result.Success, result.Error);
        var write = Assert.Single(server.Writes);
        Assert.Equal((fc, offset), (write.Function, write.Address));
    }

    [Theory]
    [InlineData("Int16", "-1", 65535, -1)]
    [InlineData("Int16", "-32768", 32768, -1)]
    [InlineData("UInt16", "65535", 65535, -1)]
    [InlineData("Int32", "1", 0, 1)]
    [InlineData("Int32", "65536", 1, 0)]
    [InlineData("Int32", "-2", 65535, 65534)]
    [InlineData("UInt32", "4294967295", 65535, 65535)]
    [InlineData("Float", "1.5", 16320, 0)]
    [InlineData("Float", "1", 16256, 0)]
    public async Task ModbusWireWordsAndReadbackMatchType(string type, string value, int first, int second)
    {
        await using var server = new ModbusSimulator();
        server.Words[2] = 231;
        await using var runtime = new PlcRuntime();
        var gen = await runtime.ConnectAsync(Config(server.Port));
        var response = await runtime.WriteAsync(gen, new("40002", type, [value]));
        Assert.True(response.Success, response.Error);
        Assert.Equal((7, second == -1 ? 6 : 16, 1, second == -1 ? first : 2), Assert.Single(server.Writes));
        Assert.Equal(first, server.Words[1]);
        Assert.Equal(second == -1 ? 231 : second, server.Words[2]);
        var read = await runtime.ReadAsync(gen, [new("value", "40002", type)]);
        Assert.Equal(value, Convert.ToString(Assert.Single(read.Items).Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task FailureAndPreCancellationDoNotRetainSession()
    {
        var adapter = new DelayedDriver { FailConnect = true };
        await using var runtime = new PlcRuntime(_ => adapter);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.ConnectAsync(Config(), new(true)));
        Assert.Equal(0, adapter.Connects);
        await Assert.ThrowsAsync<PlcDriverException>(() => runtime.ConnectAsync(Config()));
        Assert.Equal(1, adapter.Disconnects);
        Assert.Equal(PlcState.Offline, runtime.State);
        adapter.FailConnect = false;
        await runtime.ConnectAsync(Config());
        Assert.Equal(PlcState.Connected, runtime.State);
    }

    private sealed class DelayedDriver : IPlcAdapter
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BlockConnect { get; init; }
        public bool FailConnect { get; set; }
        public int Writes, Connects, Disconnects;
        public string DriverKey => "fluentmodbus";
        public async Task ConnectAsync(PlcConnectionConfig config, CancellationToken token)
        {
            Connects++;
            if (FailConnect) throw new PlcDriverException("Simulated failure.");
            if (!BlockConnect) return;
            Started.TrySetResult();
            await Release.Task;
        }
        public Task DisconnectAsync(PlcConnectionConfig config, CancellationToken token)
        {
            Disconnects++;
            return Task.CompletedTask;
        }
        public async Task<PackExecutionResult> ReadPackAsync(PlcConnectionConfig config, ReadPack pack, CancellationToken token)
        {
            Started.TrySetResult();
            await Release.Task;
            return new(DateTimeOffset.UtcNow, Words: [13]);
        }
        public Task<PlcWriteResponse> WriteAsync(PlcConnectionConfig config, PlcWriteRequest request, CancellationToken token)
        {
            Writes++;
            return Task.FromResult(new PlcWriteResponse(true, DateTimeOffset.UtcNow));
        }
    }
}
