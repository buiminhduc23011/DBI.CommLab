namespace DBI.CommLab.Mqtt;

public sealed record PublishDraft(string Topic, string Input, PayloadMode Mode, int Qos, bool Retain)
{
    public override string ToString() => $"Publish · {Mode} · QoS {Qos} · retain {Retain}";
}

// A confirmation consumes one intent, even if its editor, session or generation changed.
public sealed class PublishRequest
{
    private readonly MqttSession _session;
    private readonly BrokerProfile _target;
    private readonly PublishDraft _draft;
    private readonly byte[] _payload;
    private readonly long _generation;
    private int _consumed;
    public int Length => _payload.Length;
    public bool DeletesRetained => _draft.Retain && _payload.Length == 0;

    private PublishRequest(MqttSession session, BrokerProfile broker, PublishDraft draft, long generation, byte[] bytes)
    {
        _session = session;
        _target = broker;
        _draft = draft;
        _generation = generation;
        _payload = bytes;
    }

    public static PublishRequest Prepare(MqttSession session, BrokerProfile broker, PublishDraft draft)
    {
        var status = session.Status;
        if (!session.Matches(broker) || status.State != MqttState.Connected || status.Busy)
            throw new ArgumentException("Connect and check the broker before publishing.");
        if (TopicRules.NameError(draft.Topic) is { } invalid) throw new ArgumentException(invalid);
        if (draft.Qos is < 0 or > 2) throw new ArgumentException("Choose QoS 0, 1 or 2.");
        return new(session, broker, draft, status.Generation, PayloadCodec.Encode(draft.Mode, draft.Input));
    }

    public Task<MqttResult> SendAsync(MqttSession session, BrokerProfile broker, PublishDraft current,
        bool confirmDelete, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _consumed, 1) != 0 || session != _session || !session.Matches(_target) ||
            !session.Matches(broker) || current != _draft)
            return Task.FromResult(MqttResult.Stale);
        if (DeletesRetained && !confirmDelete) return Task.FromResult(MqttResult.Cancelled);
        return session.PublishAsync(_generation, _draft.Topic, _payload, _draft.Qos, _draft.Retain, token);
    }
}
