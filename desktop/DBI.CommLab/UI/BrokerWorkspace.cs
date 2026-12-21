using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DBI.CommLab.Mqtt;
using DBI.CommLab.UI;
using DBI.CommLab.Workspace;
using static DBI.CommLab.UI.Controls;

namespace DBI.CommLab;

public partial class MainWindow
{
    private sealed class BrokerRuntime(MqttSession session)
    {
        public MqttSession Session { get; } = session;
        public InspectorFeed Feed { get; } = new(session.Inbox);
        public MqttState Previous { get; set; } = MqttState.Disconnected;
        public IReadOnlyList<SubscriptionRestore> Reported { get; set; } = [];
    }

    private readonly MqttSessions _mqtt = new();
    private readonly Dictionary<string, BrokerRuntime> _brokers = [];
    private readonly DispatcherTimer _brokerPoll = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(MqttLimits.RefreshMs) };

    private BrokerProfile? BrokerOf(ViewId? id) => id?.Kind == "mqtt-explorer"
        ? _document?.Brokers.Find(b => b.Id == id.Owner) : null;
    private BrokerProfile? CurrentBroker => BrokerOf(_session?.Layout.Active);
    private bool BrokerOffline(string id) => !_brokers.TryGetValue(id, out var runtime) ||
        runtime.Session.Status is { State: MqttState.Disconnected or MqttState.Faulted, Busy: false };
    private bool AllBrokersOffline => _brokers.Keys.All(BrokerOffline);
    private bool CanEditBroker() => CurrentBroker is { } item && BrokerOffline(item.Id);

    private void InitializeBrokers() => _brokerPoll.Tick += (_, _) => RefreshBrokers();

    private void RefreshBrokers()
    {
        if (_session == null || _closed) return;
        int online = 0, pending = 0;
        bool changed = false;
        foreach (var (id, runtime) in _brokers)
        {
            var status = runtime.Session.Status;
            if (status.State == MqttState.Connected) online++;
            if (status.State is MqttState.Connecting or MqttState.Reconnecting) pending++;
            if (status.State != runtime.Previous)
            {
                changed = true;
                runtime.Previous = status.State;
                if (_document!.Brokers.Find(x => x.Id == id) is { } broker)
                {
                    var key = ViewId.Broker(id);
                    if (_explorerButtons.TryGetValue(key, out var button)) UpdateBrokerButton(button, broker, status.State);
                    Log(status.State is MqttState.Faulted or MqttState.Reconnecting ? "Error" : "MQTT",
                        $"{broker.Name} · {status.State} · {PayloadCodec.Visible(status.Last.Message, true)}");
                }
            }
            var restored = runtime.Session.Restoration;
            if (restored.Count > 0 && !ReferenceEquals(restored, runtime.Reported))
            {
                runtime.Reported = restored;
                foreach (var item in restored)
                    Log(item.Result.Success ? "MQTT" : "Error", PayloadCodec.Visible(
                        $"{runtime.Session.ClientId} · G{item.Generation} · {item.Filter} · {item.Result.Message}", true));
            }
        }
        if (changed)
        {
            PaintActive();
            CommandManager.InvalidateRequerySuggested();
        }
        var summary = _document!.Brokers.Count == 0 ? "" :
            $"MQTT   {online}/{_document.Brokers.Count} online" + (pending > 0 ? $" · {pending} connecting" : "");
        if (BrokerStatus.Text != summary) BrokerStatus.Text = summary;
        foreach (var host in _hosts.Values)
            if (host.Child is BrokerPanel panel) panel.Refresh();
    }

    private async Task ReconcileBrokers()
    {
        foreach (var (id, runtime) in _brokers.ToArray())
        {
            if (_document!.Brokers.Any(x => x.Id == id && runtime.Session.Matches(x))) continue;
            await ForgetBroker(id);
        }
    }

    private async Task ForgetBroker(string id)
    {
        _views.Remove(ViewId.Broker(id));
        if (_brokers.Remove(id)) await _mqtt.RemoveAsync(id);
        if (_brokers.Count == 0) _brokerPoll.Stop();
    }

    private BrokerPanel BrokerView(BrokerProfile profile)
    {
        if (!_brokers.TryGetValue(profile.Id, out var runtime))
            _brokers.Add(profile.Id, runtime = new(_mqtt.Get(profile)));
        _brokerPoll.Start();
        return new BrokerPanel(this, profile, runtime.Session, runtime.Feed, Dirty, Log);
    }

    private void RenderBrokerList()
    {
        var header = new DockPanel { Margin = new Thickness(8, 8, 0, 0) };
        var add = Action("New broker", "ExplorerNewBroker", () => _actions["NewBroker"].Execute(null), "\uE710", true);
        DockPanel.SetDock(add, Dock.Right);
        header.Children.Add(add);
        header.Children.Add(new TextBlock { Text = "MQTT brokers", Style = Controls.Style("Caption") });
        ExplorerItems.Children.Add(header);
        foreach (var broker in _document!.Brokers)
        {
            var key = ViewId.Broker(broker.Id);
            var button = Action(broker.Name, "Open:" + key.AutomationKey, () => OpenView(key), "\uE968");
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            UpdateBrokerButton(button, broker, _brokers.GetValueOrDefault(broker.Id)?.Session.Status.State ?? MqttState.Disconnected);
            _explorerButtons.Add(key, button);
            ExplorerItems.Children.Add(button);
        }
        int online = _brokers.Values.Count(r => r.Session.Status.State == MqttState.Connected);
        BrokerStatus.Text = _document.Brokers.Count == 0 ? "" : $"MQTT   {online}/{_document.Brokers.Count} online";
    }

    private static void UpdateBrokerButton(Button button, BrokerProfile broker, MqttState state)
    {
        button.ToolTip = $"{state} · {BrokerDialogs.Target(broker)}";
        button.SetResourceReference(ForegroundProperty, state switch
        {
            MqttState.Connected => "Positive", MqttState.Faulted => "Error",
            MqttState.Reconnecting or MqttState.Connecting => "Warning", _ => "Ink"
        });
    }

    private async void ConfigureBroker(BrokerProfile? original)
    {
        try
        {
            if (_document == null || original != null && !BrokerOffline(original.Id)) return;
            var profile = BrokerDialogs.Edit(this, original, _document.Brokers);
            if (profile == null || profile == original) return;
            _storageBusy = true;
            IsEnabled = false;
            if (original != null) await ForgetBroker(original.Id);
            _session!.BeforeStructureEdit();
            if (original == null) _document.Brokers.Add(profile);
            else _document.Brokers[_document.Brokers.IndexOf(original)] = profile;
            Dirty();
            Change(() => Layout.Open(ViewId.Broker(profile.Id)));
        }
        catch (Exception ex) { Notify($"Cannot change broker. {ex.Message}", true); }
        finally { _storageBusy = false; IsEnabled = true; RefreshCommands(); }
    }

    private async void DeleteBroker()
    {
        try
        {
            if (CurrentBroker is not { } broker || !BrokerOffline(broker.Id) ||
                !Dialog.Confirm(this, "Delete broker",
                    $"Delete this broker and its saved filters?\n{BrokerDialogs.Target(broker)}\n\nClose the tab to keep these settings.",
                    "Delete")) return;
            _storageBusy = true;
            IsEnabled = false;
            await ForgetBroker(broker.Id);
            _session!.BeforeStructureEdit();
            _document!.Brokers.Remove(broker);
            Dirty();
            Change(() => Layout.Close(ViewId.Broker(broker.Id)));
        }
        catch (Exception ex) { Notify($"Cannot delete broker. {ex.Message}", true); }
        finally { _storageBusy = false; IsEnabled = true; RefreshCommands(); }
    }
}
