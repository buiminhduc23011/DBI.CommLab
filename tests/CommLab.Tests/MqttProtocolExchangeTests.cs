using System.Net;
using System.Net.Sockets;
using System.Text;
using DBI.CommLab.Mqtt;
using static CommLab.Tests.MqttCapacityWireTests;
using static CommLab.Tests.MqttProtocolWireTests;

namespace CommLab.Tests;

public sealed class MqttProtocolExchangeTests : IAsyncDisposable
{
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(12));
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<TcpClient> _sockets = [];
    private CancellationToken Ct => _limit.Token;
    private MqttSession _session = null!;

    public MqttProtocolExchangeTests() => _listener.Start();

    private BrokerProfile Profile(string version) => new()
    {
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port, Version = version, Reconnect = true
    };

    private async Task<NetworkStream> Accept(string? ack = null)
    {
        var client = await _listener.AcceptTcpClientAsync(Ct);
        _sockets.Add(client);
        var stream = client.GetStream();
        if (ack != null)
        {
            await Packet(stream, 0x10, Ct);
            await stream.WriteAsync(Convert.FromHexString(ack), Ct);
        }
        return stream;
    }

    private async Task<NetworkStream> Open(bool v5 = true)
    {
        _session = new MqttSession(Profile(v5 ? "5.0" : "3.1.1"));
        var connecting = _session.ConnectAsync(Ct);
        var stream = await Accept(v5 ? "2003000000" : "20020000");
        Assert.True((await connecting).Success);
        return stream;
    }

    public async ValueTask DisposeAsync()
    {
        if (_session != null) await _session.DisposeAsync();
        foreach (var client in _sockets) client.Dispose();
        _listener.Stop();
        _limit.Dispose();
    }

    private async Task Subscribe(NetworkStream stream, string filter, bool v5 = true, bool auto = false)
    {
        var subscribe = auto ? null : _session.SubscribeAsync(new(filter, 2), Ct);
        var packet = await Packet(stream, 0x82, Ct);
        Assert.Equal(Encoding.UTF8.GetBytes(filter), packet[(v5 ? 5 : 4)..^1]);
        byte[] ack = v5 ? [0x90, 4, packet[0], packet[1], 0, 2] : [0x90, 3, packet[0], packet[1], 2];
        await stream.WriteAsync(ack, Ct);
        if (subscribe != null) Assert.True((await subscribe).Success);
    }

    [Fact]
    public async Task AllRestorationResultsSurviveTheNextCommand()
    {
        var stream = await Open();
        string[] filters = ["alpha-long-topic", "BETA-long-topic", "lost", "b"];
        foreach (var filter in filters) await Subscribe(stream, filter);
        stream.Close();
        var next = await Accept("20080000052700000010");
        var denied = await Packet(next, 0x82, Ct);
        Assert.Equal("lost", Encoding.UTF8.GetString(denied[5..^1]));
        await next.WriteAsync(new byte[] { 0x90, 4, denied[0], denied[1], 0, 0x87 }, Ct);
        await Subscribe(next, "b", auto: true);
        await Wait(() => _session.Status.State == MqttState.Connected, Ct);
        await Subscribe(next, "c");
        var results = _session.Restoration;
        Assert.Equal(filters, results.Select(r => r.Filter));
        Assert.Equal([MqttCode.PacketTooLarge, MqttCode.PacketTooLarge, MqttCode.SubscriptionDenied,
            MqttCode.Subscribed], results.Select(r => r.Result.Code));
        Assert.Contains("NotAuthorized", results[2].Result.Message);
        Assert.All(results, r => Assert.Equal(_session.Status.Generation, r.Generation));
        Assert.Equal(["b", "c"], _session.Active.Select(x => x.Filter));
    }

    [Fact]
    public async Task DeadlineBetweenRestoreAckAndCommitCannotRemoveConfirmedFilter()
    {
        var stream = await Open();
        await Subscribe(stream, "a");
        stream.Close();
        var next = await Accept("2003000000");
        var packet = await Packet(next, 0x82, Ct);
        await Task.Run(() => HoldCommit(next, packet, false, null), Ct);
        await Wait(() => _session.Status.State == MqttState.Connected || _session.Status.Attempts == 3, Ct);
        Assert.NotEqual(MqttState.Connected, _session.Status.State);
        var final = await Accept("2003000000");
        await Subscribe(final, "a", auto: true);
        await Wait(() => _session.Status.State == MqttState.Connected, Ct);
        Assert.Equal("a", Assert.Single(_session.Active).Filter);
        Assert.Equal(3, Assert.Single(_session.Restoration).Generation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidGrantStopsRetryEvenWhenCancelledAtCommit(bool cancel)
    {
        var stream = await Open();
        await Subscribe(stream, "a");
        using var cancellation = new CancellationTokenSource();
        var change = _session.SubscribeAsync(new("b", 0), cancellation.Token);
        var packet = await Packet(stream, 0x82, Ct);
        if (cancel) await Task.Run(() => HoldCommit(stream, packet, false, cancellation), Ct);
        else await stream.WriteAsync(new byte[] { 0x90, 4, packet[0], packet[1], 0, 1 }, Ct);
        Assert.Equal(MqttCode.ProtocolError, (await change).Code);
        await Wait(() => _session.Status.State != MqttState.Connected, Ct);
        Assert.Equal(MqttState.Faulted, _session.Status.State);
        Assert.Equal(MqttCode.ProtocolError, _session.Status.Last.Code);
        Assert.Equal(1, _session.Status.Attempts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelBetweenFilterAckAndCommitRetiresTheConnection(bool remove)
    {
        var stream = await Open();
        await Subscribe(stream, "a");
        using var cancellation = new CancellationTokenSource();
        var change = remove ? _session.UnsubscribeAsync("a", cancellation.Token) :
            _session.SubscribeAsync(new("b", 2), cancellation.Token);
        var packet = await Packet(stream, remove ? (byte)0xa2 : (byte)0x82, Ct);
        await Task.Run(() => HoldCommit(stream, packet, remove, cancellation), Ct);
        Assert.Equal(MqttCode.Stale, (await change).Code);
        var probe = await _session.PublishAsync(1, "never", new byte[] { 0 }, 0, false, Ct);
        Assert.False(probe.Success);
        await Subscribe(await Accept("2003000000"), "a", auto: true);
        await Wait(() => _session.Status.State == MqttState.Connected, Ct);
        Assert.Equal("a", Assert.Single(_session.Active).Filter);
        Assert.Equal(2, _session.Status.Attempts);
    }

    // Pause the membership commit without changing the production client. Receipt of the
    // following PUBLISH header proves the single reader has dispatched the preceding ACK.
    private void HoldCommit(NetworkStream stream, byte[] packet, bool remove, CancellationTokenSource? cancel)
    {
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        object Field(string name) => typeof(MqttSession).GetField(name, flags)!.GetValue(_session)!;
        lock (Field("_gate"))
        {
            var link = Field("_link");
            var adapter = (BoundedMqttAdapter)link.GetType().GetField("Adapter")!.GetValue(link)!;
            byte[] wire = [remove ? (byte)0xb0 : (byte)0x90, 4, packet[0], packet[1], 0, remove ? (byte)0 : (byte)1,
                0x30, 5, 0, 1, 97, 0, 120];
            stream.Write(wire);
            Assert.True(SpinWait.SpinUntil(() => adapter.Budget.Snapshot.Count == 1, 2500), "ACK dispatch barrier");
            if (cancel != null) cancel.Cancel();
            else Thread.Sleep(MqttLimits.Timeout + TimeSpan.FromMilliseconds(100));
        }
    }

    [Fact]
    public async Task InterruptedRestorationRetriesAllPreviouslyConfirmedFilters()
    {
        var stream = await Open();
        string[] filters = ["alpha-long-topic", "lost", "b"];
        foreach (var filter in filters) await Subscribe(stream, filter);
        stream.Close();
        var next = await Accept("20080000052700000010");
        var denied = await Packet(next, 0x82, Ct);
        Assert.Equal("lost", Encoding.UTF8.GetString(denied[5..^1]));
        await next.WriteAsync(new byte[] { 0x90, 4, denied[0], denied[1], 0, 0x87 }, Ct);
        Assert.Equal("b", Encoding.UTF8.GetString((await Packet(next, 0x82, Ct))[5..^1]));
        next.Close();
        var final = await Accept("2003000000");
        foreach (var filter in filters) await Subscribe(final, filter, auto: true);
        await Wait(() => _session.Status.State == MqttState.Connected, Ct);
        Assert.Equal(filters, _session.Restoration.Select(x => x.Filter));
        Assert.Equal(filters, _session.Active.Select(x => x.Filter));
        Assert.All(_session.Restoration, result => Assert.Equal(3, result.Generation));
    }

    [Fact]
    public async Task ReducedPacketLimitOnReconnectSkipsOnlyImpossibleFilter()
    {
        var stream = await Open();
        await Subscribe(stream, "lab/+/speed/long");
        await Subscribe(stream, "a");
        stream.Close();
        var next = await Accept("20080000052700000010");
        await Subscribe(next, "a", auto: true);
        await Wait(() => _session.Status.State == MqttState.Connected, Ct);
        Assert.Equal(MqttCode.PacketTooLarge, _session.Status.Last.Code);
        Assert.Contains("lab/+/speed/long", _session.Status.Last.Message);
        Assert.Equal("a", Assert.Single(_session.Active).Filter);
        Assert.Equal(2, _session.Status.Attempts);
        next.Close();
        var third = await Accept("2003000000");
        await Subscribe(third, "a", auto: true);
        await Wait(() => _session.Status.State == MqttState.Connected, Ct);
        Assert.Equal("a", Assert.Single(_session.Active).Filter);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InboundQosTwoOnlyOnceUntilPubRel(bool v5)
    {
        var stream = await Open(v5);
        await Subscribe(stream, "a", v5);
        async Task Publish(bool dup, byte identifier)
        {
            byte[] data = v5 ? [0x34, 7, 0, 1, 97, 0, identifier, 0, 45] : [0x34, 6, 0, 1, 97, 0, identifier, 45];
            if (dup) data[0] |= 8;
            await stream.WriteAsync(data, Ct);
            var rec = await Packet(stream, 0x50, Ct);
            Assert.Equal(identifier, rec[1]);
        }
        async Task Complete(byte identifier)
        {
            await stream.WriteAsync(new byte[] { 0x62, 2, 0, identifier }, Ct);
            var comp = await Packet(stream, 0x70, Ct);
            Assert.Equal(identifier, comp[1]);
        }
        await Publish(false, 1);
        await Publish(true, 1);
        Assert.Equal(1, _session.Inbox.Stats.Received);
        await Publish(true, 2);
        await Complete(1);
        await Publish(false, 1);
        await Complete(1);
        await Complete(2);
        var items = _session.Inbox.Read(default).Items;
        Assert.Equal(3, items.Count);
        Assert.Equal([false, true, false], items.Select(v => v.Dup));
        Assert.All(items, item => Assert.Equal(45, Assert.Single(item.Payload.ToArray())));
        Assert.Equal(0, _session.Incoming.Count);
        Assert.Equal(0, _session.Status.WireGaps);
    }

    [Fact]
    public async Task LostQosTwoCompletionReportsUncertaintyAndDoesNotRetry()
    {
        var stream = await Open();
        var sending = _session.PublishAsync(_session.Status.Generation, "p", new byte[] { 4 }, 2, false, Ct);
        var pub = await Packet(stream, 0x34, Ct);
        await stream.WriteAsync(new byte[] { 0x50, 2, pub[3], pub[4] }, Ct);
        var rel = await Packet(stream, 0x62, Ct);
        await stream.WriteAsync(new byte[] { 0x70, 4, rel[0], rel[1], 0x92, 0 }, Ct);
        var result = await sending;
        Assert.Equal(MqttCode.Uncertain, result.Code);
        Assert.Contains("PUBCOMP", result.Message);
        await Wait(() => _session.Status.State != MqttState.Connected, Ct);
        Assert.Equal(MqttState.Faulted, _session.Status.State);
        Assert.Equal(1, _session.Status.Attempts);
        Assert.Equal(0, _session.Status.Sent);
    }

    [Theory]
    [InlineData("3.1.1", "user", null, 0x82)]
    [InlineData("5.0", "user", null, 0x82)]
    [InlineData("5.0", null, "a\0b", 0x42)]
    [InlineData("5.0", null, "", 0x42)]
    [InlineData("5.0", "", null, 0x82)]
    [InlineData("5.0", "", "", 0xc2)]
    [InlineData("3.1.1", "user", "a\0b", 0xc2)]
    [InlineData("3.1.1", null, null, 2)]
    public async Task OptionalCredentialFieldsStayDistinct(string version, string? user, string? password, int flags)
    {
        _session = new MqttSession(Profile(version));
        if (flags != 2)
            Assert.Equal(MqttCode.InsecureCredentials, (await _session.ConnectAsync(Ct, user!, password!)).Code);
        var task = _session.ConnectAsync(Ct, user!, password!, true);
        var accepted = Accept();
        if (await Task.WhenAny(accepted, task) == task) Assert.True((await task).Success, (await task).Code.ToString());
        var stream = await accepted;
        var packet = await Packet(stream, 0x10, Ct);
        Assert.Equal(flags, packet[7]);
        int p = 10;
        if (version == "5.0") p += 1 + packet[p];
        byte[] Next()
        {
            int len = packet[p++] * 256 + packet[p++];
            var field = packet[p..(p + len)];
            p += len;
            return field;
        }
        Assert.Equal(_session.ClientId, Encoding.UTF8.GetString(Next()));
        if (user != null) Assert.Equal(Encoding.UTF8.GetBytes(user), Next());
        if (password != null) Assert.Equal(Encoding.UTF8.GetBytes(password), Next());
        Assert.Equal(packet.Length, p);
        await stream.WriteAsync(Convert.FromHexString(version == "5.0" ? "2003000000" : "20020000"), Ct);
        Assert.True((await task).Success);
    }

    [Theory]
    [InlineData("$share/group")]
    [InlineData("$share/+/lab")]
    [InlineData("$share/#")]
    public async Task Ordinary311Filters(string filter)
    {
        Assert.True(TopicRules.Matches("$share/+/lab", "$share/group/lab", "3.1.1"));
        Assert.False(TopicRules.Matches("$share/group/lab", "lab", "3.1.1"));
        Assert.True(TopicRules.Matches("$share/group/lab", "lab", "5.0"));
        var profile = Profile("3.1.1") with { Filters = [new(filter, 2)] };
        Assert.Null(profile.Error);
        Assert.NotNull((profile with { Version = "5.0" }).Error);
        var stream = await Open(false);
        await Subscribe(stream, filter, false);
        var removing = _session.UnsubscribeAsync(filter, Ct);
        var packet = await Packet(stream, 0xa2, Ct);
        Assert.Equal(Encoding.UTF8.GetBytes(filter), packet[4..]);
        await stream.WriteAsync(new byte[] { 0xb0, 2, packet[0], packet[1] }, Ct);
        Assert.True((await removing).Success);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(97)]
    [InlineData(98)]
    [InlineData(65534)]
    [InlineData(65535)]
    [InlineData(65536)]
    public async Task BinaryPasswordOnlyV5(int count)
    {
        _session = new MqttSession(Profile("5.0"));
        var secret = new byte[count];
        Array.Fill(secret, (byte)0xff);
        if (count > 0) secret[0] = 0;
        await using var older = new MqttSession(Profile("3.1.1"));
        Assert.Equal(MqttCode.Invalid, (await older.ConnectBinaryAsync(Ct, null, secret, true)).Code);
        var command = _session.ConnectBinaryAsync(Ct, null, secret, true);
        if (count > ushort.MaxValue)
        {
            Assert.Equal(MqttCode.Invalid, (await command).Code);
            Assert.False(_listener.Pending());
            return;
        }
        var stream = await Accept();
        var data = await Packet(stream, 0x10, Ct);
        Assert.Equal(0x42, data[7]);
        int pwd = 11 + data[10] + 2 + _session.ClientId.Length;
        Assert.Equal(count, data[pwd] * 256 + data[pwd + 1]);
        Assert.True(secret.AsSpan().SequenceEqual(data.AsSpan(pwd + 2)));
        await stream.WriteAsync(Convert.FromHexString("2003000000"), Ct);
        Assert.True((await command).Success);
        await _session.DisconnectAsync();
        Assert.False(_session.HasCredentials);
        if (count > 1) Assert.Equal(0xff, secret[^1]);
    }

    [Theory]
    [InlineData("3206000161000000")]
    [InlineData("300700016103230000")]
    [InlineData("3003000161")]
    [InlineData("30050001610201")]
    [InlineData("30080001610401000101")]
    public async Task RejectMalformedBeforeInbox(string malformed)
    {
        var stream = await Open();
        await Subscribe(stream, "a");
        await stream.WriteAsync(Convert.FromHexString(malformed), Ct);
        await Wait(() => _session.Inbox.Stats.Received > 0 || _session.Status.State != MqttState.Connected, Ct);
        Assert.Equal(0, _session.Inbox.Stats.Received);
        Assert.Equal(MqttState.Faulted, _session.Status.State);
        Assert.Equal(MqttCode.ProtocolError, _session.Status.Last.Code);
        Assert.Equal(1, _session.Status.WireGaps);
    }

    [Theory]
    [InlineData("2009000006150003414243")]
    [InlineData("20070000041A000161")]
    [InlineData("2008000005160002CAFE")]
    [InlineData("2006000003240000")]
    [InlineData("2003000001")]
    [InlineData("20080000052700000000")]
    [InlineData("2006000003210000")]
    [InlineData("2009000006210001210001")]
    [InlineData("20020000")]
    public async Task InvalidNegotiatedPropertiesStopBeforePublish(string ack)
    {
        _session = new MqttSession(Profile("5.0"));
        var connecting = _session.ConnectAsync(Ct);
        await Accept(ack);
        Assert.Equal(MqttCode.ProtocolError, (await connecting).Code);
        Assert.Equal(MqttState.Faulted, _session.Status.State);
        Assert.Equal(1, _session.Status.Attempts);
    }

    [Theory]
    [InlineData(0x82, MqttCode.Cancelled)]
    [InlineData(0xa2, MqttCode.Cancelled)]
    [InlineData(0x32, MqttCode.Uncertain)]
    public async Task DisconnectWhileAwaitingAcknowledgementIsNotACommandTimeout(int header, MqttCode expected)
    {
        var stream = await Open();
        var command = header switch
        {
            0x82 => _session.SubscribeAsync(new("a", 1), Ct),
            0xa2 => _session.UnsubscribeAsync("a", Ct),
            _ => _session.PublishAsync(_session.Status.Generation, "a", new byte[] { 7 }, 1, false, Ct)
        };
        await Packet(stream, (byte)header, Ct);
        await _session.DisconnectAsync().WaitAsync(Ct);
        Assert.Equal(expected, (await command).Code);
        Assert.Equal(MqttState.Disconnected, _session.Status.State);
        Assert.False(_listener.Pending());
    }

    [Theory]
    [InlineData("A2", "B003")]
    [InlineData("82", "9003")]
    public async Task InvalidAcknowledgementAlwaysReachesThePendingCommand(string operation, string header)
    {
        for (int i = 0; i < 12; i++)
        {
            var stream = await Open();
            var command = operation == "A2" ? _session.UnsubscribeAsync("a", Ct) :
                _session.SubscribeAsync(new("a", 1), Ct);
            var packet = await Packet(stream, Convert.ToByte(operation, 16), Ct);
            byte[] invalid = [.. Convert.FromHexString(header), packet[0], packet[1], 0];
            await stream.WriteAsync(invalid, Ct);
            Assert.Equal(MqttCode.ProtocolError, (await command).Code);
            await Wait(() => _session.Status.State != MqttState.Connected, Ct);
            Assert.Equal(MqttState.Faulted, _session.Status.State);
            Assert.Equal(MqttCode.ProtocolError, _session.Status.Last.Code);
            await _session.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptySubackIsPermanentProtocolFailure(bool v5)
    {
        var stream = await Open(v5);
        var command = _session.SubscribeAsync(new("a", 1), Ct);
        var sub = await Packet(stream, 0x82, Ct);
        byte[] empty = v5 ? [0x90, 3, sub[0], sub[1], 0] : [0x90, 2, sub[0], sub[1]];
        await stream.WriteAsync(empty, Ct);
        Assert.Equal(MqttCode.ProtocolError, (await command).Code);
        await Wait(() => _session.Status.State != MqttState.Connected, Ct);
        Assert.Equal(MqttState.Faulted, _session.Status.State);
        Assert.Equal(1, _session.Status.Attempts);
    }

    [Theory]
    [InlineData("D100")]
    [InlineData("D00100")]
    [InlineData("E100")]
    [InlineData("E10100")]
    [InlineData("F000")]
    [InlineData("F0020000")]
    [InlineData("C000")]
    [InlineData("2003000000")]
    public async Task InvalidControlFramesStopRetry(string frame)
    {
        var stream = await Open();
        await stream.WriteAsync(Convert.FromHexString(frame + "E000"), Ct);
        await Wait(() => _session.Status.State != MqttState.Connected, Ct);
        Assert.Equal(MqttState.Faulted, _session.Status.State);
        Assert.Equal(MqttCode.ProtocolError, _session.Status.Last.Code);
        Assert.Equal(1, _session.Status.Attempts);
    }

    [Fact]
    public async Task ValidControlAndTwoDifferentPropertyLists()
    {
        _session = new MqttSession(Profile("5.0"));
        var opening = _session.ConnectAsync(Ct);
        var stream = await Accept("200D00000A26000000002600000000");
        Assert.True((await opening).Success);
        await stream.WriteAsync(Convert.FromHexString("D000"), Ct);
        await Subscribe(stream, "a");
        await stream.WriteAsync(Convert.FromHexString("30080001610403000141"), Ct);
        await Wait(() => _session.Inbox.Stats.Received > 0, Ct);
        await stream.WriteAsync(Convert.FromHexString("E000"), Ct);
        await Wait(() => _session.Status.State != MqttState.Connected, Ct);
        Assert.Equal(MqttState.Reconnecting, _session.Status.State);
        Assert.Equal(MqttCode.ConnectionLost, _session.Status.Last.Code);
    }
}
