namespace DBI.CommLab.Mqtt;

// Owned by the dispatcher. A hidden tab keeps its own cursor, selection and pause state.
internal sealed class InspectorFeed
{
    private readonly MqttInbox _inbox;
    private MqttCursor _cursor;
    public MqttHistory History { get; } = new();
    public TopicTree Tree { get; } = new();
    public bool Paused { get; set; }
    public string? Selected { get; private set; }
    public long? Pinned { get; private set; }
    public long Gaps { get; private set; }
    private long _resetBaseline;
    public long Resets => _inbox.Position.Resets - _resetBaseline;
    public long Backlog => _inbox.Tail.Sequence - _cursor.Sequence;
    public MqttEvent? Current => Selected == null ? null : Pinned == null ? History.Latest(Selected) :
        History.For(Selected).FirstOrDefault(x => x.Sequence == Pinned);
    public bool PreviousSession => Current is { } item && item.Cursor.Generation != _inbox.Tail.Generation;

    public InspectorFeed(MqttInbox inbox)
    {
        _inbox = inbox;
        History.TopicChanged += Tree.Update;
    }

    public void Drain()
    {
        if (Paused || _cursor == _inbox.Tail) return;
        var batch = _inbox.Read(_cursor);
        Gaps += batch.Missing;
        foreach (var message in batch.Items) History.Add(message);
        _cursor = batch.Next;
    }

    public void RefreshVisible()
    {
        if (Paused) return;
        var tail = _inbox.Tail;
        if (_cursor == tail) return;
        // After a slow frame, catch up to the initial snapshot before rendering once.
        // Even under sustained ingress, never chase the writer past one ring of batches.
        for (int n = 0; n < MqttLimits.Events; n += MqttLimits.BatchCount)
        {
            Drain();
            if (_cursor.Sequence >= tail.Sequence) break;
        }
    }

    public void Select(string topic)
    {
        Selected = History.Latest(topic) == null ? null : topic;
        Pinned = null;
    }

    public void Pin(long? sequence) => Pinned = sequence;

    public void Clear()
    {
        (_cursor, _resetBaseline) = _inbox.Position;
        History.Clear();
        Gaps = 0;
        Selected = null;
        Pinned = null;
    }
}

internal sealed record TopicRow(string Path, string Segment, int Depth, bool Branch, bool Expanded, bool Value);

internal sealed class TopicTree
{
    // A legal 65535-byte topic may consist entirely of slashes. Keep the suffix as one
    // exact label at the eighth level. Never recurse once per slash or allocate all prefixes.
    private const int MaxDepth = 8;
    private sealed class Node(string path, string segment)
    {
        public readonly string Path = path, Segment = segment;
        public readonly SortedDictionary<string, Node> Children = new(StringComparer.Ordinal);
        public bool Value, Expanded = true;
    }

    private readonly Node _root = new("", "");
    private readonly Dictionary<string, Node> _index = new(StringComparer.Ordinal);
    private List<TopicRow>? _rows;
    private string _search = "";
    public string Search
    {
        get => _search;
        set { if (_search != value) { _search = value; _rows = null; } }
    }

    public IReadOnlyList<TopicRow> Visible
    {
        get
        {
            if (_rows == null)
            {
                _rows = [];
                Collect(_root, 0);
            }
            return _rows;
        }
    }

    public void Update(string path, bool added)
    {
        UpdateChild(_root, path, 0, 0, added);
        _rows = null;
    }

    private void UpdateChild(Node parent, string path, int offset, int depth, bool added)
    {
        int end = depth == MaxDepth - 1 ? -1 : path.IndexOf('/', offset);
        string key = end == -1 ? path[offset..] : path[offset..end];
        if (!parent.Children.TryGetValue(key, out var child))
        {
            if (!added) return;
            child = new(end == -1 ? path : path[..end], key);
            parent.Children.Add(key, child);
            _index.Add(child.Path, child);
        }
        if (end == -1) child.Value = added;
        else UpdateChild(child, path, end + 1, depth + 1, added);
        if (!added && !child.Value && child.Children.Count == 0)
        {
            parent.Children.Remove(key);
            _index.Remove(child.Path);
        }
    }

    public void Toggle(string path)
    {
        if (Search.Length != 0 || !_index.TryGetValue(path, out var node) || node.Children.Count == 0) return;
        node.Expanded = !node.Expanded;
        _rows = null;
    }

    private void Collect(Node parent, int depth)
    {
        foreach (var node in parent.Children.Values)
        {
            bool branch = node.Children.Count > 0;
            if (Search.Length > 0)
            {
                if (node.Value && node.Path.Contains(Search, StringComparison.OrdinalIgnoreCase))
                    _rows!.Add(new(node.Path, node.Path, 0, false, false, true));
                if (branch) Collect(node, depth + 1);
            }
            else
            {
                _rows!.Add(new(node.Path, node.Segment, depth, branch, node.Expanded, node.Value));
                if (branch && node.Expanded) Collect(node, depth + 1);
            }
        }
    }
}
