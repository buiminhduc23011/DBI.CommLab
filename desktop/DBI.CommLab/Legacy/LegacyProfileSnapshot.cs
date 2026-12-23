using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using DBI.CommLab.Models;

namespace DBI.CommLab.Legacy;

/// <summary>Only reads an explicit export. No Chromium access or persisted runtime state.</summary>
public static class LegacyProfileSnapshot
{
    public const string V1 = "plc-test-studio.profiles.v1";
    public const string V2 = "plc-test-studio.profiles.v2";

    public static JsonDocument ReadFile(string key, string path) =>
        Read(key, new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path)).TrimStart('\uFEFF'));

    public static JsonDocument Read(string key, string json)
    {
        var document = Parse(key, json);
        try
        {
            _ = Profiles(document.RootElement, key == V2);
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    public static List<PlcProfile> Decode(string key, string json)
    {
        using var document = Parse(key, json);
        return Profiles(document.RootElement, key == V2);
    }

    private static JsonDocument Parse(string key, string json)
    {
        if (key is not (V1 or V2)) throw new ArgumentException("Unknown legacy profile key.", nameof(key));
        return JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
    }

    private static List<PlcProfile> Profiles(JsonElement array, bool v2)
    {
        var result = new List<PlcProfile>();
        var ids = new HashSet<string>();
        foreach (var source in Entries(array, "profiles"))
        {
            CheckKeys(source, "id", "name", "protocol", "host", "port", "pollIntervalMs", "stationId",
                "rack", "slot", "networkNo", "stationNo", "watchTables", "registers");
            if (v2) Require(source, "id", "watchTables");
            var protocol = Required(source, "protocol");
            if (!PlcProfile.Protocols.Contains(protocol)) throw new JsonException("Unknown PLC protocol.");
            var profile = new PlcProfile
            {
                Id = Id(source, ids),
                Name = Required(source, "name"),
                Protocol = protocol,
                Host = Required(source, "host"),
                Port = Integer(source, "port") ?? throw new JsonException("Missing port."),
                PollIntervalMs = Integer(source, "pollIntervalMs") ?? 1000,
                StationId = Integer(source, "stationId"),
                Rack = Integer(source, "rack"),
                Slot = Integer(source, "slot"),
                NetworkNo = Integer(source, "networkNo"),
                StationNo = Integer(source, "stationNo")
            };
            CheckSettings(profile);
            if (source.TryGetProperty("watchTables", out var tables))
            {
                if (source.TryGetProperty("registers", out _)) throw new JsonException("Ambiguous register collections.");
                var tableIds = new HashSet<string>();
                foreach (var table in Entries(tables, "watchTables"))
                {
                    CheckKeys(table, "id", "name", "registers");
                    if (v2) Require(table, "id", "name");
                    profile.WatchTables.Add(new WatchTable
                    {
                        Id = Id(table, tableIds),
                        Name = Optional(table, "name") ?? "Watch Table",
                        Registers = Registers(table, protocol, v2)
                    });
                }
            }
            else
            {
                // Early CommTest profiles may contain only the connection settings.
                profile.WatchTables.Add(new WatchTable
                {
                    Registers = source.TryGetProperty("registers", out _) ? Registers(source, protocol, false) : []
                });
            }
            result.Add(profile);
        }
        return result;
    }

    private static void CheckSettings(PlcProfile profile)
    {
        if (!PlcProfile.Protocols.Contains(profile.Protocol) || profile.Port is < 1 or > 65535 || profile.PollIntervalMs < 200 ||
            profile.Rack is < 0 or > 15 || profile.Slot is < 0 or > 31 ||
            profile.StationId is < 0 or > 255 || profile.NetworkNo is < 0 or > 255 ||
            profile.StationNo is < 0 or > 255)
            throw new JsonException("Invalid PLC connection parameters.");
    }

    internal static void ValidateNative(IEnumerable<PlcProfile> source)
    {
        var profiles = new HashSet<string>();
        foreach (var p in source)
        {
            CheckSettings(p);
            if (!profiles.Add(p.Id) || string.IsNullOrWhiteSpace(p.Id) || string.IsNullOrWhiteSpace(p.Name) ||
                string.IsNullOrWhiteSpace(p.Host)) throw new JsonException("Invalid PLC profile.");
            var tables = new HashSet<string>();
            foreach (var table in p.WatchTables)
            {
                if (!tables.Add(table.Id) || string.IsNullOrWhiteSpace(table.Id) || string.IsNullOrWhiteSpace(table.Name))
                    throw new JsonException("Invalid watch table.");
                var rows = new HashSet<string>();
                foreach (var row in table.Registers)
                {
                    var address = row.Address.Trim();
                    if (!rows.Add(row.Id) || string.IsNullOrWhiteSpace(row.Id) || string.IsNullOrWhiteSpace(row.TagName) ||
                        string.IsNullOrWhiteSpace(row.LastUpdate) || address.Length == 0 ||
                        !(char.IsAsciiLetter(address[0]) || p.Protocol == "Modbus TCP" && address.Length is 5 or 6 &&
                            address.All(char.IsAsciiDigit) && NumericArea(int.Parse(address, CultureInfo.InvariantCulture)) != null) ||
                        row.DataType is not ("Bool" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Float") ||
                        row.RwMode is not ("R" or "W")) throw new JsonException("Invalid watch row.");
                }
            }
        }
    }

    private static void CheckKeys(JsonElement item, params ReadOnlySpan<string> keys)
    {
        foreach (var property in item.EnumerateObject())
            if (!keys.Contains(property.Name)) throw new JsonException("Unexpected field in PLC data. Review the source version.");
    }

    private static void Require(JsonElement item, params ReadOnlySpan<string> keys)
    {
        foreach (var key in keys)
            if (!item.TryGetProperty(key, out _)) throw new JsonException($"Missing legacy field {key}.");
    }

    private static List<Register> Registers(JsonElement parent, string protocol, bool v2)
    {
        if (!parent.TryGetProperty("registers", out var rows)) throw new JsonException("Missing registers.");
        var result = new List<Register>();
        var ids = new HashSet<string>();
        foreach (var row in Entries(rows, "registers"))
        {
            CheckKeys(row, "id", "tagName", "area", "address", "value", "dataType", "rwMode", "quality", "lastUpdate");
            if (v2) Require(row, "id", "value", "dataType", "rwMode");
            var address = Address(row, protocol, v2);
            if (v2 && Scalar(row, "address")?.Trim() != address)
                throw new JsonException("Ambiguous v2 address. Preserve the source and verify its format.");
            var mode = (Optional(row, "rwMode") ?? "R").ToUpperInvariant();
            if (mode is not ("R" or "W")) throw new JsonException("Invalid R/W mode.");
            var type = Optional(row, "dataType")?.ToLowerInvariant() switch
            {
                "bool" or "boolean" => "Bool",
                "int16" or "short" or null => "Int16",
                "uint16" or "word" => "UInt16",
                "int32" or "dint" => "Int32",
                "uint32" or "dword" => "UInt32",
                "float" or "real" => "Float",
                _ => throw new JsonException("Unknown data type.")
            };
            result.Add(new Register
            {
                Id = Id(row, ids),
                TagName = Required(row, "tagName"),
                Address = address,
                Value = Scalar(row, "value") ?? "",
                LastUpdate = Optional(row, "lastUpdate") ?? "-",
                DataType = type,
                RwMode = mode
            });
        }
        return result;
    }

    internal static string? NumericArea(int number) => number switch
    {
        >= 1 and <= 9999 => "COIL",
        >= 10001 and <= 19999 => "DI",
        >= 30001 and <= 39999 => "IR",
        >= 40001 and <= 49999 => "HR",
        _ => null
    };

    private static string Address(JsonElement row, string protocol, bool v2)
    {
        var text = Scalar(row, "address")?.Trim();
        if (string.IsNullOrEmpty(text)) throw new JsonException("Missing address.");
        var area = Optional(row, "area")?.ToUpperInvariant();
        if (!text.All(char.IsAsciiDigit))
        {
            if (!char.IsAsciiLetter(text[0]) || area is not null)
                throw new JsonException("Invalid legacy address.");
            return text;
        }
        if (protocol == "Modbus TCP" && text.Length is 5 or 6)
        {
            var actual = NumericArea(int.Parse(text, CultureInfo.InvariantCulture));
            if (actual != null && (area is null || actual == area)) return text;
            if (v2 || area is null) throw new JsonException("Invalid or conflicting Modbus address.");
        }
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            throw new JsonException("Invalid address number.");
        if (protocol != "Modbus TCP")
            return protocol.StartsWith("Siemens", StringComparison.Ordinal) ? $"DB1.DBW{text}" : $"D{text}";
        var converted = area switch
        {
            "COIL" => number.ToString("D5", CultureInfo.InvariantCulture),
            "DI" => (number >= 10001 ? number : 10000 + number).ToString(CultureInfo.InvariantCulture),
            "IR" => (number >= 30001 ? number : 30000 + number).ToString(CultureInfo.InvariantCulture),
            "HR" or null => (number >= 40001 ? number : 40000 + number).ToString(CultureInfo.InvariantCulture),
            _ => throw new JsonException("Unknown Modbus area.")
        };
        if (!int.TryParse(converted, out var canonical) || NumericArea(canonical) != (area ?? "HR"))
            throw new JsonException("Invalid legacy Modbus area or offset.");
        return converted;
    }

    private static IEnumerable<JsonElement> Entries(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Array) throw new JsonException($"{name} must be an array.");
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new JsonException($"Invalid entry in {name}.");
            yield return item;
        }
    }

    private static string Id(JsonElement source, HashSet<string> ids)
    {
        var id = Scalar(source, "id") ?? Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(id) || !ids.Add(id)) throw new JsonException("Empty or duplicate ID.");
        return id;
    }

    private static int? Integer(JsonElement source, string key)
    {
        var text = Scalar(source, key);
        if (text is null) return null;
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            throw new JsonException($"Invalid integer in {key}.");
        return n;
    }

    private static string Required(JsonElement source, string key) =>
        Optional(source, key) ?? throw new JsonException($"Missing {key}.");

    private static string? Optional(JsonElement source, string key)
    {
        if (!source.TryGetProperty(key, out var value)) return null;
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new JsonException($"Invalid {key}.");
        return value.GetString();
    }

    private static string? Scalar(JsonElement source, string key)
    {
        if (!source.TryGetProperty(key, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True or JsonValueKind.False when key == "value" => value.GetRawText(),
            _ => throw new JsonException($"Invalid {key}.")
        };
    }
}
