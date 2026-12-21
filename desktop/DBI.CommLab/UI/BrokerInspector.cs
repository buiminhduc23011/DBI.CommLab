using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DBI.CommLab.Mqtt;

namespace DBI.CommLab.UI;

internal partial class BrokerPanel
{
    private sealed record TopicItem(TopicRow Row)
    {
        public string Key => Row.Path;
        public string Label => Row.Segment.Length == 0 ? "(empty)" : PayloadCodec.Visible(Row.Segment, true);
        public string Full => PayloadCodec.Exact(Key);
        public string Arrow => Row.Expanded ? "▼" : "▶";
        public Thickness Indent => new(Row.Depth * 11, 0, 0, 0);
        public Visibility Expandable => Row.Branch ? Visibility.Visible : Visibility.Hidden;
        public FontWeight Weight => Row.Value ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private sealed record HistoryItem(long Sequence, string Description)
    {
        public string Key => "#" + Sequence;
    }

    private IReadOnlyList<TopicRow>? _tree;
    private bool _updating;
    private PayloadMode _mode;
    private (string? Topic, long? Sequence, int Count)? _history;
    private (string? Topic, long? Sequence, long? Pinned, PayloadMode Mode, int Page, bool Previous)? _preview;
    private int _page;

    private void Search(object sender, TextChangedEventArgs args)
    {
        if (SearchHint == null) return;
        _feed.Tree.Search = TopicSearch.Text;
        SearchHint.Visibility = TopicSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshTree();
    }

    private void RefreshTree()
    {
        var rows = _feed.Tree.Visible;
        if (ReferenceEquals(rows, _tree)) return;
        var same = _tree != null && rows.SequenceEqual(_tree);
        _tree = rows;
        if (same) return;
        _updating = true;
        var items = rows.Select(row => new TopicItem(row)).ToArray();
        Topics.ItemsSource = items;
        Topics.SelectedItem = items.FirstOrDefault(x => x.Row.Value && x.Key == _feed.Selected);
        TreeHint.Text = _feed.Tree.Search.Length > 0 ? "No matches" : "No messages";
        TreeHint.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        _updating = false;
    }

    private void TopicSelected(object sender, SelectionChangedEventArgs args)
    {
        if (_updating || Topics.SelectedItem is not TopicItem item) return;
        _feed.Select(item.Key);
        _history = null;
        _page = 0;
        RefreshInspector();
    }

    private void ToggleBranch(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not TopicItem item) return;
        _feed.Tree.Toggle(item.Key);
        RefreshTree();
    }

    private void BranchKey(object sender, KeyEventArgs e)
    {
        if (Topics.SelectedItem is not TopicItem { Row.Branch: true } item ||
            e.Key != (item.Row.Expanded ? Key.Left : Key.Right)) return;
        e.Handled = true;
        _feed.Tree.Toggle(item.Key);
        RefreshTree();
        Topics.SelectedItem = Topics.Items.OfType<TopicItem>().FirstOrDefault(x => x.Key == item.Key);
    }

    private void Follow(object sender, RoutedEventArgs e)
    {
        _feed.Pin(null);
        History.SelectedItem = null;
        ShowPage(0);
    }

    private void HistorySelected(object sender, SelectionChangedEventArgs args)
    {
        if (_updating || History.SelectedItem is not HistoryItem item) return;
        _feed.Pin(item.Sequence);
        ShowPage(0);
    }

    private void Format(PayloadMode mode)
    {
        _mode = mode;
        foreach (var button in _formats)
            button.SetResourceReference(BackgroundProperty, (string)button.Content == mode.ToString() ? "Tint" : "Panel");
        ShowPage(0);
    }

    private void ShowPage(int page)
    {
        _page = page;
        RefreshInspector();
    }

    private void RefreshInspector()
    {
        var topic = _feed.Selected;
        var latest = topic == null ? null : _feed.History.Latest(topic);
        var total = topic == null ? 0 : _feed.History.CountFor(topic);
        if (_history != (topic, latest?.Sequence, total))
        {
            var entries = topic == null ? [] : _feed.History.For(topic).Select(x =>
                new HistoryItem(x.Sequence, $"{x.ReceivedAtUtc:HH:mm:ss.fff}  {x.Length} B  Q{x.Qos}  G{x.Cursor.Generation}")).ToArray();
            _updating = true;
            History.ItemsSource = entries;
            History.SelectedItem = entries.FirstOrDefault(x => x.Sequence == _feed.Pinned);
            HistoryTitle.Text = $"History   {entries.Length}  ·  UTC";
            _updating = false;
            _history = (topic, latest?.Sequence, total);
        }
        var current = _feed.Current;
        bool previous = _feed.PreviousSession;
        if (_preview == (topic, current?.Sequence, _feed.Pinned, _mode, _page, previous)) return;
        if (_preview?.Sequence != current?.Sequence) _page = 0;
        _preview = (topic, current?.Sequence, _feed.Pinned, _mode, _page, previous);
        SelectedTopic.Text = topic == null ? "Select a topic" : PayloadCodec.Visible(topic, true);
        SelectedTopic.ToolTip = topic == null ? null : PayloadCodec.Exact(topic);
        Latest.Content = previous ? "Previous session" : _feed.Pinned != null ? "Back to latest" : "Latest";
        Latest.ToolTip = "Follow the latest message on this topic";
        Latest.SetResourceReference(ForegroundProperty, previous ? "Warning" : "Accent");
        Latest.FontWeight = _feed.Pinned == null ? FontWeights.SemiBold : FontWeights.Normal;
        Latest.SetResourceReference(BackgroundProperty, _feed.Pinned == null ? "Tint" : "Panel");
        Metadata.Text = current == null ? "" :
            $"{current.ReceivedAtUtc:yyyy-MM-dd HH:mm:ss.fff} UTC · G{current.Cursor.Generation} · #{current.Sequence}" +
            (_compact ? "\n" : " · ") +
            $"{current.Length} B · QoS {current.Qos} · Retain {(current.Retain ? "on" : "off")} · DUP {(current.Dup ? "on" : "off")}";
        var preview = current == null ? null : PayloadCodec.View(current, _mode, _page);
        Payload.Text = preview?.Text ?? "";
        FormatError.Text = preview?.Error ?? (topic != null && current == null
            ? "Message expired. Select another row or Latest." : current?.Length == 0 ? "Empty payload · 0 B" : "");
        FormatError.Visibility = FormatError.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Pages.Visibility = preview is { Count: > 1 } ? Visibility.Visible : Visibility.Collapsed;
        if (preview is { Count: > 1 })
        {
            _pageName.Text = $"{preview.Index + 1}/{preview.Count}";
            _prev.IsEnabled = preview.Index > 0;
            _next.IsEnabled = preview.Index + 1 < preview.Count;
        }
    }
}
