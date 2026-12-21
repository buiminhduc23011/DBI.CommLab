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
        string RestoredSha256, int ProfileCount, int ConnectionCount);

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
            VerifyHash(Path.Combine(Current, "connections.db"), existing.RestoredSha256);
            var saved = Load();
            return new(saved.Profiles.Count, existing.ConnectionCount, true);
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
            var receipt = new Receipt(Digest(bytes), export.DatabaseSha256, export.WalSha256,
                dbHash, profiles.Count, connections);
            WriteNew(Path.Combine(stage, "receipt.json"), JsonSerializer.SerializeToUtf8Bytes(receipt, Json));

            // Exercise the restore path before making any native workspace visible.
            VerifyBackup(stage);
            CopyVerified(consistent, Path.Combine(stage, "connections.db"), dbHash);
            WriteNew(Path.Combine(stage, "workspace.json"), workspaceBytes);
            var reloaded = ReadDocument(File.ReadAllBytes(Path.Combine(stage, "workspace.json")));
            if (!JsonSerializer.SerializeToUtf8Bytes(reloaded, Json).AsSpan().SequenceEqual(workspaceBytes))
                throw new InvalidDataException("Profile round trip changed data.");
            beforeCommit?.Invoke();
            VerifyHash(exportPath, receipt.ExportSha256);
            VerifyHash(sourceDb, export.DatabaseSha256);
            VerifyWal(source, export.WalSha256);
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
        VerifyHash(Path.Combine(backup, "restored.db"), receipt.RestoredSha256);
        return receipt;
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
                var area = n switch
                {
                    >= 1 and <= 9999 => "COIL",
                    >= 10001 and <= 19999 => "DI",
                    >= 30001 and <= 39999 => "IR",
                    >= 40001 and <= 49999 => "HR",
                    _ => null
                };
                if (area is not null) row["area"] = area;
            }
        }
        WriteNew(Path.Combine(stage, "profiles-v2-compatible.json"), JsonSerializer.SerializeToUtf8Bytes(data, Json));
    }

    private static void VerifyWal(string folder, string? hash)
    {
        string wal = Path.Combine(folder, WalName);
        if (hash is not null) VerifyHash(wal, hash);
        else if (Path.Exists(wal)) throw new InvalidDataException("Unexpected WAL beside database.");
        if (Path.Exists(Path.Combine(folder, DbName + "-journal")))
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
