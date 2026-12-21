using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Backend.Drivers;
using Backend.Drivers.Adapters;
using Backend.Drivers.Parsing;
using CommLab.Fixtures;
using DBI.CommLab.Models;
using DBI.CommLab.Runtime;

namespace CommLab.Tests;

public sealed class PlcVendorTests
{
    private static PlcConnectionConfig Local(string protocol, int port) =>
        PlcRules.Connection(new() { Host = "127.0.0.1", Port = port, Protocol = protocol, StationId = 7 });

    [Fact]
    public void SiemensClientUsesConfiguredPort()
    {
        var port = 45057;
        var client = SiemensS7Adapter.CreateClient(Local("Siemens S7-1200", port));
        Assert.Equal(port, client.PLCPort);
    }

    [Theory]
    [InlineData("Siemens S7-1200", "DB9.DBX2.7", "Bool", "1", "01", 23, "80")]
    [InlineData("Siemens S7-1500", "DB9.DBD6", "Float", "1.5", "3FC00000", 48, "3FC00000")]
    public async Task SiemensWireIncludesBitOffsetAndTypedBytes(string protocol, string address, string type, string value,
        string payload, int bitAddress, string readback)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("vi-VN");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        async Task<(byte[] Connect, byte[] Write, byte[] Read)> Server()
        {
            // Sharp7 opens a separate TCP reachability probe before ISO negotiation.
            using (var probe = await listener.AcceptTcpClientAsync(token))
                Assert.Equal(0, await probe.GetStream().ReadAsync(new byte[1], token));
            using var socket = await listener.AcceptTcpClientAsync(token);
            var stream = socket.GetStream();
            async Task<byte[]> Exchange(string answer)
            {
                byte[] header = new byte[4];
                await stream.ReadExactlyAsync(header, token);
                int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
                var packet = new byte[length];
                header.CopyTo(packet, 0);
                await stream.ReadExactlyAsync(packet.AsMemory(4), token);
                var response = Convert.FromHexString(answer);
                BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2), (ushort)response.Length);
                if (response[5] == 0xf0) packet.AsSpan(11, 2).CopyTo(response.AsSpan(11));
                await stream.WriteAsync(response, token);
                return packet;
            }
            var connect = await Exchange("0300001611D00001000100C1020100C2020102C0010A");
            await Exchange("0300001B02F080320300000000000800000000F0000001000101E0");
            var write = await Exchange("0300001602F0803203000000000002000100000501FF");
            var bytes = readback.Length / 2;
            var read = await Exchange("0300000002F0803203000000000002" + (4 + bytes).ToString("X4") +
                "00000401FF04" + (8 * bytes).ToString("X4") + readback);
            return (connect, write, read);
        }
        var server = Server();
        await using var runtime = new PlcRuntime();
        var opening = runtime.ConnectAsync(Local(protocol, ((IPEndPoint)listener.LocalEndpoint).Port), token);
        if (await Task.WhenAny(opening, server) == server) await server;
        var generation = await opening;
        var ack = await runtime.WriteAsync(generation, new(address, type, [value]), token);
        Assert.True(ack.Success, ack.Error);
        var result = await runtime.ReadAsync(generation, [new("s", address, type)], token);
        var packet = await server;
        Assert.Equal(1, packet.Connect[21]);
        Assert.Equal(5, packet.Write[17]);
        Assert.Equal(9, BinaryPrimitives.ReadUInt16BigEndian(packet.Write.AsSpan(25)));
        Assert.Equal(0x84, packet.Write[27]);
        Assert.Equal(bitAddress, (packet.Write[28] << 16) + (packet.Write[29] << 8) + packet.Write[30]);
        Assert.Equal(payload, Convert.ToHexString(packet.Write[35..]));
        Assert.Equal(4, packet.Read[17]);
        Assert.Equal(bitAddress & ~7, packet.Read[30]);
        Assert.Equal(type == "Bool" ? "True" : value,
            Convert.ToString(Assert.Single(result.Items).Value, CultureInfo.InvariantCulture));
        var lost = await runtime.ReadAsync(generation, [new("s", address, type)], token);
        Assert.True(lost.Stats.TransportFailed, lost.Items[0].Error);
    }

    [Theory]
    [InlineData("Delta DVP", "D2", "Int32", "65538", 4098, 2, 1)]
    [InlineData("Delta DVP", "D4", "UInt32", "4294967294", 4100, 65534, 65535)]
    [InlineData("Delta AS", "D7", "UInt16", "65535", 7, 65535, -1)]
    [InlineData("Delta AS", "D1", "Float", "1.5", 1, 0, 16320)]
    public async Task DeltaWireTypeOrderAndUnit(string protocol, string address, string type, string value, int offset, int low, int high)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("vi-VN");
        await using var peer = new ModbusSimulator();
        await using var runtime = new PlcRuntime();
        var generation = await runtime.ConnectAsync(Local(protocol, peer.Port));
        var result = await runtime.WriteAsync(generation, new(address, type, [value]));
        Assert.True(result.Success, result.Error);
        Assert.Equal((7, 16, offset, high == -1 ? 1 : 2), Assert.Single(peer.Writes));
        Assert.Equal(low, peer.Words[offset]);
        Assert.Equal(high == -1 ? 0 : high, peer.Words[offset + 1]);
        var read = await runtime.ReadAsync(generation, [new("tag", address, type)]);
        Assert.Equal(value, Convert.ToString(Assert.Single(read.Items).Value, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("Delta DVP", "X10", 8)]
    [InlineData("Delta AS", "X10", 10)]
    [InlineData("Delta DVP", "Y377", 255)]
    [InlineData("Delta AS", "Y1023", 1023)]
    [InlineData("Mitsubishi FX5U", "X10", 16)]
    public void IoAddressRadixAgreesWithModel(string protocol, string address, int index)
    {
        var parsed = PlcRules.Resolve(Local(protocol, 5007), address, "Bool");
        Assert.Equal(index, parsed.StartUnit);
    }

    [Theory]
    [InlineData("Delta DVP", "X18", "Bool")]
    [InlineData("Delta DVP", "D4999", "Int32")]
    [InlineData("Delta AS", "D29999", "Float")]
    [InlineData("Siemens S7-1200", "DB1.DBW0", "Float")]
    [InlineData("Siemens S7-1500", "MB1", "Int16")]
    [InlineData("Siemens S7-1500", "DB65536.DBW0", "Int16")]
    [InlineData("Mitsubishi FX3U", "D16777215", "Int32")]
    public void NoWrappingOrWrongWidth(string protocol, string address, string type) =>
        Assert.ThrowsAny<ArgumentException>(() => PlcRules.Resolve(Local(protocol, 5007), address, type));

    [Fact]
    public void BulkHandlesDeltaRadix()
    {
        Assert.Equal(["X7", "X10", "X11"], PlcRules.Addresses("Delta DVP", "X7", "Bool", 3));
        Assert.Equal(["X9", "X10", "X11"], PlcRules.Addresses("Delta AS", "X9", "Bool", 3));
    }

    [Fact]
    public async Task MitsubishiNondefaultRouteRejectedBeforeConnect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var config = Local("Mitsubishi FX3U", ((IPEndPoint)listener.LocalEndpoint).Port);
        await using var runtime = new PlcRuntime();
        var exception = await Assert.ThrowsAsync<PlcDriverException>(() =>
            runtime.ConnectAsync(config with { Endpoint = config.Endpoint with { NetworkNo = 2, StationNo = 7 } }));
        Assert.Contains("route", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(listener.Pending());
    }

    [Theory]
    [InlineData("Mitsubishi FX5U", "W1F", 31, 0xb4, "UInt32", "65538", "02000100")]
    [InlineData("Mitsubishi FX3U", "D18", 18, 0xa8, "Float", "1.5", "0000C03F")]
    public async Task McBinary3EWireAndReadback(string protocol, string address, int index, byte area,
        string type, string value, string payload)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("vi-VN");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        async Task<List<byte[]>> Server()
        {
            var messages = new List<byte[]>();
            using var socket = await listener.AcceptTcpClientAsync(token);
            var stream = socket.GetStream();
            foreach (bool writing in new[] { true, false })
            {
                byte[] header = new byte[9];
                await stream.ReadExactlyAsync(header, token);
                byte[] body = new byte[BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(7))];
                await stream.ReadExactlyAsync(body, token);
                messages.Add([.. header, .. body]);
                var response = Convert.FromHexString("D00000FFFF0300" + (writing ? "02000000" : "06000000" + payload));
                await stream.WriteAsync(response, token);
            }
            return messages;
        }
        var server = Server();
        await using var runtime = new PlcRuntime();
        var generation = await runtime.ConnectAsync(Local(protocol, ((IPEndPoint)listener.LocalEndpoint).Port), token);
        var result = await runtime.WriteAsync(generation, new(address, type, [value]), token);
        Assert.True(result.Success, result.Error);
        var read = await runtime.ReadAsync(generation, [new("tag", address, type)], token);
        var messages = await server;
        Assert.Equal(2, messages.Count);
        foreach (var packet in messages)
        {
            Assert.Equal("500000FFFF0300", Convert.ToHexString(packet[..7]));
            Assert.Equal(index, packet[15] | packet[16] << 8 | packet[17] << 16);
            Assert.Equal(area, packet[18]);
            Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(19)));
        }
        Assert.Equal("0114", Convert.ToHexString(messages[0][11..13]));
        Assert.Equal("0104", Convert.ToHexString(messages[1][11..13]));
        Assert.Equal(payload, Convert.ToHexString(messages[0][21..]));
        Assert.Equal(value, Convert.ToString(Assert.Single(read.Items).Value, CultureInfo.InvariantCulture));
        var lost = await runtime.ReadAsync(generation, [new("tag", address, type)], token);
        Assert.True(lost.Stats.TransportFailed, lost.Items[0].Error);
    }
}
