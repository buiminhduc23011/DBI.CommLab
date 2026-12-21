namespace DBI.CommLab.Mqtt;

public enum MqttState { Disconnected, Connecting, Connected, Reconnecting, Faulted, Disconnecting }
public enum MqttCode
{
    Offline, Connected, Subscribed, Unsubscribed, Sent, Acknowledged, NoSubscribers,
    Invalid, InsecureCredentials, Certificate, Authentication, ConnectionRejected,
    ConnectionLost, ProtocolError, PacketTooLarge, SubscriptionDenied, PublishDenied,
    Cancelled, Busy, Disposed, Stale, Uncertain, Timeout
}

public sealed record MqttResult(MqttCode Code, string Message, int? Granted = null)
{
    public bool Success => Code is MqttCode.Connected or MqttCode.Subscribed or MqttCode.Unsubscribed
        or MqttCode.Sent or MqttCode.Acknowledged or MqttCode.NoSubscribers;
    internal static readonly MqttResult Offline = new(MqttCode.Offline, "Disconnected.");
    internal static readonly MqttResult Ready = new(MqttCode.Connected, "Connected.");
    internal static readonly MqttResult Cancelled = new(MqttCode.Cancelled, "Cancelled.");
    internal static readonly MqttResult Busy = new(MqttCode.Busy, "Another operation is in progress.");
    internal static readonly MqttResult Stale = new(MqttCode.Stale, "The connection changed. Check the target again.");
    internal static readonly MqttResult Disposed = new(MqttCode.Disposed, "The session was closed.");
    internal static readonly MqttResult WireLimit = new(MqttCode.PacketTooLarge,
        "Gap. The incoming packet exceeded 2 MiB. Narrow the filter before reconnecting.");
    internal static readonly MqttResult InvalidPacket = new(MqttCode.ProtocolError, "Invalid MQTT packet. Connection stopped.");
    internal static readonly MqttResult Uncertain = new(MqttCode.Uncertain,
        "Publish outcome unknown. Verify the receiver before sending again.");
}

public sealed record ActiveSubscription(string Filter, int Requested, int Granted);
public sealed record SubscriptionRestore(long Generation, string Filter, MqttResult Result);
public sealed record MqttStatus(MqttState State, long Generation, long Attempts, long Sent, long SentBytes,
    long WireGaps, MqttResult Last, bool Busy);

// Own sessions independently of tab visibility. Serializing registration and retirement
// prevents a late cleanup from disconnecting a replacement with the same client ID.
public sealed class MqttSessions : IAsyncDisposable
{
    private readonly Dictionary<string, MqttSession> _sessions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _removing = new(StringComparer.Ordinal);
    private Task? _dispose;

    public MqttSession Get(BrokerProfile profile)
    {
        lock (_sessions)
        {
            ObjectDisposedException.ThrowIf(_dispose != null, this);
            if (profile.Error is { } error) throw new ArgumentException(error);
            if (_sessions.TryGetValue(profile.Id, out var existing))
            {
                if (_removing.Contains(profile.Id) || !existing.Matches(profile))
                    throw new InvalidOperationException("Disconnect and close the old session before changing its settings.");
                return existing;
            }
            if (_sessions.Values.Any(s => s.ClientId == profile.ClientId))
                throw new InvalidOperationException("Choose a unique MQTT client ID.");
            var session = new MqttSession(profile);
            _sessions.Add(profile.Id, session);
            return session;
        }
    }

    public async Task RemoveAsync(string id)
    {
        MqttSession session;
        lock (_sessions)
        {
            if (!_sessions.TryGetValue(id, out session!)) return;
            _removing.Add(id);
        }
        await session.DisposeAsync().ConfigureAwait(false);
        lock (_sessions)
        {
            if (_sessions.GetValueOrDefault(id) != session) return;
            _sessions.Remove(id);
            _removing.Remove(id);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_sessions)
        {
            return new(_dispose ??= Task.WhenAll(_sessions.Values.Select(s => s.DisposeAsync().AsTask())));
        }
    }
}
