using DBI.CommLab.Models;
using DBI.CommLab.Storage;
using System.Windows.Input;

namespace DBI.CommLab.Workspace;

public enum EditDecision { Cancel, Save, Discard }

public static class WorkspaceShortcut
{
    public static string? Resolve(Key key, ModifierKeys modifiers) => (key, modifiers) switch
    {
        (Key.S, ModifierKeys.Control) => "Save",
        (Key.W, ModifierKeys.Control) => "CloseTab",
        (Key.Tab, ModifierKeys.Control) => "Next",
        (Key.Tab, ModifierKeys.Control | ModifierKeys.Shift) => "Previous",
        _ => null
    };
}

public sealed class WorkspaceSession
{
    private readonly WorkspaceStore _store;
    public WorkspaceDocument Document { get; private set; }
    public WorkspaceLayout Layout { get; private set; }
    public PlcProfile? ActiveProfile => Document.Profiles.Find(p => p.Id == Layout.ActiveProfileId);
    public bool Dirty { get; set; }
    public bool LayoutDamaged { get; private set; }
    public string? Warning { get; private set; }
    public bool Changing { get; private set; }
    public bool LayoutPending { get; private set; }
    private WorkspaceLayout? _beforeStructureEdit;

    public WorkspaceSession(WorkspaceStore store)
    {
        _store = store;
        Document = store.Load();
        (Layout, Warning, LayoutDamaged) = store.LoadLayout(Document);
    }

    public async Task SaveAsync()
    {
        await _store.SaveAsync(Document);
        Dirty = false;
        if (_beforeStructureEdit != null) MarkLayoutChanged();
        _beforeStructureEdit = null;
    }

    public void BeforeStructureEdit()
    {
        _beforeStructureEdit ??= Layout.Snapshot();
        Dirty = true;
    }

    public void MarkLayoutChanged() => LayoutPending = !LayoutDamaged;

    public void DiscardLayoutChanges()
    {
        if (_beforeStructureEdit == null) return;
        _beforeStructureEdit.CopyPanelsFrom(Layout);
        Layout = _beforeStructureEdit;
        _beforeStructureEdit = null;
        MarkLayoutChanged();
    }

    public void ResetLayout()
    {
        if (LayoutDamaged && Layout.DamagedRevision == null)
            throw new InvalidOperationException("Reopen after restoring access to the layout file.");
        var fresh = WorkspaceLayout.Default(Document, Layout.ActiveProfileId);
        var committed = _beforeStructureEdit == null ? fresh :
            WorkspaceLayout.Default(_store.Load(), _beforeStructureEdit.ActiveProfileId);
        committed.Dark = fresh.Dark = Layout.Dark;
        committed.Revision = Layout.Revision;
        committed.DamagedRevision = Layout.DamagedRevision;
        _store.SaveLayout(committed, reset: LayoutDamaged);
        fresh.Revision = committed.Revision;
        if (_beforeStructureEdit != null) _beforeStructureEdit = committed;
        Layout = fresh;
        Warning = null;
        LayoutDamaged = false;
        LayoutPending = false;
    }

    public void PersistLayout()
    {
        if (LayoutDamaged) return;
        var committed = _beforeStructureEdit ?? Layout;
        committed.CopyPanelsFrom(Layout);
        _store.SaveLayout(committed);
        Layout.Revision = committed.Revision;
        LayoutPending = false;
    }

    // Await disconnection while the original profile, document and runtime still agree.
    public async Task<bool> ActivateAsync(string id, Func<EditDecision> decide, Func<Task> disconnect)
    {
        if (Changing) return false;
        if (id == Layout.ActiveProfileId) return true;
        if (!Document.Profiles.Any(p => p.Id == id)) return false;
        Changing = true;
        try
        {
            var candidate = Document;
            if (Dirty)
            {
                var decision = decide();
                if (decision == EditDecision.Cancel) return false;
                if (decision == EditDecision.Save) await SaveAsync();
                else if (decision == EditDecision.Discard) candidate = await Task.Run(_store.Load);
                else return false;
            }
            if (!candidate.Profiles.Any(p => p.Id == id))
                throw new InvalidOperationException("The selected profile has not been saved. Save changes before activating it.");
            await disconnect();
            if (candidate != Document) DiscardLayoutChanges();
            Document = candidate;
            Dirty = false;
            Layout.ActiveProfileId = id;
            Layout.Reconcile(Document);
            MarkLayoutChanged();
            return true;
        }
        finally { Changing = false; }
    }
}
