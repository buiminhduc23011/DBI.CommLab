using DBI.CommLab.Storage;
using DBI.CommLab.Workspace;

namespace CommLab.Tests;

public sealed class WorkspaceRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("commlab-layout-");
    private readonly WorkspaceStore _store;
    private static readonly ViewId A = ViewId.Watch("p", "a"), B = ViewId.Watch("p", "b");
    public WorkspaceRecoveryTests()
    {
        _store = new(_root.FullName);
        _store.Save(new() { Profiles = [new() { Id = "p", WatchTables = [new() { Id = "a" }, new() { Id = "b" }] }, new() { Id = "other" }] });
    }

    public void Dispose() => _root.Delete(true);

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task DiscardBeforeAndAfterTimerRestoresSplitAndRetainsPresentationChanges(bool timer, bool activate)
    {
        var session = new WorkspaceSession(_store);
        session.Layout.Open(B);
        session.Layout.Split(Division.Below);
        session.BeforeStructureEdit();
        session.ActiveProfile!.WatchTables.RemoveAt(1);
        session.Layout.Close(B);
        session.Layout.Dark = true;
        session.BeforeStructureEdit();
        session.ActiveProfile.WatchTables.Add(new() { Id = "new" });
        session.Layout.Open(ViewId.Watch("p", "new"));
        session.MarkLayoutChanged();
        if (timer)
        {
            session.PersistLayout();
            var saved = new WorkspaceSession(_store);
            Assert.True(saved.Layout.IsSplit);
            Assert.Null(saved.Warning);
        }
        if (activate)
            Assert.True(await session.ActivateAsync("other", () => EditDecision.Discard, () => Task.CompletedTask));
        else session.DiscardLayoutChanges();
        session.PersistLayout();
        var reopened = new WorkspaceSession(_store);
        Assert.Null(reopened.Warning);
        Assert.Equal([A, B], reopened.Layout.All);
        Assert.Equal(B, reopened.Layout.Active);
        Assert.True(reopened.Layout.IsSplit);
        Assert.Equal(Division.Below, reopened.Layout.Division);
        Assert.True(reopened.Layout.Dark);
        Assert.Equal(activate ? "other" : "p", reopened.ActiveProfile!.Id);
    }

    [Fact]
    public async Task StructuralSaveCommitsTheNewTabSetEvenAfterTimer()
    {
        var session = new WorkspaceSession(_store);
        session.BeforeStructureEdit();
        session.ActiveProfile!.WatchTables.RemoveAt(0);
        session.Layout.Close(A);
        session.Layout.Open(B);
        session.MarkLayoutChanged();
        session.PersistLayout();
        await session.SaveAsync();
        Assert.True(session.LayoutPending);
        session.PersistLayout();
        var reopened = new WorkspaceSession(_store);
        Assert.Null(reopened.Warning);
        Assert.Equal(B, Assert.Single(reopened.Layout.All));
    }

    [Fact]
    public void FailedLayoutRemainsPendingUntilRetry()
    {
        var session = new WorkspaceSession(_store);
        session.Layout.Dark = true;
        session.MarkLayoutChanged();
        using (File.Open(Path.Combine(_root.FullName, ".writer"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(session.PersistLayout);
        Assert.True(session.LayoutPending);
        session.PersistLayout();
        Assert.False(session.LayoutPending);
        Assert.True(new WorkspaceSession(_store).Layout.Dark);
    }

    [Theory]
    [InlineData("watch-table", null)]
    [InlineData("watch-table", "  ")]
    [InlineData("mqtt-explorer", "x")]
    public void MalformedIdsKeepOriginalBytes(string kind, string? table)
    {
        var path = Path.Combine(_root.FullName, "layout.json");
        var layout = new WorkspaceLayout();
        layout.Open(new(kind, "p", table));
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(layout, System.Text.Json.JsonSerializerOptions.Web);
        File.WriteAllBytes(path, bytes);
        var session = new WorkspaceSession(_store);
        Assert.True(session.LayoutDamaged);
        session.Layout.Dark = true;
        session.PersistLayout();
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void LayoutLockedAtStartupIsNotResetOrMarkedAsMalformed()
    {
        var source = new WorkspaceSession(_store);
        source.Layout.Dark = true;
        source.PersistLayout();
        var path = Path.Combine(_root.FullName, "layout.json");
        var bytes = File.ReadAllBytes(path);
        WorkspaceSession locked;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            locked = new WorkspaceSession(_store);
        Assert.Contains("Reopen", locked.Warning);
        Assert.DoesNotContain("Reset layout", locked.Warning);
        Assert.Throws<InvalidOperationException>(locked.ResetLayout);
        locked.MarkLayoutChanged();
        locked.PersistLayout();
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.True(new WorkspaceSession(_store).Layout.Dark);
    }

    [Fact]
    public void EscapedAutomationIdsDoNotCollideOrRestrictLegacyContents()
    {
        var items = new[] { ViewId.Watch("plc", "drive:x"), ViewId.Watch("plc:drive", "x"), ViewId.Watch("plc", "drive%3Ax") };
        Assert.Equal(3, items.Select(item => item.AutomationKey).Distinct().Count());
        Assert.Equal("p:a", A.AutomationKey);
    }
}
