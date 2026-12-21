using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DBI.CommLab.Models;
using DBI.CommLab.UI;
using DBI.CommLab.Workspace;
using static DBI.CommLab.UI.Controls;

namespace DBI.CommLab;

public partial class MainWindow
{
    private PlcProfile? OwnerOf(ViewId? id) => id?.Kind == "watch-table"
        ? _document?.Profiles.Find(p => p.Id == id.Owner) : null;

    private WatchTable? TableOf(ViewId? id) => OwnerOf(id)?.WatchTables.Find(t => t.Id == id!.TableId);
    private WatchTable? CurrentTable => TableOf(_session?.Layout.Active);

    private EditDecision Decide()
    {
        var dialog = new Dialog(this, "Unsaved changes", "Save workspace changes before continuing?", "Save", "Discard");
        dialog.ShowDialog();
        return dialog.Choice switch
        {
            "Accept" => EditDecision.Save,
            "Discard" => EditDecision.Discard,
            _ => EditDecision.Cancel
        };
    }

    private void Dirty()
    {
        _session!.Dirty = true;
        RefreshCommands();
    }

    private void RefreshCommands()
    {
        SaveState.Text = _session?.Dirty == true ? "●  Unsaved changes" : "";
        ActiveProfile.Text = _session?.ActiveProfile?.Name ?? "No active PLC";
        ActiveProfile.ToolTip = ActiveProfile.Text;
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task<bool> SaveDataAsync()
    {
        _storageBusy = true;
        IsEnabled = false;
        _layoutSave.Stop();
        try
        {
            if (_session!.Dirty || _document!.Revision != null) await _session.SaveAsync();
            RefreshCommands();
            LayoutChanged();
            if (!FlushLayout()) return false;
            Log("Workspace", "Saved changes.");
            return true;
        }
        catch (Exception error)
        {
            Notify($"Save failed. The original file was preserved. {error.Message}", true);
            return false;
        }
        finally { _storageBusy = false; IsEnabled = true; RefreshCommands(); }
    }

    private void NewProfile()
    {
        var name = Dialog.Prompt(this, "New PLC", "Create an offline Modbus TCP profile.", "PLC " + (_document!.Profiles.Count + 1));
        if (name == null) return;
        var profile = new PlcProfile { Name = name, WatchTables = [new()] };
        _session!.BeforeStructureEdit();
        _document.Profiles.Add(profile);
        Layout.ActiveProfileId ??= profile.Id;
        Dirty();
        Change(() => Layout.Open(ViewId.Watch(profile.Id, profile.WatchTables[0].Id)));
    }

    private async void Activate(string id)
    {
        if (_session == null || _session.Changing || !FinishEditing()) return;
        try
        {
            if (id != Layout.ActiveProfileId)
            {
                if (!FlushLayout()) return;
                IsEnabled = false;
                if (!await _session.ActivateAsync(id, Decide, () => _plc.DisconnectAsync())) return;
                _views.Clear();
                Log("Workspace", $"Activated {_session.ActiveProfile?.Name} offline.");
            }
            var first = _session.ActiveProfile?.WatchTables.FirstOrDefault();
            if (first != null) Layout.Open(ViewId.Watch(id, first.Id));
            Change(() => { });
        }
        catch (Exception error) { Notify($"Cannot activate profile. {error.Message}", true); }
        finally { IsEnabled = true; RefreshCommands(); }
    }

    private void NewTable()
    {
        if (_session?.ActiveProfile is not { } p) return;
        var name = Dialog.Prompt(this, "New table", "Add a watch table to " + p.Name, "Watch Table " + (p.WatchTables.Count + 1));
        if (name == null) return;
        var table = new WatchTable { Name = name };
        _session.BeforeStructureEdit();
        p.WatchTables.Add(table);
        Dirty();
        Change(() => Layout.Open(ViewId.Watch(p.Id, table.Id)));
    }

    private void RenameTable()
    {
        if (CurrentTable is not { } table) return;
        var name = Dialog.Prompt(this, "Rename table", $"Change the table name in {OwnerOf(Layout.Active)!.Name}.", table.Name);
        if (name == null || name == table.Name) return;
        table.Name = name;
        Dirty();
        Render();
    }

    private void DeleteTable()
    {
        if (Layout.Active is not { } id || TableOf(id) is not { } table) return;
        var profile = OwnerOf(id)!;
        var index = profile.WatchTables.IndexOf(table) + 1;
        if (!Dialog.Confirm(this, "Delete table",
            $"Delete table #{index} “{table.Name}” from {profile.Name} and remove its {table.Registers.Count} tags?\n\nTo hide the view and keep its data, use Close tab.", "Delete")) return;
        _session!.BeforeStructureEdit();
        profile.WatchTables.Remove(table);
        _views.Remove(id);
        Dirty();
        CloseView(id);
        Log("Workspace", $"Deleted table {table.Name} from {profile.Name}.");
    }

    private void Change(Action change)
    {
        change();
        Render();
        LayoutChanged();
        if (Layout.Active is { } id && _tabs.TryGetValue(id, out var selected)) selected.Focus();
    }

    private void OpenView(ViewId id)
    {
        if (!FinishEditing()) return;
        if (_tabs.ContainsKey(id)) SelectView(() => Layout.Open(id));
        else Change(() => Layout.Open(id));
    }

    private void SelectView(Action select)
    {
        select();
        foreach (var (group, host) in _hosts)
        {
            var selected = group.Selected!;
            if (!_views.TryGetValue(selected, out var body)) _views[selected] = body = CreateView(selected);
            if (host.Child != body) host.Child = body;
        }
        PaintActive();
        RefreshCommands();
        LayoutChanged();
        if (Layout.Active is { } id && _tabs.TryGetValue(id, out var selectedTab))
        {
            selectedTab.Focus();
            selectedTab.BringIntoView();
        }
    }

    private void CloseView(ViewId id)
    {
        if (!FinishEditing()) return;
        _views.Remove(id);
        Change(() => Layout.Close(id));
    }
}
