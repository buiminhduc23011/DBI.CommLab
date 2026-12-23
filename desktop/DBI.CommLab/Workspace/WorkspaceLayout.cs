using System.IO;
using System.Text.Json.Serialization;
using DBI.CommLab.Storage;

namespace DBI.CommLab.Workspace;

[JsonConverter(typeof(JsonStringEnumConverter<Division>))]
public enum Division { Right, Below }

public sealed record ViewId(string Kind, string Owner, string? TableId)
{
    public static ViewId Watch(string profile, string table) => new("watch-table", profile, table);
    public static ViewId Broker(string broker) => new("mqtt-explorer", broker, null);
    private static string Escape(string value) => value.Replace("%", "%25").Replace(":", "%3A");
    [JsonIgnore] public string AutomationKey => TableId is null ? Escape(Owner) : Escape(Owner) + ":" + Escape(TableId);
}

public sealed class TabGroup
{
    [JsonRequired] public List<ViewId> Tabs { get; init; } = [];
    public ViewId? Selected { get; set; }

    internal void Remove(ViewId id)
    {
        var index = Tabs.IndexOf(id);
        if (index < 0) return;
        Tabs.RemoveAt(index);
        if (Selected == id) Selected = Tabs.Count == 0 ? null : Tabs[Math.Min(index, Tabs.Count - 1)];
    }
}

// Only view references and presentation settings belong here. No model or IO handles.
public sealed class WorkspaceLayout
{
    [JsonRequired] public int SchemaVersion { get; init; } = 1;
    [JsonRequired] public TabGroup Primary { get; set; } = new();
    [JsonRequired] public TabGroup Secondary { get; set; } = new();
    public bool SecondaryActive { get; set; }
    public string? ActiveProfileId { get; set; }
    public Division Division { get; set; }
    public double Fraction { get; set; } = .5;
    public double ExplorerWidth { get; set; } = 220;
    public double OutputHeight { get; set; } = 144;
    public bool CustomExplorerWidth { get; set; }
    public bool CustomOutputHeight { get; set; }
    public bool Dark { get; set; }
    public bool ShowExplorer { get; set; } = true;
    public bool ShowOutput { get; set; } = true;
    [JsonIgnore] public TabGroup Current => SecondaryActive ? Secondary : Primary;
    [JsonIgnore] public ViewId? Active => Current.Selected;
    [JsonIgnore] public bool IsSplit => Secondary.Tabs.Count > 0;
    [JsonIgnore] public IEnumerable<ViewId> All => Primary.Tabs.Concat(Secondary.Tabs);
    [JsonIgnore] internal string? Revision { get; set; }
    [JsonIgnore] internal string? DamagedRevision { get; set; }

    // A snapshot contains view membership, never the underlying profile or any live controls.
    internal WorkspaceLayout Snapshot()
    {
        var copy = (WorkspaceLayout)MemberwiseClone();
        copy.Primary = new() { Tabs = [.. Primary.Tabs], Selected = Primary.Selected };
        copy.Secondary = new() { Tabs = [.. Secondary.Tabs], Selected = Secondary.Selected };
        return copy;
    }

    internal void CopyPanelsFrom(WorkspaceLayout current)
    {
        Dark = current.Dark;
        ShowExplorer = current.ShowExplorer;
        ShowOutput = current.ShowOutput;
        ExplorerWidth = current.ExplorerWidth;
        OutputHeight = current.OutputHeight;
        CustomExplorerWidth = current.CustomExplorerWidth;
        CustomOutputHeight = current.CustomOutputHeight;
    }

    public static WorkspaceLayout Default(WorkspaceDocument data, string? preferred = null)
    {
        var p = data.Profiles.Find(p => p.Id == preferred) ?? data.Profiles.FirstOrDefault();
        var layout = new WorkspaceLayout { ActiveProfileId = p?.Id };
        if (p?.WatchTables.FirstOrDefault() is { } table)
            layout.Open(ViewId.Watch(p.Id, table.Id));
        else if (data.Brokers.FirstOrDefault() is { } broker)
            layout.Open(ViewId.Broker(broker.Id));
        return layout;
    }

    public void Open(ViewId id)
    {
        if (Primary.Tabs.Contains(id)) SecondaryActive = false;
        else if (Secondary.Tabs.Contains(id)) SecondaryActive = true;
        else Current.Tabs.Add(id);
        Current.Selected = id;
    }

    public void Close(ViewId id)
    {
        Primary.Remove(id);
        Secondary.Remove(id);
        NormalizeGroups();
    }

    public void Cycle(int delta)
    {
        var all = All.ToList();
        if (Active is null || all.Count < 2) return;
        Open(all[(all.IndexOf(Active) + all.Count + delta) % all.Count]);
    }

    public void Move(int offset)
    {
        var tabs = Current.Tabs;
        if (Active is not { } id || tabs.Count < 2) return;
        var i = tabs.IndexOf(id);
        tabs.RemoveAt(i);
        tabs.Insert(Math.Clamp(i + offset, 0, tabs.Count), id);
    }

    public void Split(Division direction)
    {
        if (!IsSplit && Primary.Tabs.Count < 2) return;
        Division = direction;
        if (!IsSplit) MoveToOtherGroup();
    }

    public void MoveToOtherGroup()
    {
        if (Active is not { } id || (!IsSplit && Primary.Tabs.Count < 2)) return;
        Current.Remove(id);
        SecondaryActive = !SecondaryActive;
        Current.Tabs.Add(id);
        Current.Selected = id;
        NormalizeGroups();
    }

    public void Merge()
    {
        var active = Active;
        Primary.Tabs.AddRange(Secondary.Tabs);
        Secondary = new();
        SecondaryActive = false;
        Primary.Selected = active;
    }

    private void NormalizeGroups()
    {
        if (Primary.Tabs.Count == 0 && IsSplit)
        {
            Primary = Secondary;
            Secondary = new();
        }
        if (!IsSplit) SecondaryActive = false;
    }

    internal void Validate()
    {
        if (SchemaVersion != 1 || Primary?.Tabs is null || Secondary?.Tabs is null ||
            !Enum.IsDefined(Division) || Fraction is <= 0 or >= 1 || !double.IsFinite(Fraction) ||
            ExplorerWidth <= 0 || OutputHeight <= 0 || !double.IsFinite(ExplorerWidth) || !double.IsFinite(OutputHeight))
            throw new InvalidDataException("Invalid layout settings.");
        var unique = new HashSet<ViewId>();
        foreach (var id in All)
            if (id is null || string.IsNullOrWhiteSpace(id.Kind) || string.IsNullOrWhiteSpace(id.Owner) ||
                id.Kind == "watch-table" && string.IsNullOrWhiteSpace(id.TableId) ||
                id.Kind == "mqtt-explorer" && id.TableId is not null || !unique.Add(id))
                throw new InvalidDataException("Invalid or duplicate view.");
        foreach (var group in new[] { Primary, Secondary })
            if (group.Selected is null ? group.Tabs.Count != 0 : !group.Tabs.Contains(group.Selected))
                throw new InvalidDataException("Invalid tab selection.");
        if (!IsSplit && SecondaryActive || IsSplit && Primary.Tabs.Count == 0)
            throw new InvalidDataException("Invalid split.");
    }

    public bool Reconcile(WorkspaceDocument data, Func<string, bool>? brokerExists = null)
    {
        bool missing = false;
        if (!data.Profiles.Any(p => p.Id == ActiveProfileId))
        {
            missing = ActiveProfileId != null;
            ActiveProfileId = data.Profiles.FirstOrDefault()?.Id;
        }
        foreach (var id in All.ToArray())
        {
            if (id.Kind == "watch-table" &&
                data.Profiles.Any(p => p.Id == id.Owner && p.WatchTables.Any(t => t.Id == id.TableId))) continue;
            if (id.Kind == "mqtt-explorer" && id.TableId is null &&
                (brokerExists?.Invoke(id.Owner) ?? data.Brokers.Any(b => b.Id == id.Owner))) continue;
            missing = true;
            Close(id);
        }
        return missing;
    }
}
