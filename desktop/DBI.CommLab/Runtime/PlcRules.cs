using System.Globalization;
using System.Text.RegularExpressions;
using Backend.Drivers;
using Backend.Drivers.Parsing;
using Backend.Drivers.Adapters;
using DBI.CommLab.Legacy;
using DBI.CommLab.Models;

namespace DBI.CommLab.Runtime;

public static partial class PlcRules
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    public static readonly string[] Types = ["Bool", "Int16", "UInt16", "Int32", "UInt32", "Float"];

    [GeneratedRegex(@"^(C|DI|IR|HR)([0-9]+)$")]
    private static partial Regex ModbusAlias();

    [GeneratedRegex(@"^((?:DB[0-9]+\.DBX|[IQM]))([0-9]+)\.([0-7])$")]
    private static partial Regex SiemensBit();

    [GeneratedRegex(@"^((?:DB[0-9]+\.DB|[IQM])[BWD])([0-9]+)$")]
    private static partial Regex SiemensNumber();

    [GeneratedRegex(@"^(TN|CN|TC|CC|TS|CS|SN|SC|SS|ZR|SM|SD|DX|DY|D|M|X|Y|R|S|T|C|L|F|V|B|W|Z)([0-9A-F]+)$")]
    private static partial Regex Device();

    public static string? ProfileError(PlcProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Name)) return "Enter a profile name.";
        if (!PlcProfile.Protocols.Contains(profile.Protocol)) return "Select a supported PLC protocol.";
        var octets = profile.Host.Trim().Split('.');
        if (octets.Length != 4 || octets.Any(x => x.Length is < 1 or > 3 ||
            !x.All(char.IsAsciiDigit) || !byte.TryParse(x, NumberStyles.None, Invariant, out _)))
            return "Enter an IPv4 address with four decimal octets.";
        if (profile.Port is < 1 or > 65535) return "Port must be 1 to 65535.";
        if (profile.PollIntervalMs < 200) return "Poll interval must be at least 200 ms.";
        if (profile.StationId is < 0 or > 255) return "Station ID must be 0 to 255.";
        if (profile.Rack is < 0 or > 15 || profile.Slot is < 0 or > 31) return "Rack must be 0 to 15 and slot 0 to 31.";
        if (profile.Protocol.StartsWith("Siemens", StringComparison.Ordinal) && profile.Rack > 7)
            return "Siemens rack must be 0 to 7. The remote TSAP has three rack bits.";
        if (profile.NetworkNo is < 0 or > 255 || profile.StationNo is < 0 or > 255)
            return "Network and station numbers must be 0 to 255.";
        return null;
    }

    public static PlcConnectionConfig Connection(PlcProfile profile)
    {
        if (ProfileError(profile) is string error) throw new ArgumentException(error);
        var driver = profile.Protocol switch
        {
            "Modbus TCP" => "fluentmodbus",
            "Siemens S7-1200" or "Siemens S7-1500" => "sharp7",
            "Mitsubishi FX3U" or "Mitsubishi FX5U" => "mcpx",
            _ => "dbi-drivers"
        };
        // Parse each component in decimal. IPAddress.Parse accepts octal for zero-padded components.
        string host = string.Join('.', profile.Host.Trim().Split('.').Select(x => byte.Parse(x, Invariant)));
        return new(profile.Id, profile.Name, profile.Protocol, driver,
            new(host, profile.Port, null, null, checked((byte)(profile.StationId ?? 1)),
                profile.Rack ?? 0, profile.Slot ?? 1, NetworkNo: profile.NetworkNo ?? 0, StationNo: profile.StationNo ?? 255));
    }

    public static string Endpoint(PlcConnectionConfig c)
    {
        var address = c.Endpoint;
        var route = c.DriverKey switch
        {
            "sharp7" => $"rack {address.Rack} / slot {address.Slot}",
            "mcpx" => $"network {address.NetworkNo} / station {address.StationNo}",
            _ => $"unit {address.UnitId}"
        };
        return $"{address.Host}:{address.Port} · {route}";
    }

    public static string Example(string protocol, string type) => protocol switch
    {
        "Modbus TCP" => type == "Bool" ? "00001" : "40001",
        "Siemens S7-1200" or "Siemens S7-1500" => type switch
        {
            "Bool" => "DB1.DBX0.0", "Int16" or "UInt16" => "DB1.DBW0", _ => "DB1.DBD0"
        },
        _ => type == "Bool" ? "M0" : "D0"
    };

    // The 1.x editor checks syntax and bit/word type. Transport checks below are separate.
    public static string? AddressError(string protocol, string address, string type)
    {
        string text = address.Trim().ToUpperInvariant();
        if (text.Length == 0) return "Enter an address.";
        if (!Types.Contains(type)) return "Select a supported data type.";
        if (!PlcProfile.Protocols.Contains(protocol)) return "Select a PLC protocol.";
        bool bit;
        if (protocol == "Modbus TCP")
        {
            string? area = text.Length is 5 or 6 && text.All(char.IsAsciiDigit)
                ? LegacyProfileSnapshot.NumericArea(int.Parse(text, Invariant))
                : ModbusAlias().Match(text) is { Success: true } match ? match.Groups[1].Value : null;
            if (area == null) return "Use 00001, 10001, 30001, 40001 or C, DI, IR, HR with an index.";
            bit = area is "COIL" or "C" or "DI";
        }
        else if (protocol.StartsWith("Siemens", StringComparison.Ordinal))
        {
            bit = SiemensBit().IsMatch(text);
            if (!bit && !SiemensNumber().IsMatch(text)) return "Use a Siemens bit, byte, word or double word address.";
        }
        else
        {
            var match = Device().Match(text);
            if (!match.Success) return "Enter a valid device code and index.";
            var prefix = match.Groups[1].Value;
            if (protocol.StartsWith("Mitsubishi", StringComparison.Ordinal) && MitsubishiMcpXAdapter.WordAccessToBits(prefix))
                return null;
            if (prefix is "DX" or "DY") return null;
            bit = prefix is "C" or "M" or "X" or "Y" or "S" or "TS" or "TC" or "CS" or "CC" or "SC" or "SS" or "SM";
        }
        return bit == (type == "Bool") ? null : bit ? "A bit address requires Bool." : "This address does not support Bool.";
    }

    public static NormalizedAddress Resolve(PlcConnectionConfig config, string address, string type,
        PlcAddressParser? parser = null)
    {
        if (AddressError(config.Protocol, address, type) is { } error) throw new ArgumentException(error);
        NormalizedAddress parsed;
        try { parsed = (parser ?? new PlcAddressParser()).Parse(config, new("check", address, type)); }
        catch (Exception e) when (e is FormatException or OverflowException or PlcDriverException)
        { throw new ArgumentException("Unsupported driver address.", e); }
        var end = (long)parsed.StartUnit + Step(parsed) - 1;
        if (parsed.StartUnit < 0 || end > int.MaxValue ||
            parsed.ProtocolFamily == "modbus" && end > ushort.MaxValue ||
            parsed.ProtocolFamily == "siemens" && (parsed.DbNumber > ushort.MaxValue || end > 0x1FFFFF) ||
            parsed.ProtocolFamily == "mitsubishi" && end > 0xFFFFFF ||
            parsed.ProtocolFamily == "delta" && end > ushort.MaxValue)
            throw new ArgumentException("Address or span exceeds the driver's range.");
        if ((type == "Bool") != parsed.IsBit)
            throw new ArgumentException("The selected driver does not support this bit/word combination.");
        if (parsed.ProtocolFamily == "siemens" && !parsed.IsBit &&
            (parsed.ByteLength != PlcDataTypeParser.GetByteCount(parsed.DataType) ||
            parsed.DeviceCode.EndsWith('W') && parsed.ByteLength != 2))
            throw new ArgumentException("Choose a matching Siemens selector and data type.");
        if (parsed.ProtocolFamily == "delta") DeltaPlcAdapter.Offset(config.Protocol, parsed.DeviceCode, (int)end);
        if (parsed.ProtocolFamily == "mitsubishi" && !MitsubishiMcpXAdapter.Supports(parsed.DeviceCode, parsed.IsBit))
            throw new ArgumentException("Unsupported Mitsubishi device or access width.");
        return parsed;
    }

    private static int Step(NormalizedAddress address) =>
        address.ProtocolFamily == "mitsubishi" && !address.IsBit && MitsubishiMcpXAdapter.WordAccessToBits(address.DeviceCode)
            ? 16 * address.UnitSpan : address.UnitSpan;

    public static bool Writable(string protocol, string address, string type)
    {
        try { Resolve(Connection(new() { Protocol = protocol }), address, type); }
        catch (ArgumentException) { return false; }
        var text = address.Trim().ToUpperInvariant();
        if (protocol == "Modbus TCP")
        {
            if (int.TryParse(text, out var number)) return LegacyProfileSnapshot.NumericArea(number) is "COIL" or "HR";
            return text.StartsWith('C') || text.StartsWith("HR", StringComparison.Ordinal);
        }
        if (protocol.StartsWith("Siemens", StringComparison.Ordinal)) return !text.StartsWith('I');
        var prefix = Device().Match(text).Groups[1].Value;
        if (protocol.StartsWith("Delta", StringComparison.Ordinal)) return prefix is "M" or "S" or "D";
        if (MitsubishiMcpXAdapter.WordAccessToBits(prefix)) return type == "Bool";
        return prefix is not ("X" or "Y" or "DX" or "DY");
    }

    public static string? ValueError(string type, string input) => NormalizeValue(type, input, out _);

    public static string? NormalizeValue(string type, string input, out string effective)
    {
        var s = input.Trim();
        effective = s;
        if (type == "Float" && FluentModbusAdapter.TrySingle(s, out var f))
        {
            effective = f.ToString("R", Invariant);
            return null;
        }
        const NumberStyles integer = NumberStyles.AllowLeadingSign;
        bool valid = type switch
        {
            "Bool" => s is "0" or "1" || bool.TryParse(s, out _),
            "Int16" => short.TryParse(s, integer, Invariant, out _),
            "UInt16" => ushort.TryParse(s, integer, Invariant, out _),
            "Int32" => int.TryParse(s, integer, Invariant, out _),
            "UInt32" => uint.TryParse(s, integer, Invariant, out _),
            _ => false
        };
        return valid ? null : $"Enter a valid {type} value using a dot for decimals.";
    }

    public static List<string> Addresses(string protocol, string start, string type, int count)
    {
        if (count is < 1 or > 100) throw new ArgumentException("Count must be 1 to 100.");
        var config = Connection(new() { Protocol = protocol });
        var parser = new PlcAddressParser();
        var first = Resolve(config, start, type, parser);
        var token = first.CanonicalAddress;
        var prefix = first.DeviceCode;
        bool bit = first.ProtocolFamily == "siemens" && first.IsBit;
        var match = first.ProtocolFamily switch
        {
            "siemens" => bit ? SiemensBit().Match(token) : SiemensNumber().Match(token),
            "modbus" => ModbusAlias().Match(token),
            _ => Device().Match(token)
        };
        var head = match.Success ? match.Groups[1].Value : "";
        var digits = match.Success ? match.Groups[2].Value : token;
        bool octal = protocol == "Delta DVP" && prefix is "X" or "Y";
        bool hex = first.ProtocolFamily == "mitsubishi" && prefix is "X" or "Y" or "B" or "W" or "DX" or "DY";
        long n = Convert.ToInt64(digits, octal ? 8 : hex ? 16 : 10);
        var result = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            long offset = bit ? (first.BitOffset + i) / 8 : Step(first) * i;
            var next = octal ? Convert.ToString(n + offset, 8).PadLeft(digits.Length, '0') :
                (n + offset).ToString(hex ? "X" : "D", Invariant).PadLeft(digits.Length, '0');
            var text = head + next + (bit ? "." + (first.BitOffset + i) % 8 : "");
            var check = Resolve(config, text, type, parser);
            if (check.GroupKey != first.GroupKey || check.StartUnit != first.StartUnit + offset)
                throw new ArgumentException("The sequence crosses a device region.");
            result.Add(text);
        }
        return result;
    }
}
