using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DBI.CommLab.Legacy;
using DBI.CommLab.Models;
using DBI.CommLab.Mqtt;

namespace DBI.CommLab.Storage;

public sealed partial class WorkspaceDocument
{
    [JsonInclude, JsonRequired] public int SchemaVersion { get; internal set; } = 2;
    [JsonRequired] public List<PlcProfile> Profiles { get; init; } = [];
    public List<BrokerProfile> Brokers { get; init; } = [];
    [JsonIgnore] internal string? Revision { get; set; }
}

public sealed partial class WorkspaceStore(string root)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    public static string DefaultRoot()
    {
        var test = Environment.GetEnvironmentVariable("DBI_COMMLAB_TEST_DATA");
        if (test is null)
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DBI.CommLab", "2.0");
        if (!Path.IsPathFullyQualified(test) || !Directory.Exists(test)) throw new IOException("Invalid test data directory.");
        return test;
    }

    public string Root { get; } = Path.GetFullPath(root);
    private string Current => Path.Combine(Root, "current");
    private string Workspace => Path.Combine(Current, "workspace.json");

    private FileStream AcquireWriter()
    {
        Directory.CreateDirectory(Root);
        return new FileStream(Path.Combine(Root, ".writer"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public WorkspaceDocument Load()
    {
        try
        {
            var document = ReadDocument(File.ReadAllBytes(Workspace));
            if (IsImported)
            {
                var receipt = VerifyBackup();
                VerifyStandalone(Path.Combine(Current, "connections.db"), receipt.RestoredSha256);
            }
            return document;
        }
        catch (DirectoryNotFoundException) when (!Path.Exists(Current)) { return new(); }
    }

    private static WorkspaceDocument ReadDocument(byte[] bytes)
    {
        var document = JsonSerializer.Deserialize<WorkspaceDocument>(bytes, Json)
            ?? throw new InvalidDataException("Missing workspace data.");
        if (document.SchemaVersion is not (1 or 2) || document.Profiles is null || document.Brokers is null)
            throw new InvalidDataException("Unknown workspace format.");
        // Do not let model initializers silently replace missing fields in native data.
        using var parsed = JsonDocument.Parse(bytes);
        if (parsed.RootElement.TryGetProperty("brokers", out _) != (document.SchemaVersion == 2))
            throw new InvalidDataException("Broker data does not match the workspace version.");
        var brokerIds = new HashSet<string>(StringComparer.Ordinal);
        var clientIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var broker in document.Brokers)
            if (broker is null || broker.Error != null || !brokerIds.Add(broker.Id) || !clientIds.Add(broker.ClientId))
                throw new InvalidDataException("Invalid broker configuration or duplicate ID.");
        // Convert v1 in memory only. An explicit save preserves the original bytes as the previous revision.
        document.SchemaVersion = 2;
        var profiles = parsed.RootElement.GetProperty("profiles");
        foreach (var p in profiles.EnumerateArray())
        {
            RequireKeys(p, "id", "name", "protocol", "host", "port", "pollIntervalMs", "watchTables");
            foreach (var table in p.GetProperty("watchTables").EnumerateArray())
            {
                RequireKeys(table, "id", "name", "registers");
                foreach (var row in table.GetProperty("registers").EnumerateArray())
                    RequireKeys(row, "id", "tagName", "address", "value", "dataType", "rwMode", "lastUpdate");
            }
        }
        LegacyProfileSnapshot.ValidateNative(document.Profiles);
        document.Revision = Digest(bytes);
        return document;
    }

    private static void RequireKeys(JsonElement item, params ReadOnlySpan<string> keys)
    {
        foreach (var key in keys)
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(key, out var value) ||
                value.ValueKind == JsonValueKind.Null)
                throw new InvalidDataException($"Invalid workspace field: {key}.");
    }

    public void Save(WorkspaceDocument document)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, Json);
        document.Revision = SaveSnapshot(bytes, document.Revision);
    }

    public async Task SaveAsync(WorkspaceDocument document)
    {
        // Freeze values on their owner thread, never enumerate a live WPF model from the IO thread.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, Json);
        var revision = document.Revision;
        document.Revision = await Task.Run(() => SaveSnapshot(bytes, revision));
    }

    private string SaveSnapshot(byte[] bytes, string? revision)
    {
        var verified = ReadDocument(bytes);
        using var writer = AcquireWriter();
        var previous = Load();
        if (revision != previous.Revision)
            throw new IOException("Workspace changed on disk. Reopen before saving.");
        if (previous.Revision == verified.Revision) return verified.Revision!;
        if (previous.Revision is null)
        {
            var staging = NewStaging(Root);
            try
            {
                WriteNew(Path.Combine(staging, "workspace.json"), bytes);
                Directory.Move(staging, Current);
            }
            finally { DeleteStaging(staging); }
        }
        else
        {
            ReplaceVerified(Workspace, Path.Combine(Current, "workspace.previous.json"), bytes, previous.Revision);
        }
        return verified.Revision!;
    }

    private static void ReplaceVerified(string path, string backup, byte[] bytes, string expected)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteNew(temp, bytes);
            var original = File.ReadAllBytes(path);
            if (Digest(original) != expected) throw new IOException("File changed during save.");
            var copy = backup + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                WriteNew(copy, original);
                File.Move(copy, backup, true);
            }
            finally { if (File.Exists(copy)) File.Delete(copy); }
            File.Replace(temp, path, null);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void WriteNew(string path, byte[] bytes)
    {
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(bytes);
            file.Flush(true);
        }
        if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) throw new IOException("File verification failed.");
    }

    private static string NewStaging(string root)
    {
        var stage = Path.Combine(root, ".incomplete-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        return stage;
    }

    private static void DeleteStaging(string staging)
    {
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
    }
}
