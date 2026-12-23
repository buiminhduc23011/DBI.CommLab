using System.Net;
using System.Net.Sockets;
using DBI.CommLab.Mqtt;
using static CommLab.Tests.MqttProtocolWireTests;

namespace CommLab.Tests;

public sealed class MqttCapacityWireTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackpressureWaitsForCallbackOrCancellation(bool bytes)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var budget = new IncomingBudget();
        int count = bytes ? 2 : MqttLimits.BatchCount;
        int size = bytes ? MqttLimits.PacketBytes : 7;
        for (int i = 0; i < count; i++) await budget.AdmitAsync(size, limit.Token);
        Assert.Equal(count, budget.Snapshot.Count);
        Assert.Equal(count * size, budget.Snapshot.Bytes);
        var wait = budget.AdmitAsync(1, limit.Token);
        Assert.False(wait.IsCompleted);
        budget.Release();
        await wait;
        Assert.Equal((count - 1) * size + 1, budget.Snapshot.Bytes);
        Assert.Equal(count, budget.Snapshot.PeakCount);
        Assert.Equal(count * size, budget.Snapshot.PeakBytes);
        using var cancel = new CancellationTokenSource();
        var denied = budget.AdmitAsync(size, cancel.Token);
        Assert.False(denied.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => denied);
        while (budget.Snapshot.Count != 0) budget.Release();
        Assert.Equal(0, budget.Snapshot.Bytes);
    }

    internal static async Task<byte[]> Packet(NetworkStream stream, byte expected, CancellationToken ct)
    {
        var buffer = new byte[1];
        await stream.ReadExactlyAsync(buffer, ct);
        Assert.Equal(expected, buffer[0]);
        int length = 0, shift = 0;
        do
        {
            await stream.ReadExactlyAsync(buffer, ct);
            length += (buffer[0] & 127) << shift;
            shift += 7;
            Assert.InRange(shift, 7, 28);
        } while ((buffer[0] & 128) != 0);
        Assert.InRange(length, 0, MqttLimits.PacketBytes);
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, ct);
        return payload;
    }

    [Theory]
    [InlineData("3.1.1", -1)]
    [InlineData("3.1.1", 0)]
    [InlineData("3.1.1", 1)]
    [InlineData("5.0", 0)]
    [InlineData("5.0", 1)]
    public async Task WirePacketBoundIsEnforcedBeforePayloadAllocation(string version, int delta)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = limit.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        await using var session = new MqttSession(new BrokerProfile
        {
            Port = ((IPEndPoint)server.LocalEndpoint).Port, Version = version, Reconnect = true
        });
        var connecting = session.ConnectAsync(ct);
        using var peer = await server.AcceptTcpClientAsync(ct);
        var stream = peer.GetStream();
        await Packet(stream, 0x10, ct);
        bool v5 = version == "5.0";
        await stream.WriteAsync(Convert.FromHexString(v5 ? "2003000000" : "20020000"), ct);
        Assert.True((await connecting).Success);
        var subscribing = session.SubscribeAsync(new("a", 0), ct);
        var sub = await Packet(stream, 0x82, ct);
        byte[] ack = v5 ? [0x90, 4, sub[0], sub[1], 0, 0] : [0x90, 3, sub[0], sub[1], 0];
        await stream.WriteAsync(ack, ct);
        Assert.True((await subscribing).Success);
        int body = MqttLimits.PacketBytes + delta - 4;
        foreach (var octet in new[] { 0x30, body & 127 | 128, (body >> 7) & 127 | 128, body >> 14 })
        {
            await stream.WriteAsync(new byte[] { (byte)octet }, ct);
            await Task.Delay(5, ct);
        }
        if (delta > 0)
        {
            // No body is sent. The fixed header alone is enough to reject this packet.
            await Wait(() => session.Status.State == MqttState.Faulted, ct);
            Assert.Equal(MqttCode.PacketTooLarge, session.Status.Last.Code);
            Assert.True(session.Status.WireGaps > 0);
            Assert.Equal(0, session.Inbox.Stats.Received);
            Assert.Equal(1, session.Status.Attempts);
        }
        else
        {
            var data = new byte[body];
            data[1] = 1;
            data[2] = (byte)'a';
            await stream.WriteAsync(data, ct);
            await Wait(() => session.Inbox.Stats.Received == 1, ct);
            var item = Assert.Single(session.Inbox.Read(default).Items);
            Assert.False(item.Complete);
            Assert.Equal(body - (v5 ? 4 : 3), item.Length);
            Assert.Equal(1, session.Inbox.Stats.Oversize);
            Assert.Equal(MqttState.Connected, session.Status.State);
            Assert.Equal(MqttLimits.PacketBytes + delta, session.Incoming.PeakBytes);
        }
    }

    [Fact]
    public async Task DeniedPubRecEndsExchangeWithoutPubRel()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = limit.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        await using var session = new MqttSession(new BrokerProfile { Port = ((IPEndPoint)server.LocalEndpoint).Port });
        var connecting = session.ConnectAsync(ct);
        using var peer = await server.AcceptTcpClientAsync(ct);
        var stream = peer.GetStream();
        await Packet(stream, 0x10, ct);
        await stream.WriteAsync(Convert.FromHexString("2003000000"), ct);
        Assert.True((await connecting).Success);
        long gen = session.Status.Generation;
        var send = session.PublishAsync(gen, "p", new byte[] { 1 }, 2, false, ct);
        var pub = await Packet(stream, 0x34, ct);
        await stream.WriteAsync(new byte[] { 0x50, 4, pub[3], pub[4], 0x87, 0 }, ct);
        var denied = await send.WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.Equal(MqttCode.PublishDenied, denied.Code);
        Assert.Contains("NotAuthorized", denied.Message);
        var again = session.PublishAsync(gen, "p", new byte[] { 2 }, 1, false, ct);
        var next = await Packet(stream, 0x32, ct);
        await stream.WriteAsync(new byte[] { 0x40, 4, next[3], next[4], 0x10, 0 }, ct);
        Assert.Equal(MqttCode.NoSubscribers, (await again).Code);
        Assert.Equal(1, session.Status.Sent);
    }
}
