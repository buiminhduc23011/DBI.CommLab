using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using DBI.CommLab.Mqtt;
using DBI.CommLab.Workspace;
using static DBI.CommLab.UI.Controls;

namespace DBI.CommLab.UI;

internal partial class BrokerPanel : UserControl
{
    private readonly BrokerProfile _broker;
    private readonly MqttSession _session;
    private readonly InspectorFeed _feed;
    private readonly Action _dirty;
    private readonly Action<string, string> _log;
    private readonly Button _connect, _disconnect, _pause, _publish, _remember, _subscribe, _unsubscribe;
    private readonly List<Button> _formats = [];
    private readonly Stopwatch _sample = Stopwatch.StartNew();
    private readonly TextBlock _pageName = Text("", "Muted", 12);
    private readonly Button _prev, _next;
    private readonly string _suffix;
    private MqttStatus? _status;
    private IReadOnlyList<ActiveSubscription> _active = [];
    private long _sampleCount;
    private string _rate = "— msg/s";
    private bool _compact, _operating;

    public BrokerPanel(Window owner, BrokerProfile broker, MqttSession session, InspectorFeed feed,
        Action dirty, Action<string, string> log)
    {
        _broker = broker;
        _session = session;
        _feed = feed;
        _dirty = dirty;
        _log = log;
        _suffix = ":" + ViewId.Broker(broker.Id).AutomationKey;
        InitializeComponent();
        this.Id("View" + _suffix, broker.Name);
        foreach (var view in new FrameworkElement[] { BrokerState, Endpoint, Filter, FilterQos, ActiveFilters, ShowFilters,
            Result, TopicSearch, Topics, SelectedTopic, Metadata, Latest, Payload, FormatError, History, Counters, Loss })
            view.Id(view.Name + _suffix);
        Button Add(Panel bar, string label, string id, Action click, string? icon = null)
        {
            var button = Action(label, id + _suffix, click, icon, icon != null);
            button.Padding = new Thickness(6, 0, 6, 0);
            button.MinHeight = 24;
            bar.Children.Add(button);
            return button;
        }

        _connect = Add(ActionBar, "Connect", "Connect", () => Execute(() => BrokerDialogs.Connect(owner, broker, session)));
        _disconnect = Add(ActionBar, "Disconnect", "Disconnect", Disconnect);
        _pause = Add(ActionBar, "Pause", "Pause", Pause);
        _publish = Add(ActionBar, "Publish…", "Publish", () =>
            Execute(() => BrokerDialogs.Publish(owner, broker, session, _feed.Current?.Topic)));
        _publish.SetResourceReference(ForegroundProperty, "Accent");
        _publish.FontWeight = FontWeights.SemiBold;
        Add(ActionBar, "Clear history", "ClearHistory", () => { feed.Clear(); Refresh(); }, "\uE74D");
        _subscribe = Add(FilterActions, "Subscribe", "Subscribe", () =>
            Execute(() => session.SubscribeAsync(new(Filter.Text, FilterQos.SelectedIndex), CancellationToken.None)));
        _unsubscribe = Add(FilterActions, "Unsubscribe", "Unsubscribe", () =>
            Execute(() => session.UnsubscribeAsync(Filter.Text, CancellationToken.None)));
        _remember = Add(FilterActions, "Remember filter", "RememberFilter", Remember, "\uE734");
        FilterQos.ItemsSource = new[] { "0", "1", "2" };
        FilterQos.SelectedIndex = 1;
        FilterQos.SelectionChanged += (_, _) => UpdateFilterButtons();

        foreach (var format in Enum.GetValues<PayloadMode>())
        {
            var item = Add(Formats, format.ToString(), format.ToString(), () => Format(format));
            item.FontSize = 12;
            _formats.Add(item);
        }
        _prev = Add(Pages, "Previous page", "Previous", () => ShowPage(_page - 1), "\uE76B");
        Pages.Children.Add(_pageName);
        _next = Add(Pages, "Next page", "Next", () => ShowPage(_page + 1), "\uE76C");
        _prev.Padding = _next.Padding = new Thickness(2, 0, 2, 0);
        Endpoint.Text = broker.Endpoint;
        TopicSearch.Text = feed.Tree.Search;
        _sampleCount = session.Inbox.Stats.Received;
        Format(PayloadMode.Text);
        Refresh();
    }

    private void Adapt(object sender, SizeChangedEventArgs args)
    {
        _compact = ContentArea.ActualWidth < 620;
        DockPanel.SetDock(BrokerState, _compact ? Dock.Top : Dock.Left);
        _disconnect.Padding = _compact ? new Thickness(3, 0, 3, 0) : new Thickness(6, 0, 6, 0);
        _preview = null;
        RefreshInspector();
        ShowFilters.MaxWidth = ContentArea.ActualWidth * .44;
        _unsubscribe.Content = _compact ? Glyph("\uE738") : "Unsubscribe";
        _unsubscribe.ToolTip = "Unsubscribe from this filter";
        _subscribe.Padding = _compact ? new Thickness(4, 0, 4, 0) : new Thickness(10, 0, 10, 0);
        SetPause();
    }

    private void SetPause()
    {
        string label = _feed.Paused ? "Resume" : "Pause";
        _pause.Content = _compact ? Glyph(_feed.Paused ? "\uE768" : "\uE769") : label;
        _pause.ToolTip = label;
        _pause.Id("Pause" + _suffix, label);
        _pause.SetResourceReference(BackgroundProperty, _feed.Paused ? "Tint" : "Panel");
    }

    private void Pause()
    {
        _feed.Paused = !_feed.Paused;
        SetPause();
        Refresh();
    }

    private async void Execute(Func<Task<MqttResult>?> begin)
    {
        if (_operating) return;
        _operating = true;
        try
        {
            var work = begin();
            if (work == null) return;
            Refresh();
            var result = await work;
            Refresh();
            Report(result.Message, !result.Success, result.Code != MqttCode.Connected);
        }
        catch (Exception) { Report("Operation stopped. Check the broker and verify its state.", true); }
        finally { _operating = false; UpdateFilterButtons(); }
    }

    private async void Disconnect()
    {
        try { await _session.DisconnectAsync(); Refresh(); }
        catch (Exception) { Report("Could not close the MQTT session.", true); }
    }

    private void Report(string message, bool error, bool log = true)
    {
        Result.Text = PayloadCodec.Visible(message, true);
        Result.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Muted");
        if (log) _log(error ? "Error" : "MQTT", $"{_broker.Name} · {Result.Text}");
    }

    private void Remember()
    {
        var filter = Filter.Text;
        if (TopicRules.FilterError(filter, _broker.Version) is { } invalid)
        {
            Report(invalid, true);
            return;
        }
        var subscription = new Subscription(filter, FilterQos.SelectedIndex);
        bool remove = _broker.Filters.Contains(subscription);
        _broker.Filters.RemoveAll(x => x.Filter == filter);
        if (!remove) _broker.Filters.Add(subscription);
        _dirty();
        UpdateFilterButtons();
        Report(remove ? "Removed suggestion." : "Filter added. Save to keep it.", false);
    }

    private void FilterChanged(object sender, TextChangedEventArgs e)
    {
        if (FilterHint == null) return;
        FilterHint.Visibility = Filter.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateFilterButtons();
    }

    private void UpdateFilterButtons()
    {
        if (_remember == null) return;
        var state = _session.Status;
        bool canSend = !_operating && !state.Busy && state.State == MqttState.Connected;
        _publish.IsEnabled = canSend;
        _subscribe.IsEnabled = canSend && Filter.Text.Length > 0;
        _unsubscribe.IsEnabled = canSend && _active.Any(s => s.Filter == Filter.Text);
        _remember.IsEnabled = Filter.Text.Length > 0;
        bool saved = _broker.Filters.Contains(new(Filter.Text, FilterQos.SelectedIndex));
        var title = saved ? "Forget saved filter" : "Remember filter";
        if (_remember.ToolTip as string != title || _remember.Content == null)
        {
            _remember.ToolTip = title;
            AutomationProperties.SetName(_remember, title);
            _remember.Content = Glyph(saved ? "\uE735" : "\uE734");
        }
    }

    private void OpenFilters(object sender, RoutedEventArgs e)
    {
        var popup = new ContextMenu { PlacementTarget = ShowFilters, Placement = PlacementMode.Bottom };
        void Add(string filter, int qos, string prefix)
        {
            var label = PayloadCodec.Visible(filter, true);
            var item = new MenuItem { Header = Text($"{prefix}   {label}"), ToolTip = label, MaxWidth = 560 };
            item.Click += (_, _) => { Filter.Text = filter; FilterQos.SelectedIndex = qos; };
            popup.Items.Add(item);
        }
        foreach (var s in _active) Add(s.Filter, s.Requested, $"Active · QoS {s.Granted}");
        foreach (var s in _broker.Filters) Add(s.Filter, s.Qos, $"Saved · QoS {s.Qos}");
        foreach (var x in _session.Restoration.Where(x => !x.Result.Success))
            popup.Items.Add(new MenuItem { IsEnabled = false, Header = Text(PayloadCodec.Visible(
                $"G{x.Generation} · {x.Filter} · {x.Result.Message}", true), "Error") });
        if (popup.Items.Count == 0)
            popup.Items.Add(new MenuItem { Header = "No active or saved filters", IsEnabled = false });
        popup.IsOpen = true;
    }

    public void Refresh()
    {
        var status = _session.Status;
        if (_status != status)
        {
            bool offline = status.State is MqttState.Disconnected or MqttState.Faulted;
            BrokerState.Text = status.State.ToString();
            BrokerState.SetResourceReference(TextBlock.ForegroundProperty, status.State switch
            {
                MqttState.Connected => "Positive", MqttState.Faulted => "Error",
                MqttState.Disconnected => "Muted", _ => "Warning"
            });
            _connect.Visibility = offline ? Visibility.Visible : Visibility.Collapsed;
            _disconnect.Visibility = offline ? Visibility.Collapsed : Visibility.Visible;
            _disconnect.IsEnabled = status.State != MqttState.Disconnecting;
            if (_status?.Last != status.Last || _status?.State != status.State)
            {
                Result.Text = PayloadCodec.Visible(status.Last.Message, true);
                Result.SetResourceReference(TextBlock.ForegroundProperty,
                    !status.Last.Success && status.Last.Code != MqttCode.Offline ? "Error" : "Muted");
            }
            _status = status;
            UpdateFilterButtons();
        }

        var active = _session.Active;
        if (_active.Count == 0 && ActiveFilters.Text.Length == 0 || !_active.SequenceEqual(active))
        {
            _active = active;
            ActiveFilters.Text = active.Count == 0 ? "Filters  ▾" : $"{active.Count} ▾  " +
                string.Join(" · ", active.Select(x => $"{PayloadCodec.Visible(x.Filter, true)}  Q{x.Granted}"));
            UpdateFilterButtons();
        }

        _feed.RefreshVisible();
        RefreshTree();
        RefreshInspector();
        var stats = _session.Inbox.Stats;
        var elapsed = _sample.Elapsed.TotalSeconds;
        if (elapsed >= 1)
        {
            _rate = $"{(stats.Received - _sampleCount) / elapsed:F1} msg/s ({elapsed:F1} s)";
            _sampleCount = stats.Received;
            _sample.Restart();
        }
        var history = _feed.History;
        var counts = (_feed.Paused ? "Paused · " : "") + $"G{status.Generation} · " +
            $"{history.Topics.Count} {(history.Topics.Count == 1 ? "topic" : "topics")} · RX {stats.Received} · TX {status.Sent} · {_rate}";
        var loss = $"Backlog {_feed.Backlog} · Gap {_feed.Gaps} · Wire gaps {status.WireGaps} · Evicted {history.Evicted}" +
            $" · Oversize {stats.Oversize} · Resets {_feed.Resets}";
        if (Counters.Text != counts)
        {
            Counters.Text = counts;
            Counters.ToolTip = $"RX {stats.Received} messages · {stats.ReceivedBytes} B, TX {status.Sent} messages · {status.SentBytes} B";
        }
        if (Loss.Text != loss)
        {
            Loss.Text = loss;
            Loss.ToolTip = $"{loss}\nHistory evicted {history.EvictedBytes} B including {history.EvictedTopics} topics" +
                $"\nInbox evicted {stats.Evicted} messages · {stats.EvictedPayloadBytes} B, oversize {stats.OversizeBytes} B";
            Loss.SetResourceReference(TextBlock.ForegroundProperty, _feed.Gaps > 0 || status.WireGaps > 0 ||
                stats.Oversize > 0 ? "Warning" : "Muted");
        }
    }
}
