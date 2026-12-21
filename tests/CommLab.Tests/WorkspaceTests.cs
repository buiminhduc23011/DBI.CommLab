using DBI.CommLab.Models;
using DBI.CommLab.Storage;
using DBI.CommLab.Workspace;

namespace CommLab.Tests;

public sealed class WorkspaceTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("CommLab-Layout-");
    private readonly PlcProfile _first = new()
    {
        Id = "a",
        WatchTables =
        [
            new() { Id = "1", Name = "Line", Registers = [new() { TagName = "Motor_Run", Address = "00001", DataType = "Bool", Value = "1", Quality = "Good" }] },
            new() { Id = "2", Name = "Line", Registers = [new() { TagName = "Line_Speed", Address = "40001", Value = "1450" }] }
        ]
    };
    private readonly PlcProfile _second = new() { Id = "b", Name = "Station B", WatchTables = [new() { Id = "1" }] };
    private WorkspaceDocument Data => new() { Profiles = [_first, _second] };
    private WorkspaceStore Store => new(_temp.FullName);
    private string LayoutFile => Path.Combine(_temp.FullName, "layout.json");
    private static readonly ViewId One = ViewId.Watch("a", "1"), Two = ViewId.Watch("a", "2"),
        Other = ViewId.Watch("b", "1");
    public void Dispose() => _temp.Delete(true);

    [Theory]
    [InlineData(Division.Right)]
    [InlineData(Division.Below)]
    public void SameDisplayNameDifferentIdsReorderSplitRenameAndReload(Division axis)
    {
        var data = Data;
        var layout = Store.LoadLayout(data).Layout;
        Assert.Equal(One, layout.Active);
        layout.Open(Two);
        layout.Open(Other);
        layout.Open(Two);
        layout.Move(-1);
        Assert.Equal([Two, One, Other], layout.All);
        layout.Split(axis);
        Assert.Equal([One, Other], layout.Primary.Tabs);
        Assert.Equal(Two, layout.Secondary.Selected);
        layout.Cycle(1);
        Assert.Equal(One, layout.Active);
        layout.Cycle(-1);
        Assert.Equal(Two, layout.Active);
        _first.WatchTables[1].Name = "Tốc độ";
        layout.Fraction = 0.42;
        layout.Dark = true;
        layout.ShowExplorer = false;
        layout.ShowOutput = false;
        Store.Save(data);
        Store.SaveLayout(layout);
        var saved = File.ReadAllText(LayoutFile);
        foreach (var secret in new[] { "Good", "Motor_Run", "1450", "127.0.0.1", "password", "connected" })
            Assert.DoesNotContain(secret, saved, StringComparison.OrdinalIgnoreCase);
        var reload = Store.Load();
        var (restored, warning, damaged) = Store.LoadLayout(reload);
        Assert.Null(warning);
        Assert.False(damaged);
        Assert.Equal(axis, restored.Division);
        Assert.Equal(Two, restored.Active);
        Assert.Equal(0.42, restored.Fraction);
        Assert.True(restored.Dark);
        Assert.False(restored.ShowOutput);
        Assert.False(restored.ShowExplorer);
        Assert.Equal("Tốc độ", reload.Profiles[0].WatchTables[1].Name);
        Assert.Equal("N/A", reload.Profiles[0].WatchTables[0].Registers[0].Quality);
        Assert.Equal("a", restored.ActiveProfileId);
        restored.Merge();
        Assert.Equal(Two, restored.Active);
        Assert.Equal([One, Other, Two], restored.All);
    }

    [Fact]
    public void CloseLastViewRemembersEmptyLayoutReopensOriginalTableByCompositeIdentity()
    {
        var data = Data;
        var layout = Store.LoadLayout(data).Layout;
        layout.Open(Other);
        layout.Split(Division.Right);
        layout.Close(One);
        Assert.Empty(layout.Secondary.Tabs);
        Assert.Equal(Other, layout.Active);
        layout.Close(Other);
        Assert.Null(layout.Active);
        Store.SaveLayout(layout);
        var restored = Store.LoadLayout(data).Layout;
        Assert.Empty(restored.All);
        restored.Open(One);
        Assert.Equal("a", restored.Active!.Owner);
        Assert.Equal("00001", _first.WatchTables[0].Registers.Single().Address);
        Assert.Equal("1", _first.WatchTables[0].Registers.Single().Value);
        Assert.Equal(2, _first.WatchTables.Count);
    }

    [Fact]
    public void MissingViewsWarnAndDoNotDropValidOnes()
    {
        var data = Data;
        var layout = Store.LoadLayout(data).Layout;
        layout.Open(Two);
        layout.Open(Other);
        layout.Split(Division.Below);
        layout.Open(ViewId.Broker("gone"));
        layout.ActiveProfileId = "b";
        Store.SaveLayout(layout);
        data.Profiles.Remove(_second);
        _first.WatchTables.RemoveAt(1);
        var (loaded, warning, damaged) = Store.LoadLayout(data);
        Assert.False(damaged);
        Assert.NotNull(warning);
        Assert.Equal(One, Assert.Single(loaded.All));
        Assert.Equal(One, loaded.Active);
        Assert.Equal("a", loaded.ActiveProfileId);
        Assert.Equal("1", _first.WatchTables.Single().Registers.Single().Value);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData(@"{""schemaVersion"":99}")]
    [InlineData(@"{""schemaVersion"":1,""primary"":null}")]
    public void CorruptLayoutIsPreservedUntilExplicitReset(string json)
    {
        var data = Data;
        File.WriteAllText(LayoutFile, json);
        var (layout, warning, damaged) = Store.LoadLayout(data);
        Assert.True(damaged);
        Assert.NotNull(warning);
        Assert.Equal(One, layout.Active);
        Assert.ThrowsAny<Exception>(() => Store.SaveLayout(layout));
        Assert.Equal(json, File.ReadAllText(LayoutFile));
        Store.SaveLayout(layout, reset: true);
        Assert.Equal(json, File.ReadAllText(Assert.Single(Directory.GetFiles(_temp.FullName, "layout.damaged-*.json"))));
        Assert.False(Store.LoadLayout(data).Damaged);
    }

    [Fact]
    public void RejectedLayoutWriteLeavesPreviousFileReadable()
    {
        var data = Data;
        var layout = Store.LoadLayout(data).Layout;
        Store.SaveLayout(layout);
        layout.Open(Two);
        using (File.Open(LayoutFile, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => Store.SaveLayout(layout));
        Assert.Equal(One, Store.LoadLayout(data).Layout.Active);
    }

    [Theory]
    [InlineData(EditDecision.Save)]
    [InlineData(EditDecision.Discard)]
    [InlineData(EditDecision.Cancel)]
    public async Task ChangingDirtyProfileStopsOldOnlyAfterDecision(EditDecision decision)
    {
        var data = Data;
        Store.Save(data);
        var workspace = new WorkspaceSession(Store);
        workspace.Document.Profiles[0].Name = "Edited";
        workspace.Dirty = true;
        int stops = 0;
        var switched = await workspace.ActivateAsync("b", () => decision, async () =>
        {
            await Task.Yield();
            Assert.Equal("a", workspace.ActiveProfile!.Id);
            stops++;
        });
        Assert.Equal(decision != EditDecision.Cancel, switched);
        Assert.Equal(switched ? 1 : 0, stops);
        Assert.Equal(switched ? "b" : "a", workspace.ActiveProfile!.Id);
        Assert.Equal(!switched, workspace.Dirty);
        Assert.Equal(decision == EditDecision.Discard ? "Primary PLC" : "Edited", workspace.Document.Profiles[0].Name);
        Assert.Equal(decision == EditDecision.Save ? "Edited" : "Primary PLC", Store.Load().Profiles[0].Name);
    }

    [Fact]
    public void ResetMustNotOverwriteAConcurrentRepair()
    {
        var store = Store;
        store.Save(Data);
        File.WriteAllText(LayoutFile, "{");
        var first = new WorkspaceSession(store);
        var other = new WorkspaceSession(store);
        other.Layout.Dark = true;
        other.ResetLayout();
        Assert.Throws<IOException>(first.ResetLayout);
        Assert.True(store.LoadLayout(Data).Layout.Dark);
    }

    [Fact]
    public async Task ChoosingDiscardWhenNewTargetWouldDisappearIsReportedBeforeDisconnect()
    {
        Store.Save(Data);
        var workspace = new WorkspaceSession(Store);
        workspace.Document.Profiles.Add(new() { Id = "new" });
        workspace.Dirty = true;
        var calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ActivateAsync("new", () => EditDecision.Discard,
            () => { calls++; return Task.CompletedTask; }));
        Assert.Equal(0, calls);
        Assert.Equal("a", workspace.ActiveProfile!.Id);
        Assert.True(workspace.Dirty);
    }

    [Fact]
    public void ShortcutDispatchRequiresTheExactModifiers()
    {
        Assert.Equal("Save", WorkspaceShortcut.Resolve(System.Windows.Input.Key.S, System.Windows.Input.ModifierKeys.Control));
        Assert.Equal("Previous", WorkspaceShortcut.Resolve(System.Windows.Input.Key.Tab,
            System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift));
        Assert.Equal("Next", WorkspaceShortcut.Resolve(System.Windows.Input.Key.Tab, System.Windows.Input.ModifierKeys.Control));
        Assert.Equal("CloseTab", WorkspaceShortcut.Resolve(System.Windows.Input.Key.W, System.Windows.Input.ModifierKeys.Control));
        Assert.Null(WorkspaceShortcut.Resolve(System.Windows.Input.Key.W,
            System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Alt));
        Assert.Null(WorkspaceShortcut.Resolve(System.Windows.Input.Key.S, System.Windows.Input.ModifierKeys.None));
    }

    [Fact]
    public async Task AsyncSaveChecksRevisionWithoutReadingLivePollUpdatesOffThread()
    {
        Store.Save(Data);
        var s = new WorkspaceSession(Store) { Dirty = true };
        var row = s.ActiveProfile!.WatchTables[0].Registers[0];
        row.Value = "0";
        var writing = s.SaveAsync();
        row.Value = "1";
        await writing;
        Assert.Equal("0", Store.Load().Profiles[0].WatchTables[0].Registers[0].Value);
        Assert.Equal("1", row.Value);
        Assert.False(s.Dirty);
        s.Dirty = true;
        var changed = Store.Load();
        changed.Profiles[1].Name = "Other";
        Store.Save(changed);
        await Assert.ThrowsAsync<IOException>(s.SaveAsync);
        Assert.True(s.Dirty);
        Assert.Equal("Other", Store.Load().Profiles[1].Name);
    }

    [Fact]
    public async Task FailedSaveOrDisconnectCannotActivateAnotherProfile()
    {
        Store.Save(Data);
        var workspace = new WorkspaceSession(Store) { Dirty = true };
        workspace.ActiveProfile!.Name = "Edited";
        using (File.Open(Path.Combine(_temp.FullName, ".writer"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => workspace.ActivateAsync("b", () => EditDecision.Save,
                () => throw new InvalidOperationException("Must not disconnect")));
        Assert.True(workspace.Dirty);
        await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ActivateAsync("b", () => EditDecision.Discard,
            () => throw new InvalidOperationException("Disconnect failed")));
        Assert.Equal("a", workspace.ActiveProfile!.Id);
        Assert.Equal("Edited", workspace.ActiveProfile.Name);
    }
}
