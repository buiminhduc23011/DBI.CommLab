using Backend.Drivers;
using Backend.Drivers.Parsing;
using DBI.Drivers.Delta.PLC;

namespace Backend.Drivers.Adapters;

public sealed class DeltaPlcAdapter(PlcAddressParser parser) : IPlcAdapter
{
    private readonly Dictionary<string, ModbusChannel> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();

    public string DriverKey => "dbi-drivers";

    public async Task ConnectAsync(PlcConnectionConfig config, CancellationToken cancellationToken)
    {
        var client = new ModbusChannel();
        try
        {
            await client.ConnectAsync(config.Endpoint, cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                if (_clients.Remove(config.Id, out var previous)) previous.Dispose();
                _clients[config.Id] = client;
            }
        }
        catch { client.Dispose(); throw; }
    }

    public Task DisconnectAsync(PlcConnectionConfig config, CancellationToken cancellationToken)
    {
        lock (_sync)
            if (_clients.Remove(config.Id, out var client)) client.Dispose();
        return Task.CompletedTask;
    }

    public static int Offset(string protocol, string device, int index)
    {
        var area = device switch
        {
            "T" or "TN" or "TS" => "T",
            "C" or "CN" or "CS" => "C",
            "M" or "X" or "Y" or "S" or "D" => device,
            _ => throw new ArgumentException("This device is not supported by the Delta driver.")
        };
        var model = protocol switch
        {
            "Delta AS" => DeltaConnectionType.TcpAS,
            "Delta DVP" => DeltaConnectionType.TcpDVP,
            _ => throw new ArgumentException("Unsupported Delta model.")
        };
        // Only the contiguous DVP base regions are unambiguous for an unspecified CPU.
        // The library would map M1536 to 0x0E00, also the address of CS0.
        if (model == DeltaConnectionType.TcpDVP &&
            (area == "M" && index >= 1536 || area == "D" && index >= 4096))
            throw new ArgumentException("Unsupported extended DVP region. Use M0–1535 or D0–4095.");
        return DeltaAddressMap.GetAddress(area, index, model);
    }

    public Task<PackExecutionResult> ReadPackAsync(PlcConnectionConfig config, ReadPack pack, CancellationToken ct)
    {
        var client = GetClient(config.Id);
        int start = Offset(config.Protocol, pack.DeviceCode, pack.StartUnit);
        Offset(config.Protocol, pack.DeviceCode, pack.EndUnit);
        int function = pack.DeviceCode == "X" ? 2 : pack.PackUnitKind == PlcPackUnitKind.Bit ? 1 : 3;
        return client.ReadAsync(config.Endpoint.UnitId ?? 1, function, start, pack.UnitCount, ct);
    }

    public async Task<PlcWriteResponse> WriteAsync(PlcConnectionConfig config, PlcWriteRequest request, CancellationToken ct)
    {
        var client = GetClient(config.Id);
        var address = parser.Parse(config, new ReadItemRequest("write", request.Address, request.DataType, "W"));
        try
        {
            if (address.DeviceCode is not ("D" or "M" or "S") || request.Values.Count == 0)
                throw new PlcDriverException("Unsupported Delta write destination.");
            var last = checked(address.StartUnit + address.UnitSpan * request.Values.Count - 1);
            Offset(config.Protocol, address.DeviceCode, last);
            var start = Offset(config.Protocol, address.DeviceCode, address.StartUnit);
            byte unit = config.Endpoint.UnitId ?? 1;
            if (address.IsBit)
                await client.WriteBitsAsync(unit, start, request.Values.Select(FluentModbusAdapter.ParseBool).ToArray(),
                    true, ct).ConfigureAwait(false);
            else
            {
                var words = FluentModbusAdapter.EncodeWords(address.DataType, request.Values);
                // Match Delta DoubleWordConverter and FloatConverter: low register first.
                if (address.UnitSpan == 2)
                    for (int i = 0; i < words.Length; i += 2) (words[i], words[i+1]) = (words[i+1], words[i]);
                await client.WriteWordsAsync(unit, start, words, true, ct).ConfigureAwait(false);
            }
            return new(true, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) { return new(false, DateTimeOffset.UtcNow, ex.Message); }
    }

    private ModbusChannel GetClient(string connectionId)
    {
        lock (_sync) return _clients.TryGetValue(connectionId, out var client)
            ? client : throw new PlcDriverException("Missing Delta connection.");
    }
}
