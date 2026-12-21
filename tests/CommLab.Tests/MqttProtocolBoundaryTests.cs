using System.Net;
using System.Net.Sockets;
using System.Text;
using CommLab.Fixtures;
using DBI.CommLab.Mqtt;
using MQTTnet.Protocol;
using MQTTnet.Server;
using static CommLab.Tests.MqttCapacityWireTests;
using static CommLab.Tests.MqttProtocolWireTests;
using static CommLab.Tests.MqttProtocolTests;

namespace CommLab.Tests;

public sealed class MqttProtocolBoundaryTests
{
    private static async Task CheckWire(string ack, Func<MqttSession, NetworkStream, CancellationToken, Task> test)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var session = new MqttSession(new() { Port = ((IPEndPoint)listener.LocalEndpoint).Port, Reconnect = true });
        var connecting = session.ConnectAsync(ct);
        using var client = await listener.AcceptTcpClientAsync(ct);
        var stream = client.GetStream();
        await Packet(stream, 0x10, ct);
        await stream.WriteAsync(Convert.FromHexString(ack), ct);
        var result = await connecting;
        Assert.True(result.Success, result.Message);
        await test(session, stream, ct);
    }

    [Theory]
    [InlineData("lab/+/speed", "lab//speed")]
    [InlineData("+/+", "/")]
    [InlineData("lab/#", "lab")]
    [InlineData("$SYS/#", "$SYS/broker")]
    [InlineData("Đèn//A", "Đèn//A")]
    public Task ExactFilterBytesLowerGrantAndUnsubAck(string filter, string topic) =>
        CheckWire("2003000000", async (session, stream, token) =>
        {
            var subscribing = session.SubscribeAsync(new(filter, 2), token);
            var sub = await Packet(stream, 0x82, token);
            Assert.Equal(Encoding.UTF8.GetBytes(filter), sub[5..^1]);
            Assert.Equal(2, sub[^1]);
            await stream.WriteAsync(new byte[] { 0x90, 4, sub[0], sub[1], 0, 1 }, token);
            Assert.Equal(1, (await subscribing).Granted);
            var entry = Assert.Single(session.Active);
            Assert.Equal((filter, 2, 1), (entry.Filter, entry.Requested, entry.Granted));
            byte[] bytes = Encoding.UTF8.GetBytes(topic);
            byte[] packet = [0x31, (byte)(bytes.Length + 4), 0, (byte)bytes.Length, .. bytes, 0, 0xfe];
            await stream.WriteAsync(packet, token);
            await Wait(() => session.Inbox.Stats.Received > 0, token);
            var item = Assert.Single(session.Inbox.Read(default).Items);
            Assert.Equal(topic, item.Topic);
            Assert.True(item.Retain);
            Assert.Equal(0xfe, item.Payload.Span[0]);
            foreach (byte code in new byte[] { 0x87, 0x11 })
            {
                var unsubscribe = session.UnsubscribeAsync(filter, token);
                var remove = await Packet(stream, 0xa2, token);
                Assert.Equal(sub[5..^1], remove[5..]);
                await stream.WriteAsync(new byte[] { 0xb0, 4, remove[0], remove[1], 0, code }, token);
                var result = await unsubscribe;
                Assert.Equal(code == 0x11 ? MqttCode.Unsubscribed : MqttCode.SubscriptionDenied, result.Code);
                Assert.Equal(code == 0x11, session.Active.Count == 0);
            }
        });

    [Theory]
    [InlineData("30040001FF00")]
    [InlineData("300400010000")]
    [InlineData("300400012300")]
    [InlineData("300400012B00")]
    [InlineData("380400016100")]
    public Task BadPublishDoesNotBecomeAnotherTopic(string hex) =>
        CheckWire("2003000000", async (session, stream, token) =>
        {
            await stream.WriteAsync(Convert.FromHexString(hex), token);
            await Wait(() => session.Status.State == MqttState.Faulted, token);
            Assert.Equal(MqttCode.ProtocolError, session.Status.Last.Code);
            Assert.Equal(0, session.Inbox.Stats.Received);
            Assert.True(session.Status.WireGaps >= 1);
            Assert.Equal(1, session.Status.Attempts);
        });

    [Fact]
    public Task BrokerLimitsEnforcedOnEncodedSizeAndOptions() =>
        CheckWire("200C000009270000001024002500", async (session, stream, ct) =>
        {
            var gen = session.Status.Generation;
            Assert.Equal(MqttCode.PublishDenied, (await session.PublishAsync(gen, "a", new byte[1], 1, false, ct)).Code);
            Assert.Equal(MqttCode.PublishDenied, (await session.PublishAsync(gen, "a", new byte[1], 0, true, ct)).Code);
            var fail = await session.PublishAsync(gen, "a", new byte[11], 0, false, ct);
            Assert.Equal(MqttCode.PacketTooLarge, fail.Code);
            foreach (int n in new[] { 9, 10 })
            {
                var small = await session.PublishAsync(gen, "a", new byte[n], 0, false, ct);
                Assert.Equal(MqttCode.Sent, small.Code);
                Assert.Equal(n + 4, (await Packet(stream, 0x30, ct)).Length);
            }
            Assert.False(stream.DataAvailable);
        });

    [Fact]
    public Task PublishTimeoutIsUncertainAndNeverAutomaticallyRetried() =>
        CheckWire("2003000000", async (session, stream, token) =>
        {
            var publish = session.PublishAsync(session.Status.Generation, "r", new byte[20], 1, true, token);
            await Packet(stream, 0x33, token);
            var result = await publish;
            Assert.Equal(MqttCode.Uncertain, result.Code);
            Assert.Equal(0, session.Status.Sent);
            await Wait(() => session.Status.State == MqttState.Reconnecting, token);
            await session.DisconnectAsync();
            Assert.Equal(1, session.Status.Attempts);
        });

    [Fact]
    public async Task RequestedStopWinsBlockedAuth()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var broker = await MqttBroker.StartAsync();
        broker.LoginHook = async args =>
        {
            entered.TrySetResult();
            await Task.Delay(150, deadline.Token);
        };
        await using var session = new MqttSession(Profile(broker, retry: true));
        var connecting = session.ConnectAsync(cancel.Token);
        await entered.Task.WaitAsync(deadline.Token);
        cancel.Cancel();
        Assert.Equal(MqttCode.Cancelled, (await connecting).Code);
        Assert.Equal(MqttState.Disconnected, session.Status.State);
        Assert.Single(broker.Connections);
    }

    [Fact]
    public async Task DisconnectNotAuthorizedStopsRetries()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await using var broker = await MqttBroker.StartAsync();
        var profile = Profile(broker, retry: true);
        await using var session = new MqttSession(profile);
        Assert.True((await session.ConnectAsync(ct)).Success);
        await broker.Server.DisconnectClientAsync(profile.ClientId, new MqttServerClientDisconnectOptionsBuilder()
            .WithReasonCode(MqttDisconnectReasonCode.NotAuthorized).Build());
        await Wait(() => session.Status.State != MqttState.Connected, ct);
        Assert.Equal(MqttState.Faulted, session.Status.State);
        Assert.Equal(MqttCode.Authentication, session.Status.Last.Code);
        Assert.Single(broker.Connections);
    }
}
