using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Backend.Data;
using DBI.CommLab.Legacy;
using DBI.CommLab.Storage;
using Microsoft.Data.Sqlite;

namespace CommLab.Tests;

public sealed class MigrationTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("CommLab-Đường-dẫn-");
    private string Root => Path.Combine(_temp.FullName, "native");
    private string DatabaseFile => Path.Combine(_temp.FullName, "plc-test-studio.db");
    private string ExportFile => Path.Combine(_temp.FullName, "commtest.json");
    public void Dispose() => _temp.Delete(true);

    private const string V1 = """
        [{"name":"Legacy","protocol":"Modbus TCP","host":"127.0.0.1","port":502,"id":"legacy","registers":[
          {"id":"x","tagName":"Motor_Run","area":"COIL","address":1,"value":"1","dataType":"Bool","rwMode":"W"},
          {"id":"y","tagName":"Line_Speed","area":"HR","address":1,"value":1450,"dataType":"short"}]}]
        """;
    private const string V2 = """
        [{"name":"Bơm ђ","id":"001","host":"127.0.0.1","port":1502,"pollIntervalMs":850,
        "protocol":"Modbus TCP","stationId":7,"watchTables":[
          {"name":"Giám sát","id":"a","registers":[{"id":"b","tagName":"Motor_Run","address":"00001","dataType":"Bool","value":"0","rwMode":"W","quality":"Good","lastUpdate":"13:01:32"}]},
          {"name":"Giám sát","id":"d","registers":[{"id":"e","tagName":"Line_Speed","address":"40001","dataType":"Int16","value":"1450","rwMode":"R"}]}]},
        {"id":"s7","name":"Siemens","protocol":"Siemens S7-1500","host":"127.0.0.1","port":102,"rack":1,"slot":3,"watchTables":[]},
        {"id":"fx","name":"Mitsubishi","protocol":"Mitsubishi FX5U","host":"127.0.0.1","port":5007,"networkNo":2,"stationNo":12,"watchTables":[]}]
        """;

    private static void SeedLegacy(string dbPath)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Storage:SqlitePath"] = dbPath }).Build();
        var db = new Database(config);
        new MigrationRunner(db).Run();
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO connections VALUES('qa','Bơm 1','Modbus TCP','fluentmodbus',
            '{"host":"127.0.0.1","port":1502,"unitId":7}','connected','2026','2026')
            """;
        command.ExecuteNonQuery();
        SqliteConnection.ClearPool(connection);
    }

    private static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private void Export(string? v1, string? v2, string origin = "file://")
    {
        File.WriteAllText(ExportFile, JsonSerializer.Serialize(new
        {
            schemaVersion = 1, origin, v1, v2,
            databaseSha256 = File.Exists(DatabaseFile) ? Hash(DatabaseFile) : new string('A', 64),
            walSha256 = File.Exists(DatabaseFile + "-wal") ? Hash(DatabaseFile + "-wal") : null
        }));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void PreservesOrderFieldsAndRawSourcesAcrossRetryAndRollback(bool v1, bool v2)
    {
        SeedLegacy(DatabaseFile);
        Export(v1 ? V1 : null, v2 ? V2 : null);
        var source = (Hash(ExportFile), Hash(DatabaseFile));
        var store = new WorkspaceStore(Root);
        var first = store.Import(ExportFile);
        Assert.False(first.AlreadyImported);
        Assert.Equal(2, first.ConnectionCount);
        Assert.True(store.Import(ExportFile).AlreadyImported);
        var profiles = new WorkspaceStore(Root).Load().Profiles;
        var p = profiles[0];
        if (v2)
        {
            Assert.Equal(["001", "s7", "fx"], profiles.Select(x => x.Id));
            Assert.Equal(("Bơm ђ", 1502, 7, 850), (p.Name, p.Port, p.StationId, p.PollIntervalMs));
            Assert.Equal((1, 3), (profiles[1].Rack, profiles[1].Slot));
            Assert.Equal((2, 12), (profiles[2].NetworkNo, profiles[2].StationNo));
            Assert.Equal(["a", "d"], p.WatchTables.Select(x => x.Id));
            Assert.Equal("13:01:32", p.WatchTables[0].Registers[0].LastUpdate);
        }
        else Assert.Equal("legacy", Assert.Single(profiles).Id);
        var tags = p.WatchTables.SelectMany(t => t.Registers).ToList();
        Assert.Equal(v2 ? new[] { "b", "e" } : ["x", "y"], tags.Select(r => r.Id));
        Assert.Equal(["00001", "40001"], tags.Select(r => r.Address));
        Assert.Equal(["W", "R"], tags.Select(r => r.RwMode));
        Assert.Equal(["Bool", "Int16"], tags.Select(r => r.DataType));
        Assert.Equal("1450", tags[1].Value);
        Assert.All(tags, r => Assert.Equal("N/A", r.Quality));
        var restored = store.RollbackCopy(_temp.FullName);
        Assert.Equal(source.Item1, Hash(Path.Combine(restored, "commtest.json")));
        Assert.Equal("Bơm 1", Query(Path.Combine(restored, "plc-test-studio.db"), "SELECT name FROM connections WHERE id='qa'"));
        Assert.Equal(source, (Hash(ExportFile), Hash(DatabaseFile)));
        Assert.Equal(source.Item2, Hash(Path.Combine(Root, "current", "backup", "plc-test-studio.db")));
    }

    [Fact]
    public void IntentionalEmptyV2WinsAndDifferentImportNeverOverwrites()
    {
        SeedLegacy(DatabaseFile);
        Export(V1, "[]");
        var store = new WorkspaceStore(Root);
        Assert.Equal(0, store.Import(ExportFile).ProfileCount);
        Export(V1, V2);
        Assert.Throws<IOException>(() => store.Import(ExportFile));
        Assert.Empty(store.Load().Profiles);
    }

    [Theory]
    [InlineData(null, null, "file://")]
    [InlineData(null, "{", "file://")]
    [InlineData(V1, "", "file://")]
    [InlineData(V1, V2, "https://unrelated.invalid")]
    [InlineData("bad", V2, "file://")]
    public void RejectsUnknownMissingOrDamagedExportWithoutTouchingSource(string? v1, string? v2, string origin)
    {
        SeedLegacy(DatabaseFile);
        Export(v1, v2, origin);
        var source = (Hash(ExportFile), Hash(DatabaseFile));
        Assert.ThrowsAny<Exception>(() => new WorkspaceStore(Root).Import(ExportFile));
        Assert.False(Directory.Exists(Path.Combine(Root, "current")));
        Assert.Equal(source, (Hash(ExportFile), Hash(DatabaseFile)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("changed")]
    [InlineData("empty-schema")]
    public void DatabaseMustBePresentConsistentAndMatchExport(string issue)
    {
        if (issue == "corrupt") File.WriteAllBytes(DatabaseFile, [0, 4, 7]);
        if (issue == "empty-schema") Query(DatabaseFile, "CREATE TABLE unrelated(i INTEGER)", true);
        if (issue == "changed") SeedLegacy(DatabaseFile);
        Export(null, V2);
        if (issue == "changed") File.AppendAllText(DatabaseFile, "damage");
        var before = File.Exists(DatabaseFile) ? Hash(DatabaseFile) : null;
        Assert.ThrowsAny<Exception>(() => new WorkspaceStore(Root).Import(ExportFile));
        Assert.Equal(before, File.Exists(DatabaseFile) ? Hash(DatabaseFile) : null);
        Assert.False(Directory.Exists(Path.Combine(Root, "current")));
    }

    [Fact]
    public void RollbackCreatesSeparateAreaHintsForOldNumericNormalizer()
    {
        SeedLegacy(DatabaseFile);
        Export(V1, V2);
        var store = new WorkspaceStore(Root);
        store.Import(ExportFile);
        var restored = store.RollbackCopy(_temp.FullName);
        using var compatibility = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(restored, "profiles-v2-compatible.json")));
        var tables = compatibility.RootElement[0].GetProperty("watchTables");
        Assert.Equal("COIL", tables[0].GetProperty("registers")[0].GetProperty("area").GetString());
        Assert.Equal("HR", tables[1].GetProperty("registers")[0].GetProperty("area").GetString());
        Assert.Equal(Hash(ExportFile), Hash(Path.Combine(restored, "commtest.json")));
    }

    [Theory]
    [InlineData(24)]
    [InlineData(48)]
    [InlineData(61)]
    public void RefusesWalWithDamagedHeaderOrFrameInsteadOfImportingStaleRows(int offset)
    {
        var active = Path.Combine(_temp.FullName, "active.db");
        SeedLegacy(active);
        using var connection = Open(active, true);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; UPDATE connections SET name='Last revision' WHERE id='qa'";
        command.ExecuteNonQuery();
        File.Copy(active, DatabaseFile);
        var walPath = DatabaseFile + "-wal";
        File.Copy(active + "-wal", walPath);
        var bytes = File.ReadAllBytes(walPath);
        bytes[offset] ^= 42;
        File.WriteAllBytes(walPath, bytes);
        Export(null, V2);
        Assert.Throws<InvalidDataException>(() => new WorkspaceStore(Root).Import(ExportFile));
        Assert.Equal(bytes, File.ReadAllBytes(walPath));
        Assert.False(Directory.Exists(Path.Combine(Root, "current")));
    }

    [Fact]
    public void DamagedV2IsNotRepairedByLegacyDefaults()
    {
        SeedLegacy(DatabaseFile);
        foreach (var broken in new[] {
            V2.Replace("watchTables", "watchtables"), V2.Replace("rwMode", "readWrite"),
            V2.Replace("\"id\":\"001\",", ""), V2.Replace("\"id\":\"a\",", ""),
            V2.Replace("\"id\":\"b\",", ""), V2.Replace("\"value\":\"1450\",", ""),
            V2.Replace("\"rwMode\":\"R\"", "\"rwMode2\":\"R\""),
            V2.Replace("\"stationId\":7", "\"stationId\":999"), V2.Replace("\"networkNo\":2", "\"networkNo\":256"),
            V2.Replace("\"stationNo\":12", "\"stationNo\":-1"), V2.Replace("\"rack\":1", "\"rack\":16"),
            V2.Replace("\"slot\":3", "\"slot\":32"), V2.Replace("850", "199"),
            V2.Replace("stationId", "stationID"), V2.Replace("\"dataType\":\"Int16\",", "")
        })
        {
            Export(V1, broken);
            var original = File.ReadAllBytes(ExportFile);
            Assert.Throws<JsonException>(() => new WorkspaceStore(Root).Import(ExportFile));
            Assert.Equal(original, File.ReadAllBytes(ExportFile));
            Assert.False(Directory.Exists(Path.Combine(Root, "current")));
        }
        Export(V1, V2.Replace("\"stationId\":7", "\"stationId\":255").Replace("\"rack\":1", "\"rack\":0")
            .Replace("\"slot\":3", "\"slot\":31").Replace("\"networkNo\":2", "\"networkNo\":255")
            .Replace("\"stationNo\":12", "\"stationNo\":0").Replace("850", "200"));
        Assert.Equal(3, new WorkspaceStore(Root).Import(ExportFile).ProfileCount);
    }

    [Theory]
    [InlineData("endpoint_json='{'")]
    [InlineData("endpoint_json='null'")]
    [InlineData("endpoint_json='[]'")]
    [InlineData("name='   '")]
    [InlineData("driver_key=''")]
    [InlineData("status=''")]
    public void RejectsUnreadableSqliteRowEvenIfIntegrityCheckPasses(string corruption)
    {
        SeedLegacy(DatabaseFile);
        Query(DatabaseFile, $"UPDATE connections SET {corruption} WHERE id='qa'", true);
        Export(null, V2);
        var before = Hash(DatabaseFile);
        var error = Assert.Throws<InvalidDataException>(() => new WorkspaceStore(Root).Import(ExportFile));
        Assert.Contains("qa", error.Message);
        Assert.Equal(before, Hash(DatabaseFile));
        Assert.False(Directory.Exists(Path.Combine(Root, "current")));
    }

    [Theory]
    [InlineData("backup/commtest.json")]
    [InlineData("connections.db")]
    [InlineData("backup/plc-test-studio.db")]
    [InlineData("workspace.json")]
    [InlineData("receipt.json")]
    public void StageIsVerifiedAfterLastInterruptionPoint(string destination)
    {
        SeedLegacy(DatabaseFile);
        Export(null, V2);
        var store = new WorkspaceStore(Root);
        Assert.ThrowsAny<Exception>(() => store.Import(ExportFile, () =>
        {
            var stage = Directory.GetDirectories(Root, ".incomplete-*").Single();
            File.AppendAllText(Path.Combine(stage, destination), " ");
        }));
        Assert.False(Directory.Exists(Path.Combine(Root, "current")));
        Assert.False(store.Import(ExportFile).AlreadyImported);
    }

    [Fact]
    public void CleanTruncatedJournalIsNotAPendingTransaction()
    {
        SeedLegacy(DatabaseFile);
        Query(DatabaseFile, "PRAGMA journal_mode=TRUNCATE; UPDATE connections SET name='ok' WHERE id='qa'", true);
        var journal = DatabaseFile + "-journal";
        Assert.Equal(0, new FileInfo(journal).Length);
        Export(null, V2);
        var store = new WorkspaceStore(Root);
        Assert.Throws<InvalidDataException>(() => store.Import(ExportFile, () => File.WriteAllText(journal, "hot")));
        Assert.Throws<InvalidDataException>(() => store.Import(ExportFile));
        File.WriteAllBytes(journal, []);
        Assert.False(store.Import(ExportFile).AlreadyImported);
        Assert.Equal(0, new FileInfo(journal).Length);
    }

    [Theory]
    [InlineData("profileCount", 3)]
    [InlineData("connectionCount", 2)]
    public void ReceiptCountMismatchBlocksRetryAndRollback(string field, int count)
    {
        SeedLegacy(DatabaseFile);
        Export(null, V2);
        var store = new WorkspaceStore(Root);
        store.Import(ExportFile);
        var path = Path.Combine(Root, "current", "receipt.json");
        var receipt = File.ReadAllText(path);
        File.WriteAllText(path, receipt.Replace($"\"{field}\": {count}", $"\"{field}\": 5"));
        Assert.Throws<InvalidDataException>(() => store.Import(ExportFile));
        Assert.Throws<InvalidDataException>(() => store.RollbackCopy(_temp.FullName));
    }

    [Fact]
    public void LoadDetectsMissingImportedDatabaseAndReceipt()
    {
        SeedLegacy(DatabaseFile);
        Export(null, V2);
        var store = new WorkspaceStore(Root);
        store.Import(ExportFile);
        File.Delete(Path.Combine(Root, "current", "connections.db"));
        Assert.ThrowsAny<IOException>(() => store.Load());
        File.Delete(Path.Combine(Root, "current", "receipt.json"));
        Assert.ThrowsAny<IOException>(() => store.Load());
    }

    [Fact]
    public void ExplicitRecoveryPreservesDamagedFileAndUnrelatedNativeEdits()
    {
        SeedLegacy(DatabaseFile);
        Export(V1, V2);
        var store = new WorkspaceStore(Root);
        store.Import(ExportFile);
        var workspace = store.Load();
        workspace.Profiles[1].Name = "Post-migration edit";
        store.Save(workspace);
        var current = Path.Combine(Root, "current");
        var db = Path.Combine(current, "connections.db");
        File.WriteAllText(db, "broken");
        Assert.Throws<InvalidDataException>(() => store.Load());
        var saved = store.Recover(RecoverySource.Import);
        Assert.Equal("broken", File.ReadAllText(Path.Combine(saved, "connections.db")));
        Assert.Equal("Post-migration edit", store.Load().Profiles[1].Name);
        Assert.Equal("Bơm 1", Query(db, "SELECT name FROM connections WHERE id='qa'"));
        var doc = Path.Combine(current, "workspace.json");
        File.WriteAllText(doc, "{");
        var second = store.Recover(RecoverySource.Import);
        Assert.Equal("{", File.ReadAllText(Path.Combine(second, "workspace.json")));
        Assert.Equal("Siemens", store.Load().Profiles[1].Name);
        Assert.Throws<InvalidOperationException>(() => store.Recover(RecoverySource.Import));
    }

    [Fact]
    public void ExplicitPreviousRecoveryRejectsInvalidBackupThenRestoresLastReadableRevision()
    {
        var store = new WorkspaceStore(Root);
        var workspace = store.Load();
        workspace.Profiles.AddRange(LegacyProfileSnapshot.Decode(LegacyProfileSnapshot.V2, V2));
        store.Save(workspace);
        workspace.Profiles[0].Name = "Second";
        store.Save(workspace);
        var current = Path.Combine(Root, "current");
        var doc = Path.Combine(current, "workspace.json");
        var previous = Path.Combine(current, "workspace.previous.json");
        var before = File.ReadAllBytes(previous);
        File.WriteAllText(doc, "broken");
        File.WriteAllText(previous, "{");
        Assert.ThrowsAny<Exception>(() => store.Recover(RecoverySource.Previous));
        Assert.Equal("broken", File.ReadAllText(doc));
        File.WriteAllBytes(previous, before);
        var copy = store.Recover(RecoverySource.Previous);
        Assert.Equal("broken", File.ReadAllText(Path.Combine(copy, "workspace.json")));
        Assert.Equal("Bơm ђ", store.Load().Profiles[0].Name);
        Assert.Equal(before, File.ReadAllBytes(previous));
    }

    [Fact]
    public void RetryDoesNotReportSuccessIfNativeDatabaseWasDamagedButRollbackStillWorks()
    {
        SeedLegacy(DatabaseFile);
        Export(V1, V2);
        var store = new WorkspaceStore(Root);
        store.Import(ExportFile);
        var db = Path.Combine(Root, "current", "connections.db");
        File.AppendAllText(db, "damage");
        Assert.Throws<InvalidDataException>(() => store.Import(ExportFile));
        var copy = store.RollbackCopy(_temp.FullName);
        Assert.Equal("Bơm 1", Query(Path.Combine(copy, "restored.db"), "SELECT name FROM connections WHERE id='qa'"));
    }

    [Fact]
    public void SaltCorruptionOnLastWalFrameMustNotDropLatestCommit()
    {
        var active = Path.Combine(_temp.FullName, "active.db");
        SeedLegacy(active);
        using var connection = Open(active, true);
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            UPDATE connections SET name='Previous' WHERE id='qa';
            UPDATE connections SET name='Latest' WHERE id='qa';
            """;
        command.ExecuteNonQuery();
        File.Copy(active, DatabaseFile);
        var walPath = DatabaseFile + "-wal";
        File.Copy(active + "-wal", walPath);
        var bytes = File.ReadAllBytes(walPath);
        int page = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(8));
        Assert.True(bytes.Length >= 32 + (page + 24) * 2);
        bytes[bytes.Length - page - 16] ^= 1;
        File.WriteAllBytes(walPath, bytes);
        Export(null, V2);
        Assert.Throws<InvalidDataException>(() => new WorkspaceStore(Root).Import(ExportFile));
        Assert.Equal(bytes, File.ReadAllBytes(walPath));
        Assert.False(Directory.Exists(Path.Combine(Root, "current")));
    }

    [Fact]
    public void CommittedWalIsIncludedAndRawFilesRemainByteIdentical()
    {
        SeedLegacy(DatabaseFile);
        using var connection = Open(DatabaseFile, true);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; UPDATE connections SET name='Máy 3' WHERE id='qa'";
        command.ExecuteNonQuery();
        var wal = DatabaseFile + "-wal";
        Assert.True(new FileInfo(wal).Length > 0);
        Export(V1, V2);
        var before = (Hash(DatabaseFile), Hash(wal));
        var store = new WorkspaceStore(Root);
        store.Import(ExportFile);
        Assert.Equal(before, (Hash(DatabaseFile), Hash(wal)));
        var copy = store.RollbackCopy(_temp.FullName);
        Assert.Equal("Máy 3", Query(Path.Combine(copy, "plc-test-studio.db"), "SELECT name FROM connections WHERE id='qa'"));
        Assert.Equal("Máy 3", Query(Path.Combine(Root, "current", "connections.db"), "SELECT name FROM connections WHERE id='qa'"));
    }

    [Fact]
    public void InterruptedImportAndWriteDenialAreRetryableAndDoNotAlterLegacy()
    {
        SeedLegacy(DatabaseFile);
        Export(V1, V2);
        var before = (Hash(DatabaseFile), Hash(ExportFile));
        using var deny = new FileStream(DatabaseFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.ThrowsAny<IOException>(() => new WorkspaceStore(Root).Import(ExportFile));
        deny.Dispose();
        var blocked = Path.Combine(_temp.FullName, "cannot-write");
        File.WriteAllText(blocked, "occupied");
        Assert.ThrowsAny<IOException>(() => new WorkspaceStore(blocked).Import(ExportFile));
        Assert.Throws<UnauthorizedAccessException>(() =>
            new WorkspaceStore(Root).Import(ExportFile, () => throw new UnauthorizedAccessException("Test interruption before commit")));
        Assert.False(Directory.Exists(Path.Combine(Root, "current")));
        Assert.Equal(before, (Hash(DatabaseFile), Hash(ExportFile)));
        var store = new WorkspaceStore(Root);
        Assert.False(store.Import(ExportFile).AlreadyImported);
        Assert.True(store.Import(ExportFile).AlreadyImported);
        Assert.Equal(3, store.Load().Profiles.Count);
    }

    [Fact]
    public void DamagedBackupOrWorkspaceNeverFallsBackToSamples()
    {
        SeedLegacy(DatabaseFile);
        Export(V1, V2);
        var store = new WorkspaceStore(Root);
        store.Import(ExportFile);
        var doc = store.Load();
        var path = Path.Combine(Root, "current", "workspace.json");
        var backup = Path.Combine(Root, "current", "backup", "commtest.json");
        File.AppendAllText(backup, "damage");
        Assert.Throws<InvalidDataException>(() => store.RollbackCopy(_temp.FullName));
        Assert.Throws<InvalidDataException>(() => store.Import(ExportFile));
        File.WriteAllText(path, "{");
        Assert.ThrowsAny<Exception>(() => store.Load());
        Assert.ThrowsAny<Exception>(() => store.Save(doc));
        Assert.Equal("{", File.ReadAllText(path));
    }

    [Fact]
    public void SavesRequireAnUnchangedReadableRevisionAndKeepLastVerifiedCopy()
    {
        var store = new WorkspaceStore(Root);
        var doc = store.Load();
        doc.Profiles.AddRange(LegacyProfileSnapshot.Decode(LegacyProfileSnapshot.V2, V2));
        store.Save(doc);
        var other = new WorkspaceStore(Root);
        var stale = other.Load();
        doc.Profiles[0].Name = "Updated";
        store.Save(doc);
        Assert.Throws<IOException>(() => other.Save(stale));
        var previous = File.ReadAllText(Path.Combine(Root, "current", "workspace.previous.json"));
        Assert.Contains("001", previous);
        Assert.DoesNotContain("Updated", previous);
        Assert.Equal("Updated", store.Load().Profiles[0].Name);
    }

    [Theory]
    [InlineData(" 00001 ", null, "00001")]
    [InlineData(" 000001", null, "000001")]
    [InlineData(" 00001 ", "COIL", "00001")]
    [InlineData("000001", "COIL", "000001")]
    [InlineData("00001", "HR", null)]
    [InlineData("40001", "COIL", null)]
    [InlineData("40001", "IR", null)]
    public void CanonicalAreaAndPastedWhitespace(string address, string? area, string? expected)
    {
        SeedLegacy(DatabaseFile);
        var hint = area == null ? "" : $",\"area\":\"{area}\"";
        Export(V1, V2.Replace("\"00001\"", $"\"{address}\"{hint}"));
        var store = new WorkspaceStore(Root);
        if (expected is null)
        {
            Assert.Throws<JsonException>(() => store.Import(ExportFile));
            Assert.False(Directory.Exists(Path.Combine(Root, "current")));
            return;
        }
        store.Import(ExportFile);
        Assert.Equal(expected, store.Load().Profiles.First().WatchTables.First().Registers.Single().Address);
    }

    [Theory]
    [InlineData("connections.db", "-wal")]
    [InlineData("connections.db", "-journal")]
    [InlineData("backup/restored.db", "-wal")]
    [InlineData("backup/restored.db", "-journal")]
    public void RejectsInjectedSidecarsOnStandaloneDatabases(string file, string suffix)
    {
        SeedLegacy(DatabaseFile);
        Export(V1, V2);
        var store = new WorkspaceStore(Root);
        var copy = Path.Combine(_temp.FullName, "other.db");
        File.Copy(DatabaseFile, copy);
        using var connection = Open(copy, true);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL; UPDATE connections SET name='Injected' WHERE id='qa'";
        cmd.ExecuteNonQuery();
        var snapshot = copy + ".wal.copy";
        File.Copy(copy + "-wal", snapshot);
        var payload = File.ReadAllBytes(snapshot);
        Assert.Throws<InvalidDataException>(() => store.Import(ExportFile, () =>
            File.WriteAllBytes(Path.Combine(Directory.GetDirectories(Root, ".incomplete-*").Single(), file + suffix), payload)));
        Assert.False(Directory.Exists(Path.Combine(Root, "current")));
        store.Import(ExportFile);
        var sidecar = Path.Combine(Root, "current", file + suffix);
        File.WriteAllBytes(sidecar, payload);
        Assert.Throws<InvalidDataException>(() => store.Load());
        Assert.Throws<InvalidDataException>(() => store.Import(ExportFile));
        if (file == "connections.db")
        {
            var saved = store.Recover(RecoverySource.Import);
            Assert.Equal(payload, File.ReadAllBytes(Path.Combine(saved, file + suffix)));
            Assert.False(File.Exists(sidecar));
            Assert.Equal(3, store.Load().Profiles.Count);
            Assert.Equal("Bơm 1", Query(Path.Combine(Root, "current", file), "SELECT name FROM connections WHERE id='qa'"));
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => store.Recover(RecoverySource.Import));
            Assert.Throws<InvalidDataException>(() => store.RollbackCopy(_temp.FullName));
            Assert.Equal(payload, File.ReadAllBytes(sidecar));
        }
    }

    [Fact]
    public void EveryModbusAreaAtBothWidthsMatchesParserAndRollback()
    {
        SeedLegacy(DatabaseFile);
        foreach (var (low, high, area) in new[] { (1, 9999, "COIL"), (10001, 19999, "DI"),
            (30001, 39999, "IR"), (40001, 49999, "HR") })
        foreach (var n in new[] { low, high })
        foreach (var width in new[] { "D5", "D6" })
        {
            var address = n.ToString(width);
            var store = new WorkspaceStore(Path.Combine(Root, address));
            var source = V2.Replace("\"Bool\"", n < 20000 ? "\"Bool\"" : "\"Int16\"");
            Export(null, source.Replace("\"00001\"", $"\"{address}\",\"area\":\"{(area == "COIL" ? "HR" : "COIL")}\""));
            Assert.Throws<JsonException>(() => store.Import(ExportFile));
            Export(null, source.Replace("\"00001\"", $"\"{address}\",\"area\":\"{area}\""));
            store.Import(ExportFile);
            Assert.Equal(address, store.Load().Profiles[0].WatchTables[0].Registers[0].Address);
            using var projection = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(store.RollbackCopy(_temp.FullName), "profiles-v2-compatible.json")));
            var row = projection.RootElement[0].GetProperty("watchTables")[0].GetProperty("registers")[0];
            Assert.Equal(area, row.GetProperty("area").GetString());
            Assert.Equal(address, row.GetProperty("address").GetString());
        }
    }

    [Theory]
    [InlineData("000000")]
    [InlineData("10000")]
    [InlineData("020000")]
    [InlineData("30000")]
    [InlineData("040000")]
    [InlineData("050000")]
    [InlineData("100001")]
    public void RejectsOutOfAreaAddresses(string target)
    {
        SeedLegacy(DatabaseFile);
        Export(null, V2.Replace("00001", target));
        Assert.Throws<JsonException>(() => new WorkspaceStore(Root).Import(ExportFile));
    }

    [Theory]
    [InlineData("COIL", "00001")]
    [InlineData("DI", "10001")]
    [InlineData("IR", "30001")]
    [InlineData("HR", "40001")]
    public void V1RelativeConversionDependsOnStorageKeyNotShape(string area, string expected)
    {
        SeedLegacy(DatabaseFile);
        var input = V1.Replace("\"area\":\"COIL\",\"address\":1", $"\"area\":\"{area}\",\"address\":\"00001\"");
        var nested = input.Replace("\"registers\":", "\"watchTables\":[{\"name\":\"T\",\"registers\":").TrimEnd()[..^3] + "]}]}]";
        foreach (var (name, raw) in new[] { ("flat", input), ("nested", nested) })
        {
            var store = new WorkspaceStore(Path.Combine(Root, name));
            Export(raw, null);
            store.Import(ExportFile);
            Assert.Equal(expected, store.Load().Profiles[0].WatchTables[0].Registers[0].Address);
            Assert.True(store.Import(ExportFile).AlreadyImported);
        }
    }

    [Fact]
    public void V1CanonicalWithMatchingHintPreservesOriginalDigitsInBothShapes()
    {
        SeedLegacy(DatabaseFile);
        foreach (var (number, area) in new[] { ("000001", "COIL"), ("010001", "DI"), ("030001", "IR"), ("040001", "HR") })
        foreach (bool nested in new[] { true, false })
        {
            var raw = V1.Replace("\"area\":\"COIL\",\"address\":1", $"\"area\":\"{area}\",\"address\":\"{number}\"");
            if (nested) raw = raw.Replace("\"registers\":", "\"watchTables\":[{\"registers\":").TrimEnd()[..^3] + "]}]}]";
            Export(raw, null);
            var store = new WorkspaceStore(Path.Combine(Root, number + nested));
            store.Import(ExportFile);
            Assert.True(store.Import(ExportFile).AlreadyImported);
            Assert.Equal(number, store.Load().Profiles[0].WatchTables[0].Registers[0].Address);
            using var projection = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(store.RollbackCopy(_temp.FullName), "profiles-v2-compatible.json")));
            var row = projection.RootElement[0].GetProperty("watchTables")[0].GetProperty("registers")[0];
            Assert.Equal(number, row.GetProperty("address").GetString());
            Assert.Equal(area, row.GetProperty("area").GetString());
        }
    }

    [Fact]
    public void CorruptNativeRegionCannotBeCertifiedOrSavedAndCanBeRecovered()
    {
        SeedLegacy(DatabaseFile);
        Export(null, V2.Replace("00001", "000001"));
        var store = new WorkspaceStore(Root);
        store.Import(ExportFile);
        var path = Path.Combine(Root, "current", "workspace.json");
        var original = File.ReadAllText(path);
        foreach (var invalid in new[] { "000000", "10000", "020000", "30000", "040000", "050000", "100001" })
        {
            var workspace = store.Load();
            var tag = workspace.Profiles[0].WatchTables[0].Registers[0];
            Assert.Equal("000001", tag.Address);
            tag.Address = invalid;
            Assert.Throws<JsonException>(() => store.Save(workspace));
            File.WriteAllText(path, original.Replace("000001", invalid));
            Assert.Throws<JsonException>(() => store.Load());
            Assert.Throws<JsonException>(() => store.Import(ExportFile));
            var copy = store.Recover(RecoverySource.Import);
            Assert.Contains(invalid, File.ReadAllText(Path.Combine(copy, "workspace.json")));
            Assert.Equal(original, File.ReadAllText(path));
        }
    }

    [Fact]
    public void LargeSourceVerifiesAllRowsInOrder()
    {
        SeedLegacy(DatabaseFile);
        var source = LegacyProfileSnapshot.Decode(LegacyProfileSnapshot.V2, V2);
        var rows = source[0].WatchTables[0].Registers;
        for (int i = 0; i < 8000; ++i) rows.Add(new()
        {
            Id = "R" + i, TagName = "Signal" + i, Address = $"{40001+i}", Value = i.ToString()
        });
        Export(null, JsonSerializer.Serialize(source, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        var store = new WorkspaceStore(Root);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        store.Import(ExportFile);
        Console.WriteLine($"8,001 rows import {timer.ElapsedMilliseconds}ms");
        timer.Restart();
        var tags = store.Load().Profiles[0].WatchTables[0].Registers;
        Console.WriteLine($"8,001 rows verified load {timer.ElapsedMilliseconds}ms");
        Assert.Equal(rows.Select(r => (r.Id, r.TagName, r.Address, r.Value)), tags.Select(r => (r.Id, r.TagName, r.Address, r.Value)));
    }

    private static SqliteConnection Open(string path, bool write)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false,
            Mode = write ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly }.ToString());
        c.Open();
        return c;
    }

    private static string? Query(string path, string sql, bool write = false)
    {
        using var c = Open(path, write);
        using var q = c.CreateCommand();
        q.CommandText = sql;
        return q.ExecuteScalar()?.ToString();
    }
}
