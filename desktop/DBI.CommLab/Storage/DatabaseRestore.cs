using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DBI.CommLab.Storage;

public sealed partial class WorkspaceStore
{
    // SQLite opens only disposable working copies. It may recover/checkpoint a WAL or create -shm.
    private static int RestoreDatabase(string source, string destination)
    {
        var work = NewStaging(Path.GetDirectoryName(destination)!);
        try
        {
            var raw = Path.Combine(source, DbName);
            var scratch = Path.Combine(work, DbName);
            File.Copy(raw, scratch);
            if (File.Exists(raw + "-wal"))
            {
                File.Copy(raw + "-wal", scratch + "-wal");
                VerifyWalFrames(scratch + "-wal");
            }
            using var input = OpenDb(scratch, SqliteOpenMode.ReadWrite);
            using var restored = OpenDb(destination, SqliteOpenMode.ReadWriteCreate);
            CheckIntegrity(input);
            input.BackupDatabase(restored);
            using var mode = restored.CreateCommand();
            mode.CommandText = "PRAGMA journal_mode=DELETE";
            if (!string.Equals("delete", mode.ExecuteScalar()?.ToString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Cannot finalize standalone SQLite backup.");
            CheckIntegrity(restored);
            return CompareRows(input, restored);
        }
        finally { DeleteStaging(work); }
    }

    private static void VerifyWalFrames(string path)
    {
        // SQLite ignores partial WALs and can silently open a stale base DB. Refuse truncated exports.
        using var wal = File.OpenRead(path);
        if (wal.Length == 0) return;
        Span<byte> header = stackalloc byte[32];
        wal.ReadExactly(header);
        uint magic = BinaryPrimitives.ReadUInt32BigEndian(header);
        uint pageSize = BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        if (magic is not (0x377f0682 or 0x377f0683) || BinaryPrimitives.ReadUInt32BigEndian(header[4..]) != 3007000 ||
            pageSize is < 512 or > 65536 || (pageSize & (pageSize - 1)) != 0 ||
            (wal.Length - 32) % (pageSize + 24) != 0)
            throw new InvalidDataException("Invalid or incomplete SQLite WAL.");

        // SQLite file format §4.1–4.2. SQLite ignores a checksum failure and subsequent frames,
        // which would otherwise make integrity_check on the older database look successful.
        uint s0 = 0, s1 = 0;
        Accumulate(header[..24]);
        Validate(header[24..]);
        Span<byte> frame = stackalloc byte[24];
        var page = new byte[pageSize];
        while (wal.Position < wal.Length)
        {
            wal.ReadExactly(frame);
            // Without a trusted checkpoint boundary a recycled tail is indistinguishable
            // from damage to the salt on a committed frame. Require a clean export.
            if (!frame[8..16].SequenceEqual(header[16..24]))
                throw new InvalidDataException("Unverifiable WAL checkpoint. Export a clean copy.");
            if (BinaryPrimitives.ReadUInt32BigEndian(frame) == 0) throw new InvalidDataException("Invalid WAL page.");
            wal.ReadExactly(page);
            Accumulate(frame[..8]);
            Accumulate(page);
            Validate(frame[16..]);
        }

        uint Word(ReadOnlySpan<byte> bytes) => magic == 0x377f0682
            ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes);

        void Accumulate(ReadOnlySpan<byte> bytes)
        {
            for (int i = 0; i < bytes.Length; i += 8)
            {
                s0 = unchecked(s0 + Word(bytes[i..]) + s1);
                s1 = unchecked(s1 + Word(bytes[(i + 4)..]) + s0);
            }
        }

        void Validate(ReadOnlySpan<byte> check)
        {
            if (s0 != BinaryPrimitives.ReadUInt32BigEndian(check) || s1 != BinaryPrimitives.ReadUInt32BigEndian(check[4..]))
                throw new InvalidDataException("SQLite WAL checksum mismatch. Export a fresh copy.");
        }
    }

    private static SqliteConnection OpenDb(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA trusted_schema=OFF";
            command.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static void CheckIntegrity(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check";
        if (cmd.ExecuteScalar()?.ToString() != "ok") throw new InvalidDataException("SQLite integrity check failed.");
        cmd.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name IN ('connections','schema_migrations')";
        if (Convert.ToInt32(cmd.ExecuteScalar()) != 2) throw new InvalidDataException("CommTest SQLite schema missing.");
    }

    private static void CompareDatabases(string src, string dst)
    {
        using var a = OpenDb(src, SqliteOpenMode.ReadOnly);
        using var b = OpenDb(dst, SqliteOpenMode.ReadOnly);
        CheckIntegrity(a);
        CheckIntegrity(b);
        CompareRows(a, b);
    }

    private static int CompareRows(SqliteConnection a, SqliteConnection b)
    {
        Compare("SELECT id, version, applied_at FROM schema_migrations ORDER BY id");
        return Compare("SELECT id, name, protocol, driver_key, endpoint_json, status, created_at, updated_at FROM connections ORDER BY id", true);

        int Compare(string sql, bool connections = false)
        {
            using var ca = a.CreateCommand();
            using var cb = b.CreateCommand();
            ca.CommandText = cb.CommandText = sql;
            using var ar = ca.ExecuteReader();
            using var br = cb.ExecuteReader();
            int n = 0;
            while (ar.Read())
            {
                if (connections) ValidateConnection(ar, n + 1);
                if (!br.Read()) throw new InvalidDataException("Incomplete SQLite backup.");
                for (int i = 0; i < ar.FieldCount; i++)
                    if (!Equals(ar.GetValue(i), br.GetValue(i))) throw new InvalidDataException("SQLite row mismatch.");
                n++;
            }
            if (br.Read()) throw new InvalidDataException("Unexpected SQLite records in backup.");
            return n;
        }
    }

    private static void ValidateConnection(SqliteDataReader reader, int number)
    {
        var id = reader.GetValue(0) as string;
        string label = string.IsNullOrWhiteSpace(id) ? $"row {number}" : id;
        for (int i = 0; i < reader.FieldCount; i++)
            if (string.IsNullOrWhiteSpace(reader.GetValue(i) as string))
                throw new InvalidDataException($"Invalid {reader.GetName(i)} in connection {label}.");
        try
        {
            using var endpoint = JsonDocument.Parse(reader.GetString(4), new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (endpoint.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
        }
        catch (JsonException) { throw new InvalidDataException($"Invalid endpoint JSON in connection {label}."); }
    }

    private static int VerifiedConnectionCount(string path)
    {
        using var db = OpenDb(path, SqliteOpenMode.ReadOnly);
        CheckIntegrity(db);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM connections";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
}
