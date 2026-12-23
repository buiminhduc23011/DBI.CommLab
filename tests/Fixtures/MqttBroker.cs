using System.Collections.Concurrent;
using System.IO;
using System.Net;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using MQTTnet.Server;

namespace CommLab.Fixtures;

internal sealed class MqttBroker : IAsyncDisposable
{
    public MqttServer Server { get; }
    public int Port { get; private set; }
    public ConcurrentQueue<(string Id, MqttProtocolVersion Protocol, bool Tls, bool Clean)> Connections { get; } = new();
    public ConcurrentQueue<(string Id, string Filter, int Qos)> Subscriptions { get; } = new();
    public ConcurrentQueue<(string Id, string Topic, long Length, int Qos, bool Retain)> Sends { get; } = new();
    public Func<InterceptingSubscriptionEventArgs, Task>? SubscribeHook { get; set; }
    public Func<InterceptingPublishEventArgs, Task>? PublishHook { get; set; }
    public Func<ValidatingConnectionEventArgs, Task>? LoginHook { get; set; }
    private bool _closed;

    private MqttBroker(MqttServer server)
    {
        Server = server;
        Server.ValidatingConnectionAsync += e =>
        {
            if (e.RemoteEndPoint is not IPEndPoint endpoint || !IPAddress.IsLoopback(endpoint.Address))
                throw new InvalidDataException("Unexpected non-loopback client");
            Connections.Enqueue((e.ClientId, e.ProtocolVersion, e.IsSecureConnection, e.CleanSession == true));
            return LoginHook?.Invoke(e) ?? Task.CompletedTask;
        };
        Server.InterceptingSubscriptionAsync += e =>
        {
            Subscriptions.Enqueue((e.ClientId, e.TopicFilter.Topic, (int)e.TopicFilter.QualityOfServiceLevel));
            return SubscribeHook?.Invoke(e) ?? Task.CompletedTask;
        };
        Server.InterceptingPublishAsync += e =>
        {
            var message = e.ApplicationMessage;
            Sends.Enqueue((e.ClientId, message.Topic, message.Payload.Length, (int)message.QualityOfServiceLevel, message.Retain));
            return PublishHook?.Invoke(e) ?? Task.CompletedTask;
        };
    }

    public static async Task<MqttBroker> StartAsync(int port = 0)
    {
        var options = new MqttServerOptionsBuilder().WithoutDefaultEndpoint().WithoutEncryptedEndpoint()
            .WithMaxPendingMessagesPerClient(100_000);
        // MQTTnet tests IPv6 against IPAddress.None.
        options.WithDefaultEndpoint().WithDefaultEndpointPort(port).WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
            .WithDefaultEndpointBoundIPV6Address(IPAddress.None);
        var settings = options.Build();
        var broker = new MqttBroker(new MqttServerFactory().CreateMqttServer(settings));
        try
        {
            await broker.Server.StartAsync();
            broker.Port = settings.DefaultEndpointOptions.Port;
            if (broker.Port == 0) throw new IOException("Missing bound port");
            return broker;
        }
        catch { await broker.DisposeAsync(); throw; }
    }

    public async Task<IMqttClient> Peer(string id, MqttProtocolVersion version, CancellationToken token)
    {
        var client = new MqttClientFactory().CreateMqttClient();
        try
        {
            var result = await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", Port)
                .WithProtocolVersion(version).WithClientId(id).WithCleanSession().Build(), token);
            if (result.ResultCode != MqttClientConnectResultCode.Success)
                throw new InvalidOperationException("Peer CONNACK " + result.ResultCode);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    public static async Task Send(IMqttClient peer, string topic, byte[] bytes, int qos, bool retain, CancellationToken token)
    {
        var packet = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(bytes)
            .WithQualityOfServiceLevel((MqttQualityOfServiceLevel)qos).WithRetainFlag(retain).Build();
        var result = await peer.PublishAsync(packet, token);
        if (!result.IsSuccess) throw new InvalidOperationException("Peer publish " + result.ReasonCode);
    }

    public async ValueTask DisposeAsync()
    {
        if (_closed) return;
        _closed = true;
        try { if (Server.IsStarted) await Server.StopAsync(); }
        finally { Server.Dispose(); }
    }
}
