using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Backend.Drivers;
using Backend.Drivers.Adapters;
using CommLab.Fixtures;
using DBI.CommLab.Models;
using DBI.CommLab.Runtime;

namespace CommLab.Tests;

public sealed class PlcRouteTests
{
    [Theory]
    [InlineData("Mitsubishi FX5U", "T1", "Int16")]
    [InlineData("Mitsubishi FX3U", "C9", "Bool")]
    [InlineData("Delta DVP", "M1536", "Bool")]
    [InlineData("Delta DVP", "M1791", "Bool")]
    [InlineData("Delta DVP", "M1792", "Bool")]
    [InlineData("Delta DVP", "M4095", "Bool")]
    [InlineData("Delta DVP", "D4095", "Int32")]
    [InlineData("Delta DVP", "D4096", "Int16")]
    public void UnsupportedImportedRowsStayVisibleButAreRejectedBeforeIO(string protocol, string address, string type)
    {
        var config = PlcRules.Connection(new() { Protocol = protocol });
        Assert.Null(PlcRules.AddressError(protocol, address, type));
        Assert.False(PlcRules.Writable(protocol, address, type));
        Assert.ThrowsAny<ArgumentException>(() => PlcRules.Resolve(config, address, type));
    }

    [Fact]
    public async Task DeltaWireTargetsCannotCrossRegionBoundaries()
    {
        await using var peer = new ModbusSimulator();
        var config = PlcRules.Connection(new() { Protocol = "Delta DVP", Port = peer.Port, StationId = 7 });
        await using var driver = new PlcRuntime();
        var gen = await driver.ConnectAsync(config);
        foreach (var (address, index) in new[] { ("S999", 999), ("M0", 2048), ("M1023", 3071), ("M1024", 3072), ("M1535", 3583) })
        {
            Assert.True((await driver.WriteAsync(gen, new(address, "Bool", ["1"]))).Success);
            Assert.Equal((7, 15, index, 1), peer.Writes.Last());
        }
        Assert.False((await driver.WriteAsync(gen, new("M1535", "Bool", ["1", "1"]))).Success);
        Assert.False((await driver.WriteAsync(gen, new("M1536", "Bool", ["1"]))).Success);
        Assert.False((await driver.WriteAsync(gen, new("D4095", "Int32", ["1"]))).Success);
        Assert.Equal(5, peer.Writes.Count);
        Assert.False(peer.Coils[3584]);
        peer.Coils[3584] = true;
        var response = await driver.ReadAsync(gen, [new("c", "CS0", "Bool")]);
        Assert.Equal(true, response.Items.Single().Value);
        Assert.True((await driver.WriteAsync(gen, new("D4095", "Int16", ["1"]))).Success);
        Assert.Equal((7, 16, 8191, 1), peer.Writes.Last());
    }

    [Fact]
    public async Task SiemensInvalidRackNeverConnects()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var p = new PlcProfile { Protocol = "Siemens S7-1200", Rack = 8, Slot = 1,
            Port = ((IPEndPoint)listener.LocalEndpoint).Port };
        Assert.ThrowsAny<ArgumentException>(() => PlcRules.Connection(p));
        p.Rack = 0;
        var config = PlcRules.Connection(p);
        await using var runtime = new PlcRuntime();
        await Assert.ThrowsAsync<PlcDriverException>(() =>
            runtime.ConnectAsync(config with { Endpoint = config.Endpoint with { Rack = 8 } }));
        Assert.False(listener.Pending());
    }

    [Theory]
    [InlineData(true, "write-reference")]
    [InlineData(true, "write-function")]
    [InlineData(true, "write-ack")]
    [InlineData(true, "read-reference")]
    [InlineData(true, "read-function")]
    [InlineData(true, "read-short")]
    [InlineData(true, "oversized")]
    [InlineData(true, "oversized-error")]
    [InlineData(true, "wrong-status-structure")]
    [InlineData(true, "read-length")]
    [InlineData(true, "read-type")]
    [InlineData(false, "write-route")]
    [InlineData(false, "write-long")]
    [InlineData(false, "read-route")]
    [InlineData(false, "read-header")]
    [InlineData(false, "read-long")]
    [InlineData(true, "ar-SA")]
    [InlineData(false, "fa-IR")]
    [InlineData(true, "valid")]
    [InlineData(false, "valid")]
    public async Task ValidatedFramesAndSignedValues(bool s7, string mode)
    {
        var signed = mode is "ar-SA" or "fa-IR";
        if (signed) CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(mode);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var row = new Register { Address = s7 ? "DB3.DBW8" : "D12", DataType = "Int16", RwMode = "W" };
        var profile = new PlcProfile
        {
            Protocol = s7 ? "Siemens S7-1500" : "Mitsubishi FX5U", Rack = 7, Slot = 31,
            Port = ((IPEndPoint)listener.LocalEndpoint).Port, WatchTables = [new() { Registers = [row] }]
        };
        var requests = new List<byte[]>();
        async Task Respond()
        {
            using var socket = await listener.AcceptTcpClientAsync(ct);
            var stream = socket.GetStream();
            TcpClient? second = null;
            try
            {
                for (var step = s7 ? -2 : 0; step < 3; step++)
                {
                    byte[] header = new byte[s7 ? 4 : 9];
                    if (await stream.ReadAtLeastAsync(header, header.Length, false, ct) != header.Length)
                    {
                        if (step != -2) return;
                        // The original Sharp7 client used a separate TCP reachability probe.
                        second = await listener.AcceptTcpClientAsync(ct);
                        stream = second.GetStream();
                        await stream.ReadExactlyAsync(header, ct);
                    }
                    int length = s7 ? BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)) - 4 :
                        BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(7));
                    byte[] request = new byte[header.Length + length];
                    header.CopyTo(request, 0);
                    await stream.ReadExactlyAsync(request.AsMemory(header.Length), ct);
                    requests.Add(request);
                    var reply = Convert.FromHexString((s7, step) switch
                    {
                        (true, -2) => "0300001611D00001000100C1020100C20201FFC0010A",
                        (true, -1) => "0300001B02F080320300000000000800000000F0000001000101E0",
                        (true, 1) => "0300001602F0803203000000000002000100000501FF",
                        (true, _) => "0300001B02F0803203000000000002000600000401FF040010" +
                            (step == 0 ? "0102" : signed ? "FFFF" : "1234"),
                        (false, 1) => "D00000FFFF030002000000",
                        _ => "D00000FFFF030004000000" + (step == 0 ? "0201" : signed ? "FFFF" : "3412")
                    });
                    if (s7 && step != -2) request.AsSpan(11, 2).CopyTo(reply.AsSpan(11));
                    if (s7 && step == -1 && mode.StartsWith("oversized"))
                        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(25), 240);
                    if (step == 0 && mode.StartsWith("oversized"))
                    {
                        Array.Resize(ref reply, 248);
                        reply[3] = 248;
                        reply[16] = 227;
                        if (mode == "oversized-error") reply[17] = 0x81;
                    }
                    if (step == 0 && mode == "wrong-status-structure")
                    {
                        reply[17] = 0x81;
                        reply[20] = 2;
                    }
                    var altered = step == 1 && mode.StartsWith("write-") || step == 2 && mode.StartsWith("read-")
                        || step == 0 && (mode.StartsWith("oversized") || mode == "wrong-status-structure");
                    if (altered)
                    {
                        switch (mode)
                        {
                            case "write-reference": case "read-reference": reply[12] ^= 0x1; break;
                            case "write-function": case "read-function": reply[19] ^= 0x1; break;
                            case "write-ack": reply[21] = 5; break;
                            case "read-type": reply[22] = 3; break;
                            case "read-length": reply[24] = 8; break;
                            case "read-short": reply = reply[..^1]; reply[3]--; break;
                            case "read-header": reply[0] = 0x42; break;
                            case "write-route": case "read-route": reply[2]++; break;
                            case "write-long": case "read-long": reply = [.. reply, 0, 0]; reply[7] += 2; break;
                        }
                    }
                    await stream.WriteAsync(reply.AsMemory(0, 2), ct);
                    await stream.WriteAsync(reply.AsMemory(2), ct);
                    if (altered) return;
                }
            }
            finally { second?.Dispose(); }
        }
        var server = Respond();
        await using var monitor = new PlcMonitor();
        await monitor.StartAsync(profile).WaitAsync(ct);
        if (mode.StartsWith("oversized") || mode == "wrong-status-structure")
        {
            await server;
            Assert.Equal(PlcState.Offline, monitor.State);
            Assert.False(monitor.CanWrite(profile, row));
            return;
        }
        Assert.Equal("258", row.Value);
        Assert.Equal("Good", row.Quality);
        var result = await monitor.ConfirmAsync(monitor.Prepare(profile, row, signed ? "-1" : "4660")).WaitAsync(ct);
        await server;
        if (s7) Assert.Equal(0x01ff, BinaryPrimitives.ReadUInt16BigEndian(requests[0].AsSpan(20)));
        Assert.Single(requests, p => s7 ? p[17] == 5 : p[12] == 0x14);
        if (mode == "valid" || signed)
        {
            Assert.Equal(WriteOutcome.ReadBack, result);
            Assert.Equal(signed ? "-1" : "4660", row.Value);
            Assert.Equal(signed ? "FFFF" : s7 ? "1234" : "3412", Convert.ToHexString(requests[^2][^2..]));
        }
        else
        {
            Assert.Equal(mode.StartsWith("write-") ? WriteOutcome.Unknown : WriteOutcome.Acknowledged, result);
            Assert.Equal("258", row.Value);
            Assert.Equal("N/A", row.Quality);
            Assert.Equal(PlcState.Offline, monitor.State);
            Assert.False(monitor.CanWrite(profile, row));
        }
    }
}
