using System.Buffers;

namespace DBI.CommLab.Mqtt;

// See desktop/MQTT.md for the loopback calibration and boundary tests.
public static class MqttLimits
{
    public const int Events = 2048, StoreBytes = 8 << 20, EventCost = 128;
    public const int BatchCount = 512, BatchBytes = 4 << 20, RefreshMs = 50;
    public const int Topics = 1024, PerTopic = 128;
    public const int PayloadBytes = 512 << 10, PacketBytes = 2 << 20;
    public const int LogLines = 2048, LogBytes = 1 << 20, LogLineBytes = 4096;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    public static TimeSpan Backoff(int attempt) => TimeSpan.FromMilliseconds(500 << Math.Clamp(attempt, 0, 4));
}

public readonly record struct MqttCursor(Guid Session, long Generation, long Sequence);

public sealed record MqttEvent(MqttCursor Cursor, DateTimeOffset ReceivedAtUtc, string Topic, ReadOnlyMemory<byte> Payload,
    int Length, int Qos, bool Retain, bool Dup)
{
    public bool Complete => Payload.Length == Length;
    public long Sequence => Cursor.Sequence;
    public int Cost => MqttLimits.EventCost + 2 * Topic.Length + Payload.Length;
}

public sealed record InboxStats(long Received, long ReceivedBytes, int Count, int Bytes, long Evicted,
    long EvictedPayloadBytes, long Oversize, long OversizeBytes);
public sealed record MqttBatch(MqttCursor Next, bool Reset, long Missing, long Backlog, IReadOnlyList<MqttEvent> Items);

// One writer per connection and independent readers. Sequence numbers keep increasing across
// generations of this session, so we can report exactly how much a paused reader missed.
public sealed class MqttInbox
{
    private readonly object _gate = new();
    private readonly Guid _id = Guid.NewGuid();
    private readonly MqttEvent?[] _ring = new MqttEvent[MqttLimits.Events];
    private int _count, _bytes;
    private long _generation, _sequence, _receivedBytes, _evicted, _evictedBytes, _oversize, _oversizeBytes, _resets;

    public InboxStats Stats
    {
        get
        {
            lock (_gate) return new(_sequence, _receivedBytes, _count, _bytes, _evicted, _evictedBytes, _oversize, _oversizeBytes);
        }
    }

    public MqttCursor Tail { get { lock (_gate) return new(_id, _generation, _sequence); } }

    internal (MqttCursor Cursor, long Resets) Position
    {
        get { lock (_gate) return (new(_id, _generation, _sequence), _resets); }
    }

    internal void Begin(long generation)
    {
        lock (_gate)
        {
            if (generation <= _generation) throw new InvalidOperationException("Expected a fresh MQTT generation.");
            while (_count != 0) DropFirst();
            if (_generation != 0) _resets++;
            _generation = generation;
        }
    }

    private void DropFirst()
    {
        int i = (int)((_sequence - _count) % _ring.Length);
        var item = _ring[i]!;
        _ring[i] = null;
        _count--;
        _bytes -= item.Cost;
        _evicted++;
        _evictedBytes += item.Length;
    }

    internal MqttEvent Append(string topic, ReadOnlySequence<byte> data, int qos, bool retain, bool dup)
    {
        var now = DateTimeOffset.UtcNow;
        var length = checked((int)data.Length);
        var payload = length <= MqttLimits.PayloadBytes ? data.ToArray() : Array.Empty<byte>();
        lock (_gate)
        {
            var cursor = new MqttCursor(_id, _generation, _sequence + 1);
            var item = new MqttEvent(cursor, now, topic, payload, length, qos, retain, dup);
            if (!item.Complete)
            {
                _oversize++;
                _oversizeBytes += length;
            }
            while (_count == _ring.Length || _bytes + item.Cost > MqttLimits.StoreBytes) DropFirst();
            _ring[_sequence % _ring.Length] = item;
            _sequence++;
            _count++;
            _receivedBytes += length;
            _bytes += item.Cost;
            return item;
        }
    }

    public MqttBatch Read(MqttCursor after)
    {
        lock (_gate)
        {
            bool own = after.Session == _id && after.Sequence >= 0 && after.Sequence <= _sequence;
            bool reset = after != default && (!own || after.Generation != _generation);
            long cursor = own ? after.Sequence : 0;
            long first = _sequence - _count;
            long missed = Math.Max(0, first - cursor);
            cursor = Math.Max(cursor, first);
            var items = new List<MqttEvent>((int)Math.Min(_sequence - cursor, MqttLimits.BatchCount));
            int bytes = 0;
            while (cursor < _sequence && items.Count < MqttLimits.BatchCount)
            {
                var item = _ring[cursor % _ring.Length]!;
                if (bytes + item.Cost > MqttLimits.BatchBytes) break;
                items.Add(item);
                bytes += item.Cost;
                cursor++;
            }
            return new(new(_id, _generation, cursor), reset, missed, _sequence - cursor, items);
        }
    }
}
