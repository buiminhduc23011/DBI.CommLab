using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Formatter;
using static DBI.CommLab.Mqtt.MqttResult;

namespace DBI.CommLab.Mqtt;

public sealed partial class MqttSession : IAsyncDisposable
{
    private sealed class Login(string? username, byte[]? secret)
    {
        public readonly string? User = username;
        public readonly byte[]? Secret = secret;
    }

    private sealed class Link(long generation, CancellationToken lifetime) : IDisposable
    {
        public readonly long Generation = generation;
        public readonly CancellationToken Lifetime = lifetime;
        public readonly BoundedMqttAdapter Adapter = new();
        public readonly CancellationTokenSource End = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        public readonly TaskCompletionSource<MqttResult> Lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly SemaphoreSlim Command = new(1, 1);
        public IMqttClient Client = null!;
        public MqttClientConnectResult? Options;

        public void Dispose()
        {
            Client?.Dispose();
            End.Dispose();
            Command.Dispose();
        }
    }

    private readonly object _gate = new();
    private readonly BrokerProfile _profile;
    private readonly X509Certificate2? _root;
    private readonly Dictionary<string, Subscription> _desired = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ActiveSubscription> _active = new(StringComparer.Ordinal);
    private CancellationTokenSource? _lifetime;
    private Task _supervisor = Task.CompletedTask;
    private Link? _link;
    private MqttState _state;
    private bool _disposed, _hasCredentials;
    private long _generation, _attempts, _sent, _sentBytes, _wireGaps;
    private MqttResult _last = Offline;
    private IReadOnlyList<SubscriptionRestore> _restoration = [];
    private IncomingStats _incoming;

    public MqttInbox Inbox { get; } = new();
    public string ClientId => _profile.ClientId;
    public string Id => _profile.Id;
    public MqttStatus Status
    {
        get
        {
            lock (_gate) return new(_state, _generation, _attempts, _sent, _sentBytes, _wireGaps, _last,
                _link?.Command.CurrentCount == 0);
        }
    }
    public IReadOnlyList<ActiveSubscription> Active { get { lock (_gate) return _active.Values.ToArray(); } }
    public IReadOnlyList<SubscriptionRestore> Restoration { get { lock (_gate) return _restoration; } }
    public IncomingStats Incoming { get { lock (_gate) return _link?.Adapter.Budget.Snapshot ?? _incoming; } }
    internal bool HasCredentials { get { lock (_gate) return _hasCredentials; } }

    public MqttSession(BrokerProfile profile) : this(profile, null) { }

    internal MqttSession(BrokerProfile profile, X509Certificate2? testRoot)
    {
        if (profile.Error is { } error) throw new ArgumentException(error);
        _profile = profile with { Filters = [] };
        _root = testRoot;
    }

    internal bool Matches(BrokerProfile profile) => _profile == (profile with { Filters = _profile.Filters });

    private static readonly UTF8Encoding Strict = new(false, true);
    private static readonly MqttResult BadLogin = new(MqttCode.Invalid, "Check the username and password format.");

    public Task<MqttResult> ConnectAsync(CancellationToken token, string? username = null, string? password = null,
        bool allowPlaintext = false)
    {
        if (password == null) return ConnectBinaryAsync(token, username, null, allowPlaintext);
        if (password.Length > ushort.MaxValue) return Task.FromResult(BadLogin);
        byte[] data;
        try { data = Strict.GetBytes(password); }
        catch (EncoderFallbackException) { return Task.FromResult(BadLogin); }
        try { return ConnectBinaryAsync(token, username, data, allowPlaintext); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    public Task<MqttResult> ConnectBinaryAsync(CancellationToken token, string? username, byte[]? password,
        bool allowPlaintext = false)
    {
        lock (_gate)
        {
            if (_disposed) return Task.FromResult(Disposed);
            if (_lifetime != null) return Task.FromResult(Busy);
            if (token.IsCancellationRequested) return Task.FromResult(Cancelled);
            if (username is { Length: > 0 } && !TopicRules.StringValid(username) ||
                password is { Length: > ushort.MaxValue } || password != null && username == null && _profile.Version == "3.1.1")
                return Task.FromResult(BadLogin);
            bool credentials = username != null || password != null;
            if (!_profile.Tls && credentials && !allowPlaintext)
                return Task.FromResult(new MqttResult(MqttCode.InsecureCredentials, "Confirm sending credentials over plain TCP."));
            var login = credentials ? new Login(username, password?.ToArray()) : null;
            _hasCredentials = login != null;
            var first = new TaskCompletionSource<MqttResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = _lifetime = new CancellationTokenSource();
            _state = MqttState.Connecting;
            _last = new(MqttCode.Offline, "Waiting for broker.");
            // The caller's token only governs the first attempt. Disconnect owns subsequent retries.
            var cancel = token.Register(() =>
            {
                lock (_gate)
                {
                    if (_lifetime == source && !first.Task.IsCompleted) _ = source.CancelAsync();
                }
            });
            _supervisor = Task.Run(() => Supervise(source, login, first, cancel));
            return first.Task;
        }
    }

    public Task DisconnectAsync() => Stop(false);
    public ValueTask DisposeAsync() => new(Stop(true));

    private Task Stop(bool dispose)
    {
        lock (_gate)
        {
            _disposed |= dispose;
            if (_lifetime != null)
            {
                _state = MqttState.Disconnecting;
                _ = _lifetime.CancelAsync();
            }
            else
            {
                _state = MqttState.Disconnected;
                _last = Offline;
            }
            return _supervisor;
        }
    }

    private async Task Supervise(CancellationTokenSource source, Login? login, TaskCompletionSource<MqttResult> first,
        CancellationTokenRegistration cancel)
    {
        var token = source.Token;
        int retries = 0;
        MqttResult result = Cancelled;
        try
        {
            while (!token.IsCancellationRequested)
            {
                bool wasOnline;
                using (var link = new Link(Interlocked.Increment(ref _attempts), token))
                {
                    lock (_gate)
                    {
                        token.ThrowIfCancellationRequested();
                        _link = link;
                    }
                    try { result = await Operate(link, login, first).ConfigureAwait(false); }
                    catch (Exception ex) { result = Failure(link, ex); }
                    finally { await Retire(link).ConfigureAwait(false); }
                    wasOnline = link.Options != null;
                    if (link.Adapter.TooLarge) result = WireLimit;
                    else if (link.Adapter.Malformed) result = InvalidPacket;
                }
                token.ThrowIfCancellationRequested();
                if (!_profile.Reconnect || result.Code is not (MqttCode.ConnectionLost or MqttCode.Timeout)) break;
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    _state = MqttState.Reconnecting;
                    _last = result;
                    first.TrySetResult(result);
                }
                cancel.Unregister();
                if (wasOnline) retries = 0;
                await Task.Delay(MqttLimits.Backoff(retries++), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { result = new(MqttCode.ProtocolError, "MQTT session stopped unexpectedly."); }
        finally
        {
            cancel.Unregister();
            if (login?.Secret != null) CryptographicOperations.ZeroMemory(login.Secret);
            lock (_gate)
            {
                bool stopped = token.IsCancellationRequested;
                _hasCredentials = false;
                _active.Clear();
                _desired.Clear();
                _link = null;
                _lifetime = null;
                _last = stopped ? Offline : result;
                _state = stopped ? MqttState.Disconnected : MqttState.Faulted;
                first.TrySetResult(stopped ? Cancelled : result);
            }
            source.Dispose();
        }
    }

    private MqttClientOptions Options(BoundedMqttAdapter adapter, Login? login)
    {
        bool v5 = _profile.Version == "5.0";
        var options = new MqttClientOptionsBuilder().WithClientId(_profile.ClientId)
            .WithTcpServer(_profile.Host, _profile.Port).WithCleanSession()
            .WithProtocolVersion(v5 ? MqttProtocolVersion.V500 : MqttProtocolVersion.V311)
            .WithTimeout(MqttLimits.Timeout).WithoutPacketFragmentation();
        if (v5) options.WithMaximumPacketSize(MqttLimits.PacketBytes).WithReceiveMaximum(MqttLimits.BatchCount);
        if (login != null)
        {
            adapter.PasswordOnly = login.User == null;
            options.WithCredentials(login.User ?? "", login.Secret);
        }
        if (_profile.Tls)
        {
            options.WithTlsOptions(tls =>
            {
                tls.UseTls().WithTargetHost(_profile.Host).WithRevocationMode(X509RevocationMode.Online);
                if (_root != null)
                    tls.WithTrustChain(new X509Certificate2Collection(_root)).WithRevocationMode(X509RevocationMode.NoCheck);
                tls.WithCertificateValidationHandler(e =>
                {
                    if (e.SslPolicyErrors == SslPolicyErrors.None && e.Certificate != null) return true;
                    adapter.CertificateRejected = true;
                    return false;
                });
            });
        }
        return options.Build();
    }

    private async Task<MqttResult> Operate(Link link, Login? login, TaskCompletionSource<MqttResult> first)
    {
        var token = link.End.Token;
        var client = link.Client = new MqttClientFactory().CreateMqttClient(link.Adapter);
        client.ApplicationMessageReceivedAsync += e => Receive(link, e);
        client.DisconnectedAsync += e =>
        {
            // Never await another MQTTnet operation from its callback.
            link.Lost.TrySetResult(DisconnectReason(link, e));
            return Task.CompletedTask;
        };
        MqttClientConnectResult response;
        using (var timeout = Deadline(token))
            response = await client.ConnectAsync(Options(link.Adapter, login), timeout.Token).ConfigureAwait(false);
        if (response.ResultCode != MqttClientConnectResultCode.Success) return Denial(response.ResultCode);
        if (response.IsSessionPresent) return InvalidPacket;
        link.Options = response;
        // MQTTnet maps an omitted Maximum Packet Size to zero in MQTT 5.
        link.Adapter.OutboundLimit = response.MaximumPacketSize is > 0 ? response.MaximumPacketSize.Value : uint.MaxValue;
        Subscription[] restore;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            _generation = link.Generation;
            _restoration = [];
            Inbox.Begin(_generation);
            restore = _desired.Values.ToArray();
        }

        MqttResult status = Ready;
        var results = new List<SubscriptionRestore>(restore.Length);
        foreach (var item in restore)
        {
            if (link.Lost.Task.IsCompleted) return await link.Lost.Task.ConfigureAwait(false);
            using var timeout = Deadline(token);
            MqttResult ack;
            try { ack = await SetFilter(link, item, true, timeout.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex.GetBaseException() is BoundedMqttAdapter.OutboundTooLargeException)
            {
                ack = new(MqttCode.PacketTooLarge, $"Filter exceeds the new broker limit · {item.Filter}");
            }
            if (ack.Code is not (MqttCode.Subscribed or MqttCode.SubscriptionDenied or MqttCode.PacketTooLarge))
                return await link.Lost.Task.WaitAsync(token).ConfigureAwait(false);
            results.Add(new(link.Generation, item.Filter, ack));
            if (!ack.Success && status.Success) status = ack;
        }

        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (client.IsConnected && !link.Lost.Task.IsCompleted)
            {
                // Commit membership and diagnostics together. A second loss partway
                // through this loop must leave all confirmed filters available to retry.
                foreach (var (_, filter, ack) in results)
                    if (ack.Success) _active[filter] = new(filter, _desired[filter].Qos, ack.Granted!.Value);
                    else _desired.Remove(filter);
                _restoration = results.AsReadOnly();
                _state = MqttState.Connected;
                _last = status;
                first.TrySetResult(Ready);
            }
        }
        return await link.Lost.Task.WaitAsync(token).ConfigureAwait(false);
    }

    private Task Receive(Link link, MqttApplicationMessageReceivedEventArgs e)
    {
        try
        {
            lock (_gate)
            {
                if (link != _link || _state == MqttState.Disconnecting || link.End.IsCancellationRequested || link.Lost.Task.IsCompleted ||
                    _generation != link.Generation)
                {
                    _wireGaps++;
                    return Task.CompletedTask;
                }
                var message = e.ApplicationMessage;
                if (message.QualityOfServiceLevel == MQTTnet.Protocol.MqttQualityOfServiceLevel.ExactlyOnce &&
                    !link.Adapter.DeliverQosTwo()) return Task.CompletedTask;
                if (TopicRules.NameError(message.Topic) != null || message.TopicAlias != 0)
                {
                    _wireGaps++;
                    link.Lost.TrySetResult(InvalidPacket);
                    e.AutoAcknowledge = false;
                }
                else Inbox.Append(message.Topic, message.Payload, (int)message.QualityOfServiceLevel, message.Retain, message.Dup);
            }
        }
        finally { link.Adapter.Budget.Release(); }
        return Task.CompletedTask;
    }

    private async Task Retire(Link link)
    {
        await link.End.CancelAsync().ConfigureAwait(false);
        await link.Command.WaitAsync().ConfigureAwait(false);
        try
        {
            if (link.Client?.IsConnected == true)
            {
                using var timeout = new CancellationTokenSource(MqttLimits.Timeout);
                try { await link.Client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build(), timeout.Token).ConfigureAwait(false); }
                catch (Exception) { /* Dispose also closes the transport on a failed clean disconnect. */ }
            }
            lock (_gate)
            {
                _active.Clear();
                _incoming = link.Adapter.Budget.Snapshot;
                _wireGaps += _incoming.Count;
                if (link.Adapter.TooLarge || link.Adapter.Malformed && _incoming.Count == 0) _wireGaps++;
                _incoming = _incoming with { Count = 0, Bytes = 0 };
                _link = null;
            }
        }
        finally { link.Command.Release(); }
    }

    private static CancellationTokenSource Deadline(CancellationToken token)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(MqttLimits.Timeout);
        return timeout;
    }

    private static MqttResult Denial(MqttClientConnectResultCode code) =>
        new(code switch
        {
            MqttClientConnectResultCode.BadUserNameOrPassword or MqttClientConnectResultCode.BadAuthenticationMethod
                or MqttClientConnectResultCode.NotAuthorized or MqttClientConnectResultCode.Banned => MqttCode.Authentication,
            MqttClientConnectResultCode.ServerBusy or MqttClientConnectResultCode.ServerUnavailable
                or MqttClientConnectResultCode.ConnectionRateExceeded => MqttCode.ConnectionLost,
            _ => MqttCode.ConnectionRejected
        }, "CONNACK · " + code);

    private static MqttResult DisconnectReason(Link link, MqttClientDisconnectedEventArgs e)
    {
        if (e.Exception != null) return Failure(link, e.Exception);
        return DisconnectedByBroker(e.Reason);
    }

    private static MqttResult DisconnectedByBroker(MqttClientDisconnectReason reason)
    {
        var code = reason switch
        {
            MqttClientDisconnectReason.NotAuthorized or MqttClientDisconnectReason.BadAuthenticationMethod => MqttCode.Authentication,
            MqttClientDisconnectReason.NormalDisconnection or MqttClientDisconnectReason.ServerBusy
                or MqttClientDisconnectReason.ServerShuttingDown or MqttClientDisconnectReason.UnspecifiedError
                or MqttClientDisconnectReason.KeepAliveTimeout or MqttClientDisconnectReason.ConnectionRateExceeded => MqttCode.ConnectionLost,
            _ => MqttCode.ConnectionRejected
        };
        return new(code, "Broker disconnected · " + reason);
    }

    private static MqttResult Failure(Link link, Exception ex)
    {
        if (link.Adapter.TooLarge) return WireLimit;
        if (link.Adapter.Malformed) return InvalidPacket;
        // MQTTnet fails pending requests before raising DisconnectedAsync. Preserve
        // the broker's reason even if it interrupted a resubscription or publish.
        for (Exception? cause = ex; cause != null; cause = cause.InnerException)
        {
            if (cause is MqttClientUnexpectedDisconnectReceivedException { ReasonCode: { } reason })
                return DisconnectedByBroker((MqttClientDisconnectReason)reason);
            if (cause is AuthenticationException) link.Adapter.CertificateRejected = true;
        }
        if (link.Adapter.CertificateRejected)
            return new(MqttCode.Certificate, "TLS authentication failed. Check the certificate chain, validity and hostname.");
        if (ex.GetBaseException() is MqttProtocolViolationException) return InvalidPacket;
        if (ex.GetBaseException() is OperationCanceledException or TimeoutException or MqttCommunicationTimedOutException)
            return new(MqttCode.Timeout, "MQTT operation timed out.");
        return new(MqttCode.ConnectionLost, "Connection lost. Check the endpoint and broker.");
    }
}
