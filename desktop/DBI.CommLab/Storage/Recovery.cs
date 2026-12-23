using System.IO;
using System.Text.Json;

namespace DBI.CommLab.Storage;

public enum RecoverySource { Previous, Import }

public sealed partial class WorkspaceStore
{
    private bool IsImported => new[] { "backup", "receipt.json", "connections.db" }
        .Any(item => Path.Exists(Path.Combine(Current, item)));

    // Only user-selected recovery can repair damaged native files. A readable revision always wins.
    public string Recover(RecoverySource source)
    {
        using var writer = AcquireWriter();
        if (!Directory.Exists(Current)) throw new IOException("No workspace to recover.");
        var receipt = IsImported ? VerifyBackup() : null;
        var db = Path.Combine(Current, "connections.db");
        var backup = Path.Combine(Current, "backup");
        var repair = new Dictionary<string, (byte[] Bytes, string? Prior)>();
        byte[]? current = File.Exists(Workspace) ? File.ReadAllBytes(Workspace) : null;
        try { _ = ReadDocument(current ?? throw new InvalidDataException()); }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException)
        {
            string path = source switch
            {
                RecoverySource.Import when receipt != null => Path.Combine(backup, "workspace.json"),
                RecoverySource.Previous => Path.Combine(Current, "workspace.previous.json"),
                _ => throw new InvalidOperationException("No verified import backup.")
            };
            var valid = File.ReadAllBytes(path);
            _ = ReadDocument(valid);
            if (source == RecoverySource.Import && Digest(valid) != receipt!.SourceWorkspaceSha256)
                throw new InvalidDataException("Import backup changed.");
            repair.Add(Workspace, (valid, current is null ? null : Digest(current)));
        }
        var sidecars = receipt == null ? [] : Sidecars(db).ToArray();
        if (receipt != null)
        {
            var hash = File.Exists(db) ? FileDigest(db) : null;
            if (hash != receipt.RestoredSha256 || sidecars.Length > 0)
            {
                var valid = File.ReadAllBytes(Path.Combine(backup, "restored.db"));
                if (Digest(valid) != receipt.RestoredSha256) throw new InvalidDataException("Database backup changed.");
                repair.Add(db, (valid, hash));
            }
        }
        if (repair.Count == 0) throw new InvalidOperationException("Workspace is readable. No changes made.");

        // Before any repair, verify independent copies of all affected files and post-import edits.
        var preserved = Path.Combine(Root, "preserved-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(preserved);
        foreach (var file in Directory.EnumerateFiles(Current))
            CopyVerified(file, Path.Combine(preserved, Path.GetFileName(file)), FileDigest(file));
        foreach (var sidecar in sidecars)
        {
            VerifyHash(sidecar, FileDigest(Path.Combine(preserved, Path.GetFileName(sidecar))));
            File.Move(sidecar, Path.Combine(preserved, "detached-" + Path.GetFileName(sidecar)));
        }
        foreach (var (file, (bytes, prior)) in repair)
        {
            var temp = Path.Combine(Current, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                WriteNew(temp, bytes);
                if (prior is null) File.Move(temp, file);
                else
                {
                    VerifyHash(Path.Combine(preserved, Path.GetFileName(file)), prior);
                    VerifyHash(file, prior);
                    File.Replace(temp, file, null);
                }
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        _ = Load();
        return preserved;
    }
}
