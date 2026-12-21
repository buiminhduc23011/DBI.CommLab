using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Backend.Drivers;
using DBI.CommLab.Runtime;

namespace CommLab.Tests;

public sealed class PlcBatchTests
{
    private static async Task<byte[]> Receive(NetworkStream stream, bool s7, CancellationToken token)
    {
        var header = new byte[s7 ? 4 : 9];
        await stream.ReadExactlyAsync(header, token);
        int length = s7 ? BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)) :
            9 + BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(7));
        var packet = new byte[length];
        header.CopyTo(packet, 0);
        await stream.ReadExactlyAsync(packet.AsMemory(header.Length), token);
        return packet;
    }

    [Theory]
    [InlineData("B", 0xa0, 16)]
    [InlineData("L", 0x92, 10)]
    [InlineData("F", 0x93, 10)]
    [InlineData("V", 0x94, 10)]
    public async Task MitsubishiLegacyWordGroupsDoNotMergeAdjacentBitAddresses(string prefix, byte code, int offset)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        var config = PlcRules.Connection(new() { Protocol = "Mitsubishi FX5U", Port = ((IPEndPoint)listener.LocalEndpoint).Port });
        var address = prefix + "10";
        Assert.Null(PlcRules.AddressError(config.Protocol, address, "Int16"));
        Assert.Null(PlcRules.AddressError(config.Protocol, address, "Bool"));
        Assert.False(PlcRules.Writable(config.Protocol, address, "Int16"));
        Assert.True(PlcRules.Writable(config.Protocol, address, "Bool"));
        Assert.False(PlcRules.Resolve(config, address, "Int16").IsBit);
        Assert.True(PlcRules.Resolve(config, address, "Bool").IsBit);
        Assert.Equal(prefix + (prefix == "B" ? "20" : "26"), PlcRules.Addresses(config.Protocol, address, "Int16", 2)[1]);
        using var runtimeLease = limit.Token.Register(listener.Stop);
        await using var runtime = new PlcRuntime();
        var gen = await runtime.ConnectAsync(config, ct);
        using var client = await listener.AcceptTcpClientAsync(ct);
        var stream = client.GetStream();
        var read = runtime.ReadAsync(gen, [new("x", address, "Int16"), new("y", prefix + "11", "Int16")], ct);
        for (int i = 0; i < 2; i++)
        {
            var packet = await Receive(stream, false, ct);
            Assert.Equal("01040000", Convert.ToHexString(packet[11..15]));
            Assert.Equal(code, packet[18]);
            Assert.Equal(offset + i, packet[15]);
            Assert.Equal(1, packet[19]);
            await stream.WriteAsync(Convert.FromHexString(i == 0 ? "D00000FFFF0300040000003412" : "D00000FFFF0300040000001A09"), ct);
        }
        var results = await read;
        Assert.Equal(2, results.Stats.DriverRequestCount);
        Assert.Equal("4660", results.Items[0].Value?.ToString());
        Assert.Equal("2330", results.Items[1].Value?.ToString());
        var bits = runtime.ReadAsync(gen, [new("b", address, "Bool")], ct);
        var bitRequest = await Receive(stream, false, ct);
        Assert.Equal("01040100", Convert.ToHexString(bitRequest[11..15]));
        await stream.WriteAsync(Convert.FromHexString("D00000FFFF03000300000010"), ct);
        Assert.Equal(true, (await bits).Items.Single().Value);
        Assert.False((await runtime.WriteAsync(gen, new(address, "Int16", ["1"]), ct)).Success);
        Assert.False(stream.DataAvailable);
    }

    [Theory]
    [InlineData("B", 100, 1)]
    [InlineData("L", 257, 1)]
    [InlineData("F", 129, 2)]
    [InlineData("V", 128, 2)]
    public async Task ContiguousMcBitDeviceWordsUseTheBitStride(string prefix, int count, int words)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        var config = PlcRules.Connection(new() { Protocol = "Mitsubishi FX5U", Port = ((IPEndPoint)listener.LocalEndpoint).Port });
        var type = words == 1 ? "Int16" : "UInt32";
        var addresses = new List<string>();
        for (int offset = 0; offset < count; offset += 100)
        {
            var startAddress = (3 + 16 * words * offset).ToString(prefix == "B" ? "X" : "D");
            addresses.AddRange(PlcRules.Addresses(config.Protocol, prefix + startAddress, type, Math.Min(count - offset, 100)));
        }
        var requests = addresses.Select((a, i) => new ReadItemRequest(i.ToString(), a, type)).Reverse().ToArray();
        await using var runtime = new PlcRuntime();
        var gen = await runtime.ConnectAsync(config, ct);
        using var client = await listener.AcceptTcpClientAsync(ct);
        var stream = client.GetStream();
        var read = runtime.ReadAsync(gen, requests, ct);
        for (int start = 0; start < count * words; start += 256)
        {
            int size = Math.Min(256, count * words - start);
            var packet = await Receive(stream, false, ct);
            Assert.Equal("01040000", Convert.ToHexString(packet[11..15]));
            Assert.Equal(3 + 16 * start, BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(15)) & 0xFFFFFF);
            Assert.Equal(size, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(19)));
            var answer = new byte[11 + 2 * size];
            Convert.FromHexString("D00000FFFF0300").CopyTo(answer, 0);
            BinaryPrimitives.WriteUInt16LittleEndian(answer.AsSpan(7), (ushort)(2 + 2 * size));
            for (int j = 0; j < size; j++)
                BinaryPrimitives.WriteUInt16LittleEndian(answer.AsSpan(11 + 2 * j), (ushort)(start + j + 1));
            await stream.WriteAsync(answer, ct);
        }
        var batch = await read;
        Assert.Equal((count * words + 255) / 256, batch.Stats.DriverRequestCount);
        Assert.Equal(count, batch.Items.Count);
        for (int i = 0; i < count; i++)
        {
            int low = i * words + 1;
            int expected = words == 1 ? low : low | (low + 1) << 16;
            Assert.Equal(expected.ToString(), batch.Items[count - i - 1].Value?.ToString());
        }
        Assert.False(stream.DataAvailable);
    }

    [Theory]
    [InlineData(true, false, 480, 101, true)]
    [InlineData(true, false, 480, 226, true)]
    [InlineData(true, false, 480, 227, false)]
    [InlineData(true, false, 240, 106, true)]
    [InlineData(true, false, 240, 107, false)]
    [InlineData(false, false, 0, 257, true)]
    [InlineData(false, false, 0, 960, true)]
    [InlineData(false, false, 0, 961, false)]
    [InlineData(false, true, 0, 7168, true)]
    [InlineData(false, true, 0, 7169, false)]
    public async Task ExplicitWriteFitsOneRequestOrSendsNothing(bool s7, bool bit, int pdu, int count, bool allowed)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        var config = PlcRules.Connection(new() { Protocol = s7 ? "Siemens S7-1200" : "Mitsubishi FX5U",
            Port = ((IPEndPoint)listener.LocalEndpoint).Port });
        await using var runtime = new PlcRuntime();
        var connecting = runtime.ConnectAsync(config, ct);
        using var client = await listener.AcceptTcpClientAsync(ct);
        var stream = client.GetStream();
        if (s7)
        {
            await Receive(stream, true, ct);
            await stream.WriteAsync(Convert.FromHexString("0300001611D00001000100C1020100C2020101C0010A"), ct);
            var request = await Receive(stream, true, ct);
            var answer = Convert.FromHexString("0300001B02F080320300000000000800000000F0000001000101E0");
            request.AsSpan(11, 2).CopyTo(answer.AsSpan(11));
            BinaryPrimitives.WriteUInt16BigEndian(answer.AsSpan(25), (ushort)pdu);
            await stream.WriteAsync(answer, ct);
        }
        var gen = await connecting;
        var writing = runtime.WriteAsync(gen, new(s7 ? "DB7.DBW10" : bit ? "M0" : "D10", bit ? "Bool" : "Int16",
            Enumerable.Repeat("1", count).ToArray()), ct);
        if (allowed)
        {
            var frame = Receive(stream, s7, ct);
            if (await Task.WhenAny(writing, frame) == writing) Assert.True((await writing).Success, (await writing).Error);
            var packet = await frame;
            Assert.Equal((s7 ? 35 : 21) + (bit ? (count + 1) / 2 : count * 2), packet.Length);
            if (s7)
            {
                Assert.Equal(count * 2, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(23)));
                var receipt = Convert.FromHexString("0300001602F0803203000000000002000100000501FF");
                packet.AsSpan(11, 2).CopyTo(receipt.AsSpan(11));
                await stream.WriteAsync(receipt, ct);
            }
            else
            {
                Assert.Equal(count, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(19)));
                Assert.Equal(bit ? 0x11 : 0, packet[^1]);
                await stream.WriteAsync(Convert.FromHexString("D00000FFFF030002000000"), ct);
            }
        }
        Assert.Equal(allowed, (await writing).Success);
        Assert.False(stream.DataAvailable);
    }
}
