using System.Diagnostics;
using CommLab.Fixtures;
using DBI.CommLab.Mqtt;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using MQTTnet.Server;
using static CommLab.Tests.MqttProtocolTests;
using static CommLab.Tests.MqttProtocolWireTests;

namespace CommLab.Tests;

public sealed class MqttLifecycleTests
{
    [Fact]
    public async Task NoAutomaticRetryIfAuthorizationIsRevokedDuringResubscribe()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        await using var broker = await MqttBroker.StartAsync();
        var profile = Profile(broker, retry: true);
        await using var session = new MqttSession(profile);
        Assert.True((await session.ConnectAsync(ct)).Success);
        Assert.True((await session.SubscribeAsync(new("lab", 1), ct)).Success);
        var gotSubscribe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        broker.SubscribeHook = async _ =>
        {
            gotSubscribe.TrySetResult();
            await Task.Delay(450, ct);
        };
        await broker.Server.DisconnectClientAsync(profile.ClientId, new MqttServerClientDisconnectOptionsBuilder()
            .WithReasonCode(MqttDisconnectReasonCode.ServerShuttingDown).Build());
        await gotSubscribe.Task.WaitAsync(ct);
        await broker.Server.DisconnectClientAsync(profile.ClientId, new MqttServerClientDisconnectOptionsBuilder()
            .WithReasonCode(MqttDisconnectReasonCode.NotAuthorized).Build());
        await Wait(() => session.Status.State == MqttState.Faulted || broker.Connections.Count > 2, ct);
        Assert.Equal(MqttState.Faulted, session.Status.State);
        Assert.Equal(MqttCode.Authentication, session.Status.Last.Code);
        Assert.Empty(session.Active);
        Assert.Equal(2, broker.Connections.Count);
    }

    [Fact]
    public void BackoffMatchesDocumentedRange()
    {
        var values = new[] { -1, 0, 1, 2, 3, 4, 5, 100 };
        Assert.Equal(new[] { 500, 500, 1000, 2000, 4000, 8000, 8000, 8000 },
            values.Select(x => (int)MqttLimits.Backoff(x).TotalMilliseconds));
    }

    [Fact]
    public async Task IndependentBrokersSameTopicAndIdempotentStartAndRemoval()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = limit.Token;
        await using var first = await MqttBroker.StartAsync();
        await using var second = await MqttBroker.StartAsync();
        await using var sessions = new MqttSessions();
        var profile = Profile(first);
        var a = sessions.Get(profile);
        var b = sessions.Get(Profile(second, id: "B"));
        Assert.Same(a, sessions.Get(profile with { Filters = [new("never", 2)] }));
        Assert.Throws<InvalidOperationException>(() => sessions.Get(profile with { ClientId = "different" }));
        Assert.Throws<InvalidOperationException>(() => sessions.Get(profile with { Id = "duplicateClientId" }));
        Assert.Empty(first.Connections);
        Assert.Empty(second.Connections);
        var outcomes = await Task.WhenAll(a.ConnectAsync(ct), b.ConnectAsync(ct), a.ConnectAsync(ct));
        Assert.True(outcomes[0].Success && outcomes[1].Success);
        Assert.False(outcomes[2].Success);
        Assert.Empty(first.Subscriptions);
        Assert.Empty(second.Subscriptions);
        Assert.True((await a.SubscribeAsync(new("lab", 1), ct)).Success);
        Assert.True((await b.SubscribeAsync(new("lab", 1), ct)).Success);
        using var sim1 = await first.Peer("source", MqttProtocolVersion.V500, ct);
        using var sim2 = await second.Peer("source", MqttProtocolVersion.V500, ct);
        await Task.WhenAll(MqttBroker.Send(sim1, "lab", [1], 1, false, ct),
            MqttBroker.Send(sim2, "lab", [2], 1, false, ct));
        await Wait(() => a.Inbox.Stats.Received == 1 && b.Inbox.Stats.Received == 1, ct);
        Assert.Equal(1, Assert.Single(a.Inbox.Read(default).Items).Payload.Span[0]);
        var read = b.Inbox.Read(a.Inbox.Tail);
        Assert.True(read.Reset);
        Assert.Equal(2, Assert.Single(read.Items).Payload.Span[0]);
        Assert.Equal(2, first.Connections.Count);
        await sessions.RemoveAsync(profile.Id);
        await sessions.RemoveAsync(profile.Id);
        Assert.Equal(MqttCode.Disposed, (await a.ConnectAsync(ct)).Code);
        Assert.Equal(MqttState.Disconnected, a.Status.State);
        Assert.Equal(MqttState.Connected, b.Status.State);
        await MqttBroker.Send(sim2, "lab", [2], 1, false, ct);
        await Wait(() => b.Inbox.Stats.Received == 2, ct);
        Assert.Equal(2, b.Inbox.Read(default).Items.Count);
        var replacement = sessions.Get(profile);
        Assert.NotEqual(a.Inbox.Tail.Session, replacement.Inbox.Tail.Session);
        await sessions.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => sessions.Get(profile));
        Assert.Equal(MqttState.Disconnected, b.Status.State);
    }

    [Fact]
    public async Task CleanReconnectRestoresOnlyGrantedFiltersAndNeverPublishesAgain()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = limit.Token;
        await using var broker = await MqttBroker.StartAsync();
        var profile = Profile(broker, retry: true);
        await using var session = new MqttSession(profile);
        Assert.True((await session.ConnectAsync(ct)).Success);
        var gen = session.Status.Generation;
        var original = session.Inbox.Tail;
        foreach (var filter in new[] { "allowed", "lost", "removed" })
            Assert.True((await session.SubscribeAsync(new(filter, 1), ct)).Success);
        Assert.True((await session.UnsubscribeAsync("removed", ct)).Success);
        Assert.True((await session.PublishAsync(gen, "out", new byte[] { 1 }, 1, false, ct)).Success);
        broker.SubscribeHook = e =>
        {
            if (e.TopicFilter.Topic == "lost")
            {
                e.ProcessSubscription = false;
                e.Response.ReasonCode = MqttSubscribeReasonCode.NotAuthorized;
            }
            return Task.CompletedTask;
        };
        using var source = await broker.Peer("independent", MqttProtocolVersion.V500, ct);
        int received = 0;
        for (int i = 0; i < 3; i++)
        {
            await broker.Server.DisconnectClientAsync(profile.ClientId, new MqttServerClientDisconnectOptionsBuilder()
                .WithReasonCode(MqttDisconnectReasonCode.ServerShuttingDown).Build());
            await Wait(() => session.Status.State == MqttState.Reconnecting, ct);
            Assert.False((await session.PublishAsync(gen, "out", new byte[] { 2 }, 1, false, ct)).Success);
            await Wait(() => session.Status.State == MqttState.Connected && session.Status.Generation > gen, ct);
            Assert.Equal("allowed", Assert.Single(session.Active).Filter);
            if (i == 0) Assert.Equal(MqttCode.SubscriptionDenied, session.Status.Last.Code);
            Assert.Equal(MqttCode.Stale, (await session.PublishAsync(gen, "out", new byte[] { 3 }, 1, false, ct)).Code);
            gen = session.Status.Generation;
            for (int n = 0; n < 3; n++) await MqttBroker.Send(source, "allowed", [42], 1, false, ct);
            received += 3;
            await Wait(() => session.Inbox.Stats.Received >= received, ct);
            Assert.Equal(received, session.Inbox.Stats.Received);
            var page = session.Inbox.Read(original);
            Assert.True(page.Reset);
            Assert.Equal(3, page.Items.Count);
            Assert.Equal(i * 3, page.Missing);
            Assert.All(page.Items, e => Assert.Equal(gen, e.Cursor.Generation));
        }
        Assert.Equal(4, broker.Subscriptions.Count(s => s.Filter == "allowed"));
        Assert.Equal(2, broker.Subscriptions.Count(s => s.Filter == "lost"));
        Assert.Single(broker.Subscriptions, s => s.Filter == "removed");
        Assert.Single(broker.Sends, s => s.Id == profile.ClientId);
        Assert.All(broker.Connections, c => Assert.True(c.Clean));
        await session.DisconnectAsync();
        Assert.True((await session.ConnectAsync(ct)).Success);
        Assert.Empty(session.Active);
        Assert.Equal(7, broker.Subscriptions.Count);
    }

    [Fact]
    public async Task ManualStopInterruptsBackoffWithoutNewAttempts()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var broker = await MqttBroker.StartAsync();
        await using var session = new MqttSession(Profile(broker, retry: true));
        Assert.True((await session.ConnectAsync(ct)).Success);
        await broker.DisposeAsync();
        await Wait(() => session.Status.State == MqttState.Reconnecting && session.Status.Attempts >= 2, ct);
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(session.DisconnectAsync(), session.DisconnectAsync());
        Assert.True(clock.Elapsed < MqttLimits.Backoff(1));
        var attempts = session.Status.Attempts;
        await Task.Delay(MqttLimits.Backoff(1) + TimeSpan.FromMilliseconds(100), ct);
        Assert.Equal(attempts, session.Status.Attempts);
        Assert.Equal(MqttState.Disconnected, session.Status.State);
        Assert.False(session.HasCredentials);
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("subscribe")]
    [InlineData("publish")]
    public async Task DelayedAckCannotUpdateDisposedSession(string action)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var broker = await MqttBroker.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Hold()
        {
            entered.TrySetResult();
            return unblock.Task.WaitAsync(ct);
        }
        if (action == "connect") broker.LoginHook = _ => Hold();
        if (action == "subscribe") broker.SubscribeHook = _ => Hold();
        if (action == "publish") broker.PublishHook = _ => Hold();
        await using var session = new MqttSession(Profile(broker, retry: true));
        try
        {
            var command = session.ConnectAsync(ct, "qa", Guid.NewGuid().ToString(), true);
            if (action != "connect")
            {
                Assert.True((await command).Success);
                command = action == "subscribe" ? session.SubscribeAsync(new("delay", 2), ct) :
                    session.PublishAsync(session.Status.Generation, "delay", new byte[] { 1 }, 1, false, ct);
            }
            await entered.Task.WaitAsync(ct);
            if (action != "connect")
                Assert.Equal(MqttCode.Busy, (await session.PublishAsync(session.Status.Generation,
                    "duplicate", new byte[] { 2 }, 1, false, ct)).Code);
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3), ct);
            var result = await command;
            Assert.False(result.Success);
            if (action == "publish") Assert.Equal(MqttCode.Uncertain, result.Code);
        }
        finally { unblock.TrySetResult(); }
        await Task.Delay(150, ct);
        Assert.False(session.HasCredentials);
        Assert.Empty(session.Active);
        Assert.Equal(MqttState.Disconnected, session.Status.State);
        Assert.Equal(0, session.Status.Sent);
        Assert.Single(broker.Connections);
        Assert.Equal(action == "publish" ? 1 : 0, broker.Sends.Count);
    }

    [Fact]
    public async Task CancelBeforeCommandNeverReachesBroker()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var broker = await MqttBroker.StartAsync();
        await using var session = new MqttSession(Profile(broker, retry: true));
        var cancelled = new CancellationToken(true);
        Assert.Equal(MqttCode.Cancelled, (await session.ConnectAsync(cancelled)).Code);
        Assert.Empty(broker.Connections);
        Assert.True((await session.ConnectAsync(limit.Token)).Success);
        Assert.Equal(MqttCode.Cancelled, (await session.SubscribeAsync(new("a", 1), cancelled)).Code);
        Assert.Equal(MqttCode.Cancelled, (await session.PublishAsync(session.Status.Generation,
            "lab", ReadOnlyMemory<byte>.Empty, 0, true, cancelled)).Code);
        Assert.Empty(broker.Sends);
        Assert.Empty(broker.Subscriptions);
    }
}
