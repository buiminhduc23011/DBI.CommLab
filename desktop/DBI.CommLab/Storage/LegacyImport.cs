using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DBI.CommLab.Legacy;
using Microsoft.Data.Sqlite;

namespace DBI.CommLab.Storage;

public sealed record ImportResult(int ProfileCount, int ConnectionCount, bool AlreadyImported);

public sealed partial class WorkspaceStore
{
    private const string ExportName = "commtest.json", DbName = "plc-test-studio.db", WalName = DbName + "-wal";
    private sealed record Export(int SchemaVersion, string Origin, string? V1, string? V2,
        string DatabaseSha256, string? WalSha256);
    private sealed record Receipt(string ExportSha256, string DatabaseSha256, string? WalSha256,
        string RestoredSha256, string SourceWorkspaceSha256, int ProfileCount, int ConnectionCount);

    public ImportResult Import(string exportPath, Action? beforeCommit = null)
    {
        var source = Path.GetDirectoryName(Path.GetFullPath(exportPath))!;
        var bytes = File.ReadAllBytes(exportPath);
        var export = ReadExport(bytes);
        var v1 = export.V1 is null ? null : LegacyProfileSnapshot.Decode(LegacyProfileSnapshot.V1, export.V1);
        var profiles = export.V2 is null ? v1! : LegacyProfileSnapshot.Decode(LegacyProfileSnapshot.V2, export.V2);
        var document = new WorkspaceDocument { Profiles = profiles };
        var workspaceBytes = JsonSerializer.SerializeToUtf8Bytes(document, Json);
        _ = ReadDocument(workspaceBytes);
        using var writer = AcquireWriter();
        string sourceDb = Path.Combine(source, DbName);
        VerifyHash(sourceDb, export.DatabaseSha256);
        VerifyWal(source, export.WalSha256);
        if (Directory.Exists(Current))
        {
            if (!File.Exists(Path.Combine(Current, "receipt.json")))
                throw new IOException("A native workspace already exists. Import requires a new workspace.");
            var existing = VerifyBackup();
            if (existing.ExportSha256 != Digest(bytes)) throw new IOException("A different package is already imported.");
            VerifyStandalone(Path.Combine(Current, "connections.db"), existing.RestoredSha256);
            _ = ReadDocument(File.ReadAllBytes(Workspace));
            return new(existing.ProfileCount, existing.ConnectionCount, true);
        }

        string stage = NewStaging(Root);
        try
        {
            var backup = Directory.CreateDirectory(Path.Combine(stage, "backup")).FullName;
            WriteNew(Path.Combine(backup, ExportName), bytes);
            CopyVerified(sourceDb, Path.Combine(backup, DbName), export.DatabaseSha256);
            if (export.WalSha256 is not null)
                CopyVerified(sourceDb + "-wal", Path.Combine(backup, WalName), export.WalSha256);

            var consistent = Path.Combine(backup, "restored.db");
            int connections = RestoreDatabase(backup, consistent);
            var dbHash = FileDigest(consistent);
            WriteNew(Path.Combine(backup, "workspace.json"), workspaceBytes);
            var receipt = new Receipt(Digest(bytes), export.DatabaseSha256, export.WalSha256,
                dbHash, Digest(workspaceBytes), profiles.Count, connections);
            var receiptBytes = JsonSerializer.SerializeToUtf8Bytes(receipt, Json);
            WriteNew(Path.Combine(stage, "receipt.json"), receiptBytes);

            // Final verification follows the interruption boundary below.
            CopyVerified(consistent, Path.Combine(stage, "connections.db"), dbHash);
            WriteNew(Path.Combine(stage, "workspace.json"), workspaceBytes);
            var reloaded = ReadDocument(File.ReadAllBytes(Path.Combine(stage, "workspace.json")));
            if (!JsonSerializer.SerializeToUtf8Bytes(reloaded, Json).AsSpan().SequenceEqual(workspaceBytes))
                throw new InvalidDataException("Profile round trip changed data.");
            beforeCommit?.Invoke();
            VerifyHash(exportPath, receipt.ExportSha256);
            VerifyHash(sourceDb, export.DatabaseSha256);
            VerifyWal(source, export.WalSha256);
            VerifyHash(Path.Combine(stage, "receipt.json"), Digest(receiptBytes));
            VerifyStandalone(Path.Combine(stage, "connections.db"), receipt.RestoredSha256);
            VerifyHash(Path.Combine(stage, "workspace.json"), receipt.SourceWorkspaceSha256);
            VerifyBackup(stage);
            Directory.Move(stage, Current);
            return new(profiles.Count, connections, false);
        }
        finally { DeleteStaging(stage); }
    }

    private static Export ReadExport(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        RequireKeys(root, "schemaVersion", "origin", "databaseSha256");
        if (!root.TryGetProperty("v1", out _) || !root.TryGetProperty("v2", out _) || !root.TryGetProperty("walSha256", out _))
            throw new InvalidDataException("Incomplete CommTest export.");
        var source = JsonSerializer.Deserialize<Export>(bytes, Json);
        if (source is not { SchemaVersion: 1, Origin: "file://" } || source.V1 is null && source.V2 is null)
            throw new InvalidDataException("Expected CommTest file origin and at least one profile key.");
        return source;
    }

    private Receipt VerifyBackup(string? directory = null)
    {
        var root = directory ?? Current;
        var receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(Path.Combine(root, "receipt.json")), Json)
            ?? throw new InvalidDataException("Missing migration receipt.");
        var backup = Path.Combine(root, "backup");
        var manifest = Path.Combine(backup, ExportName);
        VerifyHash(manifest, receipt.ExportSha256);
        var package = ReadExport(File.ReadAllBytes(manifest));
        if (package.DatabaseSha256 != receipt.DatabaseSha256 || package.WalSha256 != receipt.WalSha256)
            throw new InvalidDataException("Backup manifest mismatch.");
        VerifyHash(Path.Combine(backup, DbName), receipt.DatabaseSha256);
        VerifyWal(backup, receipt.WalSha256);
        var restored = Path.Combine(backup, "restored.db");
        VerifyStandalone(restored, receipt.RestoredSha256);
        var original = Path.Combine(backup, "workspace.json");
        VerifyHash(original, receipt.SourceWorkspaceSha256);
        var initial = ReadDocument(File.ReadAllBytes(original));
        using var source = JsonDocument.Parse(package.V2 ?? package.V1!);
        if (receipt.ProfileCount != source.RootElement.GetArrayLength() || initial.Profiles.Count != receipt.ProfileCount ||
            receipt.ConnectionCount != VerifiedConnectionCount(restored))
            throw new InvalidDataException("Migration receipt counts do not match the verified sources.");
        CheckPreservedFields(source.RootElement, initial, package.V2 != null);
        return receipt;
    }

    private static void CheckPreservedFields(JsonElement source, WorkspaceDocument initial, bool v2)
    {
        // Check the actual source rows, independent of the decoder's synthesized defaults.
        int i = 0;
        foreach (var from in source.EnumerateArray())
        {
            var p = initial.Profiles[i++];
            Compare(from, "id", p.Id);
            Compare(from, "name", p.Name);
            Compare(from, "host", p.Host);
            Compare(from, "protocol", p.Protocol);
            foreach (var (key, value) in new (string, int?)[] {
                ("port", p.Port), ("pollIntervalMs", p.PollIntervalMs), ("rack", p.Rack), ("slot", p.Slot),
                ("stationId", p.StationId), ("networkNo", p.NetworkNo), ("stationNo", p.StationNo) })
                if (from.TryGetProperty(key, out var field) && (!int.TryParse(field.ToString(), out var n) || n != value))
                    throw new InvalidDataException("PLC setting changed during import.");
            var nested = from.TryGetProperty("watchTables", out var tables);
            if ((nested ? tables.GetArrayLength() : 1) != p.WatchTables.Count)
                throw new InvalidDataException("Watch table count changed.");
            int j = 0;
            IEnumerable<JsonElement> originals = nested ? tables.EnumerateArray() : [from];
            foreach (var original in originals)
            {
                var table = p.WatchTables[j++];
                if (nested) { Compare(original, "id", table.Id); Compare(original, "name", table.Name); }
                if (!original.TryGetProperty("registers", out var rows)) continue;
                if (rows.GetArrayLength() != table.Registers.Count) throw new InvalidDataException("Register count changed.");
                int r = 0;
                foreach (var fields in rows.EnumerateArray())
                {
                    var row = table.Registers[r++];
                    Compare(fields, "id", row.Id);
                    Compare(fields, "tagName", row.TagName);
                    Compare(fields, "lastUpdate", row.LastUpdate);
                    Compare(fields, "value", row.Value);
                    if (fields.TryGetProperty("rwMode", out var mode) && mode.GetString()?.ToUpperInvariant() != row.RwMode)
                        throw new InvalidDataException("Register write access changed.");
                    var address = Text(fields.GetProperty("address")).Trim();
                    if (p.Protocol != "Modbus TCP" || !int.TryParse(address, out var numeric)) continue;
                    var area = fields.TryGetProperty("area", out var hint) ? hint.GetString()?.ToUpperInvariant() : null;
                    if (v2 || address.Length is 5 or 6 && (area is null || area == LegacyProfileSnapshot.NumericArea(numeric)))
                    {
                        if (address != row.Address || area != null && area != LegacyProfileSnapshot.NumericArea(numeric))
                            throw new InvalidDataException("Modbus address changed.");
                    }
                    else
                    {
                        var basis = area switch { "COIL" => 0, "DI" => 10000, "IR" => 30000, _ => 40000 };
                        var target = numeric > basis ? numeric : basis + numeric;
                        if (!int.TryParse(row.Address, out var actual) || target != actual ||
                            LegacyProfileSnapshot.NumericArea(actual) != (area ?? "HR"))
                            throw new InvalidDataException("Legacy area conversion mismatch.");
                    }
                }
            }
        }

        static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        static void Compare(JsonElement element, string key, string expected)
        {
            if (element.TryGetProperty(key, out var field) && Text(field) != expected)
                throw new InvalidDataException($"Source field {key} changed during import.");
        }
    }

    public string RollbackCopy(string parent)
    {
        using var writer = AcquireWriter();
        var receipt = VerifyBackup();
        string backup = Path.Combine(Current, "backup");
        var stage = NewStaging(Path.GetFullPath(parent));
        var destination = Path.Combine(parent, "CommTest-restore-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyVerified(Path.Combine(backup, ExportName), Path.Combine(stage, ExportName), receipt.ExportSha256);
            var export = ReadExport(File.ReadAllBytes(Path.Combine(stage, ExportName)));
            WriteCompatibilityCopy(stage, export);
            CopyVerified(Path.Combine(backup, DbName), Path.Combine(stage, DbName), receipt.DatabaseSha256);
            if (receipt.WalSha256 is not null)
                CopyVerified(Path.Combine(backup, WalName), Path.Combine(stage, WalName), receipt.WalSha256);
            var restored = Path.Combine(stage, "restored.db");
            CopyVerified(Path.Combine(backup, "restored.db"), restored, receipt.RestoredSha256);
            var proof = Path.Combine(stage, "verify.db");
            if (RestoreDatabase(stage, proof) != receipt.ConnectionCount)
                throw new InvalidDataException("Restored connection count differs.");
            CompareDatabases(proof, restored);
            File.Delete(proof);
            Directory.Move(stage, destination);
            return destination;
        }
        finally { DeleteStaging(stage); }
    }

    private static void WriteCompatibilityCopy(string stage, Export export)
    {
        // The unmodified 1.0.10 loader interprets every numeric address without an area as HR.
        // Keep the original snapshot intact, including both keys, and provide a separate projection.
        var profiles = export.V2 is not null ? LegacyProfileSnapshot.Decode(LegacyProfileSnapshot.V2, export.V2)
            : LegacyProfileSnapshot.Decode(LegacyProfileSnapshot.V1, export.V1!);
        var data = JsonSerializer.SerializeToNode(profiles, Json)!.AsArray();
        foreach (var profile in data)
        {
            if ((string?)profile!["protocol"] != "Modbus TCP") continue;
            foreach (var table in profile["watchTables"]!.AsArray())
            foreach (var row in table!["registers"]!.AsArray())
            {
                var address = (string)row!["address"]!;
                if (!address.All(char.IsAsciiDigit) || !int.TryParse(address, out var n)) continue;
                var area = LegacyProfileSnapshot.NumericArea(n);
                if (area is not null) row["area"] = area;
            }
        }
        WriteNew(Path.Combine(stage, "profiles-v2-compatible.json"), JsonSerializer.SerializeToUtf8Bytes(data, Json));
    }

    private static IEnumerable<string> Sidecars(string db) =>
        new[] { db + "-wal", db + "-shm", db + "-journal" }.Where(Path.Exists);

    private static void VerifyStandalone(string path, string hash)
    {
        if (Sidecars(path).Any()) throw new InvalidDataException($"Unexpected SQLite sidecar for {Path.GetFileName(path)}.");
        VerifyHash(path, hash);
    }

    private static void VerifyWal(string folder, string? hash)
    {
        string wal = Path.Combine(folder, WalName);
        if (hash is not null) VerifyHash(wal, hash);
        else if (Path.Exists(wal)) throw new InvalidDataException("Unexpected WAL beside database.");
        var journal = Path.Combine(folder, DbName + "-journal");
        if (Path.Exists(journal) && new FileInfo(journal).Length != 0)
            throw new InvalidDataException("Pending SQLite journal. Recover a separate copy before exporting.");
    }

    private static void CopyVerified(string source, string destination, string hash)
    {
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            input.CopyTo(output);
            output.Flush(true);
        }
        VerifyHash(destination, hash);
    }

    private static string FileDigest(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void VerifyHash(string path, string expected)
    {
        if (!string.Equals(FileDigest(path), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"SHA-256 mismatch for {Path.GetFileName(path)}.");
    }
}
