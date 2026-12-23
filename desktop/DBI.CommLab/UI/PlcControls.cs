using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DBI.CommLab.Models;
using DBI.CommLab.Runtime;
using DBI.CommLab.UI;
using DBI.CommLab.Workspace;
using static DBI.CommLab.UI.Controls;

namespace DBI.CommLab;

public partial class MainWindow
{
    private readonly DispatcherTimer _poll = new(DispatcherPriority.Background);
    private string? _lastPlcError;
    private long _lastDiscarded;
    private bool PlcOffline => _plc.State == PlcState.Offline && _plc.Profile == null && !_plc.Writing;

    private void InitializePlc()
    {
        _plc.Updated += RefreshPlc;
        _poll.Tick += async (_, _) => await _plc.PollAsync();
    }

    private void RefreshPlc()
    {
        var state = _plc.State.ToString();
        if (_plc.State == PlcState.Offline) _poll.Stop();
        if (_plc.Discarded != _lastDiscarded)
        {
            _lastDiscarded = _plc.Discarded;
            Log("PLC", $"Ignored late results · {_lastDiscarded}");
        }
        if (PlcStatus.Text != state)
        {
            PlcStatus.Text = state;
            Log("PLC", $"{_plc.Profile?.Name ?? ActiveProfile.Text} · {state}");
        }
        Metrics.Text = _plc.Cycles == 0 ? "" : $"Last cycle  {_plc.LastCycleMs:F1} ms     Requests  {_plc.Requests}     " +
            $"Skipped  {_plc.Skipped}     Errors  {_plc.Errors}";
        Metrics.ToolTip = "Last sample duration, including driver and app processing. Requests are reported by the driver.";
        if (_lastPlcError != _plc.LastError)
        {
            _lastPlcError = _plc.LastError;
            if (_lastPlcError != null) Log("Error", "PLC · " + _lastPlcError);
            else if (_plc.Cycles > 0) Log("PLC", "Read resumed.");
        }
        foreach (var view in _hosts.Values.Select(h => h.Child).OfType<WatchView>()) view.Refresh();
        CommandManager.InvalidateRequerySuggested();
    }

    private async void StartPlc()
    {
        if (!PlcOffline || _session?.ActiveProfile is not { } profile) return;
        try
        {
            _poll.Interval = TimeSpan.FromMilliseconds(profile.PollIntervalMs);
            var start = _plc.StartAsync(profile);
            _poll.Start();
            await start;
            if (_plc.State == PlcState.Connected)
                Log("Traffic", $"PLC · {profile.Name} · polling every {profile.PollIntervalMs} ms");
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (_plc.State == PlcState.Offline) _poll.Stop();
            Notify("Cannot start PLC. " + error.Message, true);
        }
        finally { RefreshPlc(); }
    }

    private Task DisconnectPlc()
    {
        _poll.Stop();
        return _plc.StopAsync();
    }

    private async void StopPlc()
    {
        try { await DisconnectPlc(); }
        catch (Exception error) { Notify("Cannot close PLC cleanly. " + error.Message, true); }
    }

    private static ComboBox Choice(IEnumerable<string> options, string selected) =>
        new() { ItemsSource = options, SelectedItem = selected, MinHeight = 30 };

    private static int Number(TextBox input) =>
        int.TryParse(input.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1;

    private bool Configure(PlcProfile profile, bool create)
    {
        var dialog = new Dialog(this, create ? "New PLC" : "PLC settings", create
            ? "Create an offline PLC profile." : "Changes apply on the next Start. Check the selected PLC before connecting.",
            create ? "Create" : "Apply");
        var name = dialog.Input("Name", "PlcName", profile.Name, true);
        var protocol = dialog.Field("Protocol", "PlcProtocol", Choice(PlcProfile.Protocols, profile.Protocol));
        var host = dialog.Input("IPv4 address", "PlcHost", profile.Host);
        var port = dialog.Input("Port", "PlcPort", profile.Port.ToString());
        var interval = dialog.Input("Poll interval (ms)", "PlcInterval", profile.PollIntervalMs.ToString());
        var unit = dialog.Input("Station ID", "PlcUnit", (profile.StationId ?? 1).ToString());
        var rack = dialog.Input("Rack", "PlcRack", (profile.Rack ?? 0).ToString());
        var slot = dialog.Input("Slot", "PlcSlot", (profile.Slot ?? 1).ToString());
        var network = dialog.Input("Network number", "PlcNetwork", (profile.NetworkNo ?? 0).ToString());
        var station = dialog.Input("Station number", "PlcStation", (profile.StationNo ?? 255).ToString());
        string Protocol() => (string)protocol.SelectedItem;
        void Routes(bool change)
        {
            var s7 = Protocol().StartsWith("Siemens", StringComparison.Ordinal);
            var mc = Protocol().StartsWith("Mitsubishi", StringComparison.Ordinal);
            if (change) port.Text = s7 ? "102" : mc ? "5007" : "502";
            foreach (var field in new[] { unit, rack, slot, network, station })
            {
                var show = field == unit ? !s7 && !mc : field == rack || field == slot ? s7 : mc;
                dialog.Fields.Children[dialog.Fields.Children.IndexOf(field) - 1].Visibility =
                    field.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        Routes(false);
        protocol.SelectionChanged += (_, _) => Routes(true);
        PlcProfile? draft = null;
        dialog.Validate = () =>
        {
            draft = new PlcProfile
            {
                Id = profile.Id, Name = name.Text.Trim(), Host = host.Text.Trim(), Port = Number(port),
                Protocol = Protocol(), PollIntervalMs = Number(interval),
                StationId = unit.IsVisible ? Number(unit) : profile.StationId,
                Rack = rack.IsVisible ? Number(rack) : profile.Rack, Slot = slot.IsVisible ? Number(slot) : profile.Slot,
                NetworkNo = network.IsVisible ? Number(network) : profile.NetworkNo,
                StationNo = station.IsVisible ? Number(station) : profile.StationNo
            };
            if (PlcRules.ProfileError(draft) is { } error) return error;
            if (draft.Protocol != profile.Protocol)
            {
                foreach (var row in profile.WatchTables.SelectMany(t => t.Registers))
                    if (PlcRules.AddressError(draft.Protocol, row.Address, row.DataType) is { } reason)
                        return $"Tag {row.TagName} ({row.Address}) is incompatible. {reason} Create another profile to keep it.";
            }
            return null;
        };
        if (dialog.ShowDialog() != true || draft == null) return false;
        bool retarget = draft.Protocol != profile.Protocol || draft.Host != profile.Host || draft.Port != profile.Port ||
            (profile.StationId ?? 1) != (draft.StationId ?? 1) || (profile.Rack ?? 0) != (draft.Rack ?? 0) ||
            (profile.Slot ?? 1) != (draft.Slot ?? 1) || (profile.NetworkNo ?? 0) != (draft.NetworkNo ?? 0) ||
            (profile.StationNo ?? 255) != (draft.StationNo ?? 255);
        if (retarget && profile.WatchTables.Any(t => t.Registers.Count > 0) &&
            !Dialog.Confirm(this, "Change PLC target",
                $"Point the existing tables to {draft.Protocol} · {PlcRules.Endpoint(PlcRules.Connection(draft))}?\n\n" +
                "Tags will keep their addresses. Last samples from the previous device will be cleared. The profile will stay offline.",
                "Apply")) return false;
        profile.Name = draft.Name;
        profile.Protocol = draft.Protocol;
        profile.Host = draft.Host;
        profile.Port = draft.Port;
        profile.PollIntervalMs = draft.PollIntervalMs;
        profile.StationId = draft.StationId;
        profile.Rack = draft.Rack;
        profile.Slot = draft.Slot;
        profile.NetworkNo = draft.NetworkNo;
        profile.StationNo = draft.StationNo;
        if (retarget)
            foreach (var row in profile.WatchTables.SelectMany(t => t.Registers)) ResetSample(row);
        return true;
    }

    private void EditProfile()
    {
        if (_session?.ActiveProfile is not { } p || !PlcOffline || !Configure(p, false)) return;
        foreach (var id in _views.Keys.Where(id => OwnerOf(id) == p).ToArray()) _views.Remove(id);
        Dirty();
        Render();
    }

    private void DeleteProfile()
    {
        if (_session?.ActiveProfile is not { } profile || !PlcOffline) return;
        if (!Dialog.Confirm(this, "Delete PLC",
            $"Remove {profile.Name} · {profile.Protocol} · {profile.Host}:{profile.Port} and {profile.WatchTables.Count} watch tables?\n\n" +
            "Save the workspace to commit this deletion.", "Delete")) return;
        _session.BeforeStructureEdit();
        foreach (var id in Layout.All.Where(id => OwnerOf(id) == profile).ToArray())
        {
            _views.Remove(id);
            Layout.Close(id);
        }
        _document!.Profiles.Remove(profile);
        Layout.ActiveProfileId = _document.Profiles.FirstOrDefault()?.Id;
        Dirty();
        Change(() => { });
    }

    private static void ResetSample(Register row)
    {
        row.Value = "";
        row.Quality = "N/A";
        row.LastUpdate = "-";
    }

    private async void Write(PlcProfile profile, Register row)
    {
        if (!FinishEditing() || !_plc.CanWrite(profile, row)) return;
        var dialog = new Dialog(this, "Write value", $"{profile.Name} · {row.TagName} · {row.Address} · {row.DataType}", "Review");
        var input = dialog.Input("New value", "WriteValue", "", true);
        dialog.Validate = () => PlcRules.ValueError(row.DataType, input.Text);
        if (dialog.ShowDialog() != true) return;
        try
        {
            var pending = _plc.Prepare(profile, row, input.Text);
            if (!Dialog.Confirm(this, "Confirm PLC write", "Send one write to this target?\n\n" + pending.Summary, "Write once"))
            {
                _plc.Cancel(pending);
                return;
            }
            var result = await _plc.ConfirmAsync(pending);
            string text = result switch
            {
                WriteOutcome.Blocked => "Write blocked. Check the connection, target and permissions.",
                WriteOutcome.Unknown => "Write outcome unknown. No retry. Check the PLC value before any further write.",
                WriteOutcome.Acknowledged => "Write acknowledged. Readback unavailable.",
                _ => $"Readback · {row.Value}"
            };
            if (result == WriteOutcome.ReadBack) Log("Traffic", $"PLC · {profile.Name} · {row.Address} · {text}");
            else Notify(text, true);
        }
        catch (Exception error) { Notify(error.Message, true); }
    }
}
