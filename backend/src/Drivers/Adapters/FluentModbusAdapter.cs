using Backend.Drivers;
using Backend.Drivers.Parsing;
using System.Globalization;

namespace Backend.Drivers.Adapters;

public sealed class FluentModbusAdapter : IPlcAdapter
{
    private sealed class MockModbusMemory
    {
        public bool[] Coils { get; } = new bool[10000];
        public bool[] DiscreteInputs { get; } = new bool[10000];
        public ushort[] HoldingRegisters { get; } = new ushort[10000];
        public ushort[] InputRegisters { get; } = new ushort[10000];
    }

    private readonly Dictionary<string, ModbusChannel> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MockModbusMemory> _mockMemories = new(StringComparer.OrdinalIgnoreCase);
    private readonly PlcAddressParser _parser;
    private readonly bool _useMockMode;
    private readonly object _sync = new();

    public FluentModbusAdapter(PlcAddressParser parser, bool useMockMode = false)
    {
        _parser = parser;
        _useMockMode = useMockMode;
    }

    public string DriverKey => "fluentmodbus";

    public async Task ConnectAsync(PlcConnectionConfig config, CancellationToken cancellationToken)
    {
        if (_useMockMode)
        {
            lock (_sync)
            {
                if (!_mockMemories.ContainsKey(config.Id))
                {
                    _mockMemories[config.Id] = new MockModbusMemory();
                }
            }
            return;
        }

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
        {
            _mockMemories.Remove(config.Id);
            if (_clients.Remove(config.Id, out var client)) client.Dispose();
        }

        return Task.CompletedTask;
    }

    public Task<PackExecutionResult> ReadPackAsync(PlcConnectionConfig config, ReadPack pack, CancellationToken cancellationToken)
    {
        if (_useMockMode)
        {
            var memory = GetMockMemory(config.Id);
            return Task.FromResult(ReadMockPack(memory, pack));
        }

        var client = GetClient(config.Id);
        var unitId = config.Endpoint.UnitId ?? (byte)1;
        int function = pack.MemoryArea switch
        {
            "coil" => 1, "discrete-input" => 2, "holding-register" => 3, "input-register" => 4,
            _ => throw new PlcDriverException($"Unsupported Modbus area '{pack.MemoryArea}'.")
        };
        return client.ReadAsync(unitId, function, pack.StartUnit, pack.UnitCount, cancellationToken);
    }

    public async Task<PlcWriteResponse> WriteAsync(PlcConnectionConfig config, PlcWriteRequest request, CancellationToken cancellationToken)
    {
        var tempRequest = new ReadItemRequest("write", request.Address, request.DataType, "W");
        var normalized = _parser.Parse(config, tempRequest);

        try
        {
            // Input-register and discrete-input offsets overlap writable addresses on the wire.
            if (normalized.MemoryArea is not ("coil" or "holding-register"))
                throw new PlcDriverException("Cannot write a read-only Modbus input.");
            if (request.Values.Count == 0 || normalized.StartUnit < 0 ||
                normalized.StartUnit + (long)request.Values.Count * normalized.UnitSpan > ushort.MaxValue + 1L)
                throw new PlcDriverException("Write spans outside the Modbus address space.");
            if (_useMockMode)
            {
                WriteMock(config.Id, normalized, request.Values);
                return new PlcWriteResponse(true, DateTimeOffset.UtcNow);
            }

            var client = GetClient(config.Id);
            var unitId = config.Endpoint.UnitId ?? (byte)1;
            if (normalized.PackUnitKind == PlcPackUnitKind.Bit)
            {
                await client.WriteBitsAsync(unitId, normalized.StartUnit, request.Values.Select(ParseBool).ToArray(),
                    false, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await client.WriteWordsAsync(unitId, normalized.StartUnit, EncodeWords(normalized.DataType, request.Values),
                    false, cancellationToken).ConfigureAwait(false);
            }

            return new PlcWriteResponse(true, DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            return new PlcWriteResponse(false, DateTimeOffset.UtcNow, ex.Message);
        }
    }

    private static PackExecutionResult ReadMockPack(MockModbusMemory memory, ReadPack pack)
    {
        return pack.MemoryArea switch
        {
            "coil" => new PackExecutionResult(DateTimeOffset.UtcNow, Bits: memory.Coils.Skip(pack.StartUnit).Take(pack.UnitCount).ToArray(), DriverRequestCount: 1),
            "discrete-input" => new PackExecutionResult(DateTimeOffset.UtcNow, Bits: memory.DiscreteInputs.Skip(pack.StartUnit).Take(pack.UnitCount).ToArray(), DriverRequestCount: 1),
            "holding-register" => new PackExecutionResult(DateTimeOffset.UtcNow, Words: memory.HoldingRegisters.Skip(pack.StartUnit).Take(pack.UnitCount).ToArray(), DriverRequestCount: 1),
            "input-register" => new PackExecutionResult(DateTimeOffset.UtcNow, Words: memory.InputRegisters.Skip(pack.StartUnit).Take(pack.UnitCount).ToArray(), DriverRequestCount: 1),
            _ => throw new PlcDriverException($"Unsupported Modbus mock area '{pack.MemoryArea}'.")
        };
    }

    private void WriteMock(string connectionId, NormalizedAddress normalized, IReadOnlyList<string> values)
    {
        var memory = GetMockMemory(connectionId);
        if (normalized.PackUnitKind == PlcPackUnitKind.Bit)
        {
            var target = normalized.MemoryArea switch
            {
                "coil" => memory.Coils,
                "discrete-input" => memory.DiscreteInputs,
                _ => throw new PlcDriverException($"Unsupported mock bit area '{normalized.MemoryArea}'.")
            };

            for (var i = 0; i < values.Count; i++)
            {
                target[normalized.StartUnit + i] = ParseBool(values[i]);
            }
            return;
        }

        var wordTarget = normalized.MemoryArea switch
        {
            "holding-register" => memory.HoldingRegisters,
            "input-register" => memory.InputRegisters,
            _ => throw new PlcDriverException($"Unsupported mock word area '{normalized.MemoryArea}'.")
        };

        EncodeWords(normalized.DataType, values).CopyTo(wordTarget, normalized.StartUnit);
    }

    private ModbusChannel GetClient(string connectionId)
    {
        lock (_sync)
        {
            if (_clients.TryGetValue(connectionId, out var client))
            {
                return client;
            }
        }

        throw new PlcDriverException($"Connection '{connectionId}' not found.");
    }

    private MockModbusMemory GetMockMemory(string connectionId)
    {
        lock (_sync)
        {
            if (_mockMemories.TryGetValue(connectionId, out var memory))
            {
                return memory;
            }
        }

        throw new PlcDriverException($"Connection '{connectionId}' not found.");
    }

    internal static bool ParseBool(string value)
    {
        return value.Trim() switch
        {
            "1" => true,
            "0" => false,
            _ when bool.TryParse(value, out var parsed) => parsed,
            _ => throw new PlcDriverException($"Cannot parse bool value '{value}'.")
        };
    }

    internal static bool TrySingle(string value, out float number)
    {
        if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) ||
            !float.IsFinite(number)) return false;
        if (number != 0) return true;
        // A non-zero significand may round to zero without a parse failure.
        foreach (var ch in value)
        {
            if (ch is 'e' or 'E') break;
            if (ch is >= '1' and <= '9') return false;
        }
        return true;
    }

    internal static ushort[] EncodeWords(PlcValueDataType type, IReadOnlyList<string> values)
    {
        var width = PlcDataTypeParser.GetWordCount(type);
        var words = new ushort[checked(values.Count * width)];
        var index = 0;
        var culture = CultureInfo.InvariantCulture;
        foreach (var value in values)
        {
            uint bits = type switch
            {
                PlcValueDataType.Int16 => unchecked((ushort)short.Parse(value, culture)),
                PlcValueDataType.UInt16 => ushort.Parse(value, culture),
                PlcValueDataType.Int32 => unchecked((uint)int.Parse(value, culture)),
                PlcValueDataType.UInt32 => uint.Parse(value, culture),
                PlcValueDataType.Float when TrySingle(value, out var f)
                    => BitConverter.SingleToUInt32Bits(f),
                _ => throw new PlcDriverException($"Invalid {type} register value.")
            };
            // Match PlcReadExecutor: most significant register first.
            if (width == 2) words[index++] = (ushort)(bits >> 16);
            words[index++] = (ushort)bits;
        }
        return words;
    }
}
