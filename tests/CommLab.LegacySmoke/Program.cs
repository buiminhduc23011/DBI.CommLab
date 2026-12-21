using System.Text.Json;
using Backend.Data;
using DBI.CommLab.Legacy;
using DBI.CommLab.Storage;
using Microsoft.Data.Sqlite;

if (args.Length != 2 || args[0] is not ("seed" or "verify")) return 2;
string root = Path.GetFullPath(args[1]);
if (!File.Exists(Path.Combine(root, ".fixture"))) throw new InvalidDataException("Isolated fixture workspace required.");
if (args[0] == "seed")
{
    var path = Path.Combine(root, "db", "plc-test-studio.db");
    if (File.Exists(path)) throw new IOException("New fixture required.");
    var db = new Database(new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["Storage:SqlitePath"] = path }).Build());
    new MigrationRunner(db).Run();
    using var c = db.OpenConnection();
    using var q = c.CreateCommand();
    q.CommandText = "UPDATE connections SET name='Động cơ thử' WHERE id='conn-demo-modbus-tcp'";
    if (q.ExecuteNonQuery() != 1) throw new InvalidDataException("1.x seed row missing.");
    return 0;
}

var source = Path.Combine(root, "export", "commtest.json");
using var json = JsonDocument.Parse(File.ReadAllBytes(source));
var raw = json.RootElement.GetProperty("v2").GetString()!;
if (raw != File.ReadAllText(Path.Combine(root, "expected-v2.json")))
    throw new InvalidDataException("Exporter did not preserve Chromium bytes.");
var expected = LegacyProfileSnapshot.Decode(LegacyProfileSnapshot.V2, raw);
var store = new WorkspaceStore(Path.Combine(root, "native"));
var first = store.Import(source);
if (first.AlreadyImported || !store.Import(source).AlreadyImported || first.ConnectionCount != 1)
    throw new InvalidOperationException("Import count or retry mismatch.");
var profiles = store.Load().Profiles;
var tags = profiles.Single().WatchTables.Single().Registers;
if (JsonSerializer.Serialize(profiles) != JsonSerializer.Serialize(expected) ||
    tags.Count != 2 || tags[0].Address != "00017" || tags[1].Address != "40082" ||
    tags[0].TagName != "Van_Thử_17" || tags[1].TagName != "Torque_QA_82" ||
    tags[0].Value != "1" || tags[1].Value != "3721" || tags.Any(t => t.Quality != "N/A"))
    throw new InvalidDataException("Imported rows differ.");
var rollback = store.RollbackCopy(root);
using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
{
    DataSource = Path.Combine(rollback, "plc-test-studio.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
}.ToString());
connection.Open();
using var cmd = connection.CreateCommand();
cmd.CommandText = "SELECT name FROM connections WHERE id='conn-demo-modbus-tcp'";
if ((string?)cmd.ExecuteScalar() != "Động cơ thử") throw new InvalidDataException("SQLite rollback mismatch.");
File.WriteAllText(Path.Combine(root, "rollback.path"), rollback);
Console.WriteLine("PASS raw Chromium v2 + offline native import, retry, verified SQLite restore.");
return 0;
