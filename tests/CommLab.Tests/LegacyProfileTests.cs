using System.Text.Json;
using DBI.CommLab.Legacy;

namespace CommLab.Tests;

public class LegacyProfileTests
{
    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    [InlineData("""[{"name":"X","host":"127.0.0.1","protocol":"bogus","port":502,"registers":[]}]""")]
    [InlineData("""[{"name":"X","host":"127.0.0.1","protocol":"Modbus TCP","port":502.5,"registers":[]}]""")]
    [InlineData("""[{"name":"X","host":"127.0.0.1","protocol":"Modbus TCP","port":502,"registers":[{"tagName":"A"}]}]""")]
    [InlineData("""[{"name":"X","host":"127.0.0.1","protocol":"Modbus TCP","port":502,"registers":[{"tagName":"A","address":"40001","rwMode":"RW"}]}]""")]
    [InlineData("""[{"name":"X","host":"127.0.0.1","protocol":"Modbus TCP","port":502,"registers":[{"tagName":"A","address":"40001","dataType":"bad"}]}]""")]
    [InlineData("""[{"name":"X","host":"127.0.0.1","protocol":"Modbus TCP","port":502,"watchTables":[{"id":"T","name":"T"}]}]""")]
    [InlineData("""[{"name":"X","host":"127.0.0.1","protocol":"Modbus TCP","port":502,"port":503,"registers":[]}]""")]
    [InlineData("[{\"name\":\"Broken\",\"protocol\":\"Modbus TCP\",\"host\":\"\",\"port\":502}]")]
    [InlineData("[{\"name\":\"Broken\",\"protocol\":\"Modbus TCP\",\"host\":\"127.0.0.1\",\"port\":502,\"registers\":[{}]}]")]
    [InlineData("[{\"watchTables\":{}}]")]
    [InlineData("[{\"watchTables\":[{\"registers\":[null]}]}]")]
    public void RejectsCorruptSnapshotOnDiskWithoutChangingItsBytes(string input)
    {
        var directory = Path.Combine(Path.GetTempPath(), "commlab-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "profiles.json");
            File.WriteAllText(path, input);
            var before = File.ReadAllBytes(path);
            Assert.ThrowsAny<JsonException>(() => LegacyProfileSnapshot.ReadFile("plc-test-studio.profiles.v2", path));
            Assert.Equal(before, File.ReadAllBytes(path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void KeepsEmptyConnectionOnlyProfileWithoutSeedingTags()
    {
        const string json = """[{"id":"empty","name":"X","host":"127.0.0.1","protocol":"Modbus TCP","port":502}]""";
        var profile = Assert.Single(LegacyProfileSnapshot.Decode(LegacyProfileSnapshot.V1, json));
        Assert.Equal("empty", profile.Id);
        Assert.Empty(Assert.Single(profile.WatchTables).Registers);
        Assert.Throws<JsonException>(() => LegacyProfileSnapshot.Decode(LegacyProfileSnapshot.V1,
            json.Replace("502", "502,\"registers\":null")));
    }

    [Fact]
    public void ReadsV2FixtureWithoutChangingIdentifiersOrAddresses()
    {
        const string json = """
          [{"id":"plc-1","name":"Fixture","protocol":"Modbus TCP","host":"127.0.0.1","port":502,
          "watchTables":[{"id":"watch-1","name":"Watch 1","registers":[
          {"id":"motor","tagName":"Motor_Run","address":"00001","value":"1","dataType":"Bool","rwMode":"W"},
          {"id":"speed","tagName":"Line_Speed","address":"40001","value":"1450","dataType":"Int16","rwMode":"R"}]}]}]
          """;
        using var profiles = LegacyProfileSnapshot.Read("plc-test-studio.profiles.v2", json);
        var profile = profiles.RootElement[0];
        Assert.Equal("plc-1", profile.GetProperty("id").GetString());
        var table = profile.GetProperty("watchTables")[0];
        Assert.Equal("watch-1", table.GetProperty("id").GetString());
        Assert.Equal("00001", table.GetProperty("registers")[0].GetProperty("address").GetString());
        Assert.Equal("1450", table.GetProperty("registers")[1].GetProperty("value").GetString());
        var converted = Assert.Single(LegacyProfileSnapshot.Decode("plc-test-studio.profiles.v2", json));
        Assert.Equal("plc-1", converted.Id);
        var watch = Assert.Single(converted.WatchTables);
        Assert.Equal("watch-1", watch.Id);
        Assert.Equal([("motor", "00001", "1", "W"), ("speed", "40001", "1450", "R")],
            watch.Registers.Select(r => (r.Id, r.Address, r.Value, r.RwMode)));
        Assert.All(watch.Registers, r => Assert.Equal("N/A", r.Quality));
    }

    [Fact]
    public void ReadsV1FlatRegistersWithoutChangingFields()
    {
        const string json = """
          [{"id":"legacy-plc","name":"Legacy","protocol":"Modbus TCP","host":"127.0.0.1","port":502,
          "registers":[{"id":"legacy-motor","tagName":"Motor_Run","area":"COIL","address":1,"value":"1","dataType":"Bool"}]}]
          """;
        using var profiles = LegacyProfileSnapshot.Read("plc-test-studio.profiles.v1", json);
        var profile = profiles.RootElement[0];
        Assert.Equal("legacy-plc", profile.GetProperty("id").GetString());
        var register = profile.GetProperty("registers")[0];
        Assert.Equal("legacy-motor", register.GetProperty("id").GetString());
        Assert.Equal("COIL", register.GetProperty("area").GetString());
        Assert.Equal(1, register.GetProperty("address").GetInt32());
        Assert.Equal("1", register.GetProperty("value").GetString());
        var converted = Assert.Single(LegacyProfileSnapshot.Decode("plc-test-studio.profiles.v1", json));
        Assert.Equal("legacy-plc", converted.Id);
        var row = Assert.Single(Assert.Single(converted.WatchTables).Registers);
        Assert.Equal(("legacy-motor", "00001", "1", "Bool", "R"), (row.Id, row.Address, row.Value, row.DataType, row.RwMode));
    }

    [Theory]
    [InlineData("HR", 1, "40001")]
    [InlineData("COIL", 23, "00023")]
    [InlineData("IR", 3, "30003")]
    [InlineData("DI", 10002, "10002")]
    public void ConvertsNumericAreaWithoutInventingValues(string area, int address, string expected)
    {
        var json = JsonSerializer.Serialize(new[] { new { protocol = "Modbus TCP", name = "Bơm", host = "127.0.0.1",
            port = "502", registers = new[] { new { tagName = "Flow", area, address, value = 0 } } } });
        var p = Assert.Single(LegacyProfileSnapshot.Decode("plc-test-studio.profiles.v1", json));
        Assert.NotEmpty(p.Id);
        var r = Assert.Single(Assert.Single(p.WatchTables).Registers);
        Assert.NotEmpty(r.Id);
        Assert.Equal(expected, r.Address);
        Assert.Equal("0", r.Value);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("null")]
    public void RejectsMalformedOrUnexpectedRootWithoutChangingInput(string input)
    {
        var before = input;
        Assert.ThrowsAny<JsonException>(() => LegacyProfileSnapshot.Read("plc-test-studio.profiles.v2", input));
        Assert.Equal(before, input);
    }

    [Fact]
    public void RejectsUnknownStorageKey()
    {
        Assert.Throws<ArgumentException>(() => LegacyProfileSnapshot.Read("not-a-profile-key", "[]"));
    }
}
