namespace DBI.CommLab.Mqtt;

// Dispatcher-owned index. Each event has one payload even when it is visible in both history and latest.
public sealed class MqttHistory
{
    private sealed class Topic
    {
        public LinkedList<LinkedListNode<MqttEvent>> Entries { get; } = [];
        public required LinkedListNode<string> Recency { get; init; }
    }

    private readonly LinkedList<MqttEvent> _all = [];
    private readonly Dictionary<string, Topic> _topics = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _recency = [];
    public IReadOnlyCollection<string> Topics => _topics.Keys;
    public int Count => _all.Count;
    public int Bytes { get; private set; }
    public long Evicted { get; private set; }
    public long EvictedBytes { get; private set; }
    public long EvictedTopics { get; private set; }
    public event Action<string, bool>? TopicChanged;

    public void Add(MqttEvent item)
    {
        if (!_topics.TryGetValue(item.Topic, out var group))
        {
            if (_topics.Count == MqttLimits.Topics)
            {
                var victim = _topics[_recency.First!.Value];
                while (victim.Entries.Count != 0) RemoveOldest(victim);
            }
            group = new() { Recency = _recency.AddLast(item.Topic) };
            _topics.Add(item.Topic, group);
            TopicChanged?.Invoke(item.Topic, true);
        }
        else
        {
            _recency.Remove(group.Recency);
            _recency.AddLast(group.Recency);
        }
        group.Entries.AddLast(_all.AddLast(item));
        Bytes += item.Cost;
        if (group.Entries.Count > MqttLimits.PerTopic) RemoveOldest(group);
        while (_all.Count > MqttLimits.Events || Bytes > MqttLimits.StoreBytes)
            RemoveOldest(_topics[_all.First!.Value.Topic]);
    }

    private void RemoveOldest(Topic group)
    {
        var oldest = group.Entries.First!.Value;
        _all.Remove(oldest);
        group.Entries.RemoveFirst();
        Bytes -= oldest.Value.Cost;
        Evicted++;
        EvictedBytes += oldest.Value.Length;
        if (group.Entries.Count == 0)
        {
            _recency.Remove(group.Recency);
            _topics.Remove(group.Recency.Value);
            EvictedTopics++;
            TopicChanged?.Invoke(group.Recency.Value, false);
        }
    }

    public MqttEvent? Latest(string topic) => _topics.GetValueOrDefault(topic)?.Entries.Last?.Value.Value;
    public int CountFor(string topic) => _topics.GetValueOrDefault(topic)?.Entries.Count ?? 0;

    public IEnumerable<MqttEvent> For(string topic)
    {
        if (!_topics.TryGetValue(topic, out var group)) yield break;
        for (var node = group.Entries.Last; node != null; node = node.Previous) yield return node.Value.Value;
    }

    public void Clear()
    {
        _all.Clear();
        _recency.Clear();
        if (TopicChanged != null)
            foreach (var name in _topics.Keys) TopicChanged(name, false);
        _topics.Clear();
        Bytes = 0;
        Evicted = EvictedTopics = EvictedBytes = 0;
    }
}

internal sealed class OutputBuffer
{
    private readonly Queue<(string Kind, string Line)> _lines = new();
    public IReadOnlyCollection<(string Kind, string Line)> Lines => _lines;
    public long Dropped { get; private set; }
    public int Bytes { get; private set; }

    public string Add(string kind, string line, Action<string, string>? removed = null)
    {
        if (line.Length > MqttLimits.LogLineBytes / 2)
        {
            int length = MqttLimits.LogLineBytes / 2 - 1;
            if (char.IsHighSurrogate(line[length - 1])) length--;
            line = line[..length] + "…";
        }
        while (_lines.Count >= MqttLimits.LogLines || Bytes + line.Length * 2 > MqttLimits.LogBytes)
        {
            var old = _lines.Dequeue();
            Bytes -= old.Line.Length * 2;
            Dropped++;
            removed?.Invoke(old.Kind, old.Line);
        }
        _lines.Enqueue((kind, line));
        Bytes += line.Length * 2;
        return line;
    }
}
