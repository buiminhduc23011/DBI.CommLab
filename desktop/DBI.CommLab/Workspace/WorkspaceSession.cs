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
    }

    public void ResetLayout()
    {
        var fresh = WorkspaceLayout.Default(Document, Layout.ActiveProfileId);
        fresh.Dark = Layout.Dark;
        fresh.Revision = Layout.Revision;
        fresh.DamagedRevision = Layout.DamagedRevision;
        _store.SaveLayout(fresh, reset: LayoutDamaged);
        Layout = fresh;
        Warning = null;
        LayoutDamaged = false;
    }

    public void PersistLayout()
    {
        if (!LayoutDamaged) _store.SaveLayout(Layout);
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
            Document = candidate;
            Dirty = false;
            Layout.ActiveProfileId = id;
            Layout.Reconcile(Document);
            return true;
        }
        finally { Changing = false; }
    }
}
