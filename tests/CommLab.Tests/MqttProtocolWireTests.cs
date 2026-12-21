using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CommLab.Fixtures;
using DBI.CommLab.Mqtt;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using static CommLab.Tests.MqttProtocolTests;

namespace CommLab.Tests;

public sealed class MqttProtocolWireTests
{
    internal static async Task Wait(Func<bool> predicate, CancellationToken token)
    {
        while (!predicate()) await Task.Delay(10, token);
    }

    [Theory]
    [InlineData("3.1.1", MqttProtocolVersion.V311)]
    [InlineData("5.0", MqttProtocolVersion.V500)]
    public async Task RealBrokerTwoWayBytesFiltersAndAck(string version, MqttProtocolVersion protocol)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var ct = limit.Token;
        await using var broker = await MqttBroker.StartAsync();
        var profile = Profile(broker, version);
        await using var session = new MqttSession(profile);
        Assert.Equal(MqttState.Disconnected, session.Status.State);
        var opened = await session.ConnectAsync(ct);
        Assert.True(opened.Success, opened.ToString());
        var connection = Assert.Single(broker.Connections);
        Assert.Equal((profile.ClientId, protocol, false, true), connection);
        Assert.Empty(broker.Subscriptions);
        var generation = session.Status.Generation;
        Assert.Equal(MqttState.Connected, session.Status.State);
        foreach (var bad in new[] { "", "a+", "x/#/y", "a\0" })
            Assert.False((await session.SubscribeAsync(new(bad, 0), ct)).Success);
        Assert.False((await session.SubscribeAsync(new("#", 3), ct)).Success);
        Assert.Empty(broker.Subscriptions);
        const string filter = "lab/+/speed";
        var grant = await session.SubscribeAsync(new(filter, 2), ct);
        Assert.Equal(MqttCode.Subscribed, grant.Code);
        Assert.Equal(2, grant.Granted);
        Assert.Equal(2, Assert.Single(session.Active).Granted);
        using var publisher = await broker.Peer("independentpub", protocol, ct);
        using var receiver = await broker.Peer("independentsub", protocol, ct);
        var seen = new ConcurrentQueue<(string Topic, byte[] Data, int Qos)>();
        receiver.ApplicationMessageReceivedAsync += e =>
        {
            var msg = e.ApplicationMessage;
            seen.Enqueue((msg.Topic, msg.Payload.ToArray(), (int)msg.QualityOfServiceLevel));
            return Task.CompletedTask;
        };
        var sub = await receiver.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter("out/#",
            MqttQualityOfServiceLevel.ExactlyOnce).Build(), ct);
        Assert.Equal(MqttClientSubscribeResultCode.GrantedQoS2, sub.Items.Single().ResultCode);
        byte[][] bytes = [[], [0, 0xff, 3, 0], Encoding.UTF8.GetBytes("Nhiệt độ 🔧")];
        foreach (var miss in new[] { "lab/speed", "Lab/a/speed", "lab/a/b/speed", "lab/0/temp" })
            await MqttBroker.Send(publisher, miss, bytes[1], 1, false, ct);
        for (int qos = 0; qos < bytes.Length; qos++)
        {
            string topic = $"lab/Động cơ {qos}/speed";
            await MqttBroker.Send(publisher, topic, bytes[qos], qos, false, ct);
            await Wait(() => session.Inbox.Stats.Received >= qos + 1 || session.Status.State != MqttState.Connected, ct);
            Assert.True(session.Status.State == MqttState.Connected, session.Status.ToString());
            var rx = session.Inbox.Read(default).Items[qos];
            Assert.Equal(topic, rx.Topic);
            Assert.Equal(qos, rx.Qos);
            Assert.False(rx.Dup || rx.Retain);
            Assert.Equal(bytes[qos], rx.Payload.ToArray());
            Assert.Equal(generation, rx.Cursor.Generation);
            var send = await session.PublishAsync(generation, $"out/Đèn/{qos}", bytes[qos], qos, false, ct);
            Assert.Equal(qos == 0 ? MqttCode.Sent : MqttCode.Acknowledged, send.Code);
            await Wait(() => seen.Count >= qos + 1, ct);
            var actual = seen.ElementAt(qos);
            Assert.Equal($"out/Đèn/{qos}", actual.Topic);
            Assert.Equal(qos, actual.Qos);
            Assert.Equal(bytes[qos], actual.Data);
        }
        foreach (var bad in new[] { "", "#", "+/2", "\0" })
            Assert.Equal(MqttCode.Invalid, (await session.PublishAsync(generation, bad, bytes[1], 1, false, ct)).Code);
        Assert.Equal(MqttCode.Invalid, (await session.PublishAsync(generation, "out/bad", bytes[0], 3, true, ct)).Code);
        Assert.Equal(MqttCode.Invalid, (await session.PublishAsync(generation, "out/bad",
            new byte[MqttLimits.PayloadBytes + 1], 1, true, ct)).Code);
        Assert.Equal(MqttCode.Unsubscribed, (await session.UnsubscribeAsync(filter, ct)).Code);
        Assert.Empty(session.Active);
        await MqttBroker.Send(publisher, "lab/x/speed", bytes[0], 2, false, ct);
        Assert.True((await session.SubscribeAsync(new("fence", 1), ct)).Success);
        await MqttBroker.Send(publisher, "fence", bytes[0], 1, false, ct);
        await Wait(() => session.Inbox.Stats.Received >= 4, ct);
        Assert.Equal("fence", session.Inbox.Read(default).Items[3].Topic);
        Assert.Equal(3, session.Status.Sent);
        Assert.Equal(3, seen.Count);
        Assert.Equal(3, broker.Sends.Count(p => p.Id == profile.ClientId));
        await session.DisconnectAsync();
        Assert.Equal(MqttState.Disconnected, session.Status.State);
    }

    [Fact]
    public async Task RejectedAcksDoNotCreatePhantomSubscriptionsOrSends()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var broker = await MqttBroker.StartAsync();
        broker.SubscribeHook = e =>
        {
            e.ProcessSubscription = false;
            e.Response.ReasonCode = MqttSubscribeReasonCode.NotAuthorized;
            return Task.CompletedTask;
        };
        broker.PublishHook = e =>
        {
            e.ProcessPublish = false;
            e.Response.ReasonCode = MqttPubAckReasonCode.NotAuthorized;
            return Task.CompletedTask;
        };
        await using var session = new MqttSession(Profile(broker));
        Assert.True((await session.ConnectAsync(ct)).Success);
        var denial = await session.SubscribeAsync(new("denied", 2), ct);
        Assert.Equal(MqttCode.SubscriptionDenied, denial.Code);
        Assert.Contains("NotAuthorized", denial.Message);
        Assert.Empty(session.Active);
        var result = await session.PublishAsync(session.Status.Generation, "denied", new byte[] { 1 }, 1, false, ct);
        Assert.Equal(MqttCode.PublishDenied, result.Code);
        Assert.Contains("NotAuthorized", result.Message);
        Assert.Equal(0, session.Status.Sent);
        Assert.Single(broker.Sends);
    }

    [Theory]
    [InlineData("3.1.1")]
    [InlineData("5.0")]
    public async Task PlaintextNeedsConsentAndBadCredentialsStopReconnect(string protocol)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var broker = await MqttBroker.StartAsync();
        var secret = Guid.NewGuid().ToString();
        var profile = Profile(broker, protocol, retry: true);
        broker.LoginHook = e =>
        {
            if (e.UserName != "operator" || e.Password != secret)
            {
                e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
                if (protocol == "5.0") e.ReasonString = "private" + secret;
            }
            return Task.CompletedTask;
        };
        await using var session = new MqttSession(profile);
        Assert.Equal(MqttCode.InsecureCredentials, (await session.ConnectAsync(ct, "operator", secret)).Code);
        Assert.Empty(broker.Connections);
        var result = await session.ConnectAsync(ct, "operator", secret + "x", true);
        Assert.Equal(MqttCode.Authentication, result.Code);
        Assert.Equal(MqttState.Faulted, session.Status.State);
        await Task.Delay(MqttLimits.Backoff(0) + TimeSpan.FromMilliseconds(120), ct);
        Assert.Single(broker.Connections);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(new { profile, session.Status, result }));
        Assert.False(session.HasCredentials);
        Assert.True((await session.ConnectAsync(ct, "operator", secret, true)).Success);
        Assert.True(session.HasCredentials);
        await session.DisconnectAsync();
        Assert.False(session.HasCredentials);
    }

    [Theory]
    [InlineData("valid", "5.0")]
    [InlineData("valid", "3.1.1")]
    [InlineData("wrong-host", "5.0")]
    [InlineData("untrusted", "5.0")]
    [InlineData("expired", "5.0")]
    public async Task TlsRequiresCorrectNameValidityAndPrivateTrust(string scenario, string version)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        using var ca = RSA.Create(2048);
        using var key = RSA.Create(2048);
        var rootRequest = new CertificateRequest("CN=CommLab Test " + Guid.NewGuid(), ca, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        using var root = rootRequest.CreateSelfSigned(now.AddDays(-5), now.AddDays(3));
        var request = new CertificateRequest("CN=isolated", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(scenario == "wrong-host" ? IPAddress.Parse("127.0.0.2") : IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using var leaf = request.Create(root, now.AddDays(-2), now.AddDays(scenario == "expired" ? -1 : 1),
            RandomNumberGenerator.GetBytes(16));
        await using var broker = await MqttBroker.StartAsync();
        await using var tunnel = new TlsTunnel();
        var port = await tunnel.Open(leaf, key, broker.Port, ct);
        var profile = Profile(broker, version, retry: true, tls: true) with { Port = port };
        using var unrelated = RSA.Create(2048);
        var alternate = new CertificateRequest(root.SubjectName, unrelated, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        alternate.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var other = alternate.CreateSelfSigned(now.AddDays(-4), now.AddDays(2));
        var trusted = scenario == "untrusted" ? other : root;
        await using var session = new MqttSession(profile, trusted);
        var result = await session.ConnectAsync(ct, "qa", Guid.NewGuid().ToString());
        if (scenario == "valid")
        {
            Assert.True(result.Success, result.Message);
            Assert.Equal(profile.ClientId, Assert.Single(broker.Connections).Id);
            Assert.True((await session.SubscribeAsync(new("lab/#", 1), ct)).Success);
            await session.DisconnectAsync();
        }
        else
        {
            Assert.Equal(MqttCode.Certificate, result.Code);
            Assert.Equal(MqttState.Faulted, session.Status.State);
            Assert.Empty(broker.Connections);
            Assert.False(session.HasCredentials);
            Assert.Equal(1, session.Status.Attempts);
        }
    }
}
