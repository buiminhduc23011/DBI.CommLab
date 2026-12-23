using System.Text.Json;
using System.Text.Json.Nodes;
using DBI.CommLab.Mqtt;
using DBI.CommLab.Storage;
using DBI.CommLab.Workspace;

namespace CommLab.Tests;

public sealed class MqttInspectorWorkspaceTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("commlab-mqtt-doc-");
    private WorkspaceStore Store => new(_temp.FullName);
    private string FileName => Path.Combine(_temp.FullName, "current", "workspace.json");
    public void Dispose() => _temp.Delete(true);

    private static BrokerProfile Broker => new()
    {
        Id = "A:1", Name = "Đèn · 🔧", Host = "127.0.0.1", Port = 38883, ClientId = "DBI01",
        Tls = true, Reconnect = true, Version = "3.1.1", Filters = [new("A//b", 1), new("lab/+/speed", 2)]
    };

    [Fact]
    public void SplitRoundTripPreservesSettingsAndExcludesTransientValues()
    {
        var a = Broker;
        var b = Broker with { Id = "B", ClientId = "DBI02", Version = "5.0" };
        var data = new WorkspaceDocument
        {
            Profiles = [new() { Id = "A", WatchTables = [new() { Id = "1" }] }],
            Brokers = [a, b]
        };
        Store.Save(data);
        var layout = WorkspaceLayout.Default(data);
        layout.Open(ViewId.Broker(a.Id));
        layout.Split(Division.Right);
        layout.Open(ViewId.Broker(b.Id));
        Store.SaveLayout(layout);
        var before = File.ReadAllText(FileName);
        foreach (var name in new[] { "password", "username", "payload", "connected", "history", "generation" })
            Assert.DoesNotContain(name, before, StringComparison.OrdinalIgnoreCase);
        var session = new WorkspaceSession(Store);
        Assert.Null(session.Warning);
        Assert.Equal(JsonSerializer.Serialize(data.Brokers), JsonSerializer.Serialize(session.Document.Brokers));
        Assert.Equal(layout.All, session.Layout.All);
        Assert.Equal(ViewId.Broker(b.Id), session.Layout.Active);
        Assert.NotEqual(ViewId.Watch("A", "1").AutomationKey, ViewId.Broker(a.Id).AutomationKey);
        session.Layout.Close(ViewId.Broker(a.Id));
        Assert.Equal(2, session.Document.Brokers.Count);
        session.Document.Brokers.RemoveAt(1);
        Assert.True(session.Layout.Reconcile(session.Document));
        Assert.False(session.Layout.IsSplit);
        Assert.Equal(ViewId.Watch("A", "1"), session.Layout.Active);
        Assert.Equal(before, File.ReadAllText(FileName));
    }

    [Fact]
    public void LoadsEarlierNativeWorkspaceWithoutWritingUntilExplicitSave()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
        const string legacy = """{"schemaVersion":1,"profiles":[]}""";
        File.WriteAllText(FileName, legacy);
        var data = Store.Load();
        Assert.Empty(data.Brokers);
        Assert.Equal(legacy, File.ReadAllText(FileName));
        data.Brokers.Add(Broker);
        Store.Save(data);
        Assert.Equal(2, Store.Load().SchemaVersion);
        Assert.Equal(Broker.Id, Store.Load().Brokers.Single().Id);
        Assert.Equal(ViewId.Broker(Broker.Id), new WorkspaceSession(Store).Layout.Active);
        Assert.Equal(legacy, File.ReadAllText(Path.Combine(_temp.FullName, "current", "workspace.previous.json")));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("missing-port")]
    [InlineData("password")]
    [InlineData("malformed-filter")]
    [InlineData("duplicate-client")]
    [InlineData("duplicate-id")]
    [InlineData("downgrade")]
    public void CorruptBrokerDataCannotSilentlyDisappear(string problem)
    {
        Store.Save(new() { Brokers = [Broker] });
        var node = JsonNode.Parse(File.ReadAllText(FileName))!.AsObject();
        var brokers = node["brokers"]!.AsArray();
        var first = brokers[0]!.AsObject();
        switch (problem)
        {
            case "missing": node.Remove("brokers"); break;
            case "null": node["brokers"] = null; break;
            case "missing-port": first.Remove("port"); break;
            case "password": first.Add("password", "fixture-only"); break;
            case "malformed-filter": first["filters"]![0]!["filter"] = "#x"; break;
            case "duplicate-client": brokers.Add(first.DeepClone()); brokers[1]!["id"] = "unique"; break;
            case "duplicate-id": brokers.Add(first.DeepClone()); brokers[1]!["clientId"] = "unique"; break;
            case "downgrade": node["schemaVersion"] = 1; break;
        }
        var original = node.ToJsonString();
        File.WriteAllText(FileName, original);
        var failure = Record.Exception(() => Store.Load());
        Assert.True(failure is JsonException or InvalidDataException, problem);
        Assert.ThrowsAny<Exception>(() => Store.Save(new()));
        Assert.Equal(original, File.ReadAllText(FileName));
    }
}
