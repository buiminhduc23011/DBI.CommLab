using System.Buffers.Binary;
using System.IO;
using Backend.Drivers.Parsing;
using McpXLib.Enums;

namespace Backend.Drivers.Adapters;

// MC 3E binary TCP, directly connected station only. The entire response must
// match the selected route and the pending operation before accepting the body.
public sealed class MitsubishiMcpXAdapter(PlcAddressParser parser) : IPlcAdapter
{
    private readonly PlcTcpSessions _clients = new();

    public string DriverKey => "mcpx";

    public static bool WordAccessToBits(string code) => code is "B" or "L" or "F" or "V";

    public static bool Supports(string code, bool bit) =>
        WordAccessToBits(code) || Enum.TryParse<Prefix>(code, out var parsed) && Enum.IsDefined(parsed) &&
        bit == (parsed is Prefix.M or Prefix.X or Prefix.Y or Prefix.SM or Prefix.DX or Prefix.DY or Prefix.S
            or Prefix.SS or Prefix.SC or Prefix.TC or Prefix.TS or Prefix.CS or Prefix.CC
            or Prefix.L or Prefix.F or Prefix.V or Prefix.B or Prefix.SB);

    public Task ConnectAsync(PlcConnectionConfig config, CancellationToken cancellationToken)
    {
        if ((config.Endpoint.NetworkNo ?? 0) != 0 || (config.Endpoint.StationNo ?? 255) != 255)
            throw new PlcDriverException("MC 3E supports the direct route only (network 0, station 255).");
        return _clients.OpenAsync(config, 5007, cancellationToken);
    }

    public Task DisconnectAsync(PlcConnectionConfig config, CancellationToken cancellationToken)
    {
        _clients.Close(config.Id);
        return Task.CompletedTask;
    }

    private static Task<byte[]> Transfer(PlcTcpSession session, string code, int start, int units, bool bit,
        byte[]? payload, CancellationToken token)
    {
        // MC protocol manual 8.2. Binary 3E write limits are distinct from our read aggregation policy.
        int maximum = payload == null ? (bit ? 1024 : 256) : (bit ? 7168 : 960);
        int stride = !bit && WordAccessToBits(code) ? 16 : 1;
        if (!Supports(code, bit) || start < 0 || units < 1 || units > maximum ||
            start + (long)units * stride > 0x1000000) throw new PlcDriverException("Unsupported MC device, width or span.");
        var request = new byte[21 + (payload?.Length ?? 0)];
        request[0] = 0x50;
        request[3] = request[4] = 0xff;
        request[5] = 3;
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(7), (ushort)(request.Length - 9));
        request[9] = 0x10;
        request[11] = 1;
        request[12] = payload == null ? (byte)4 : (byte)0x14;
        request[13] = bit ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(15), start);
        request[18] = (byte)Enum.Parse<Prefix>(code);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(19), (ushort)units);
        payload?.CopyTo(request, 21);
        int expected = payload != null ? 0 : bit ? (units + 1) / 2 : units * 2;
        return session.ExchangeAsync(async (stream, ct) =>
        {
            await stream.WriteAsync(request, ct).ConfigureAwait(false);
            var envelope = new byte[11];
            await stream.ReadExactlyAsync(envelope, ct).ConfigureAwait(false);
            if (envelope[0] != 0xd0 || !envelope.AsSpan(1, 6).SequenceEqual(request.AsSpan(1, 6)))
                throw new IOException("Unexpected MC 3E response header or route.");
            int length = BinaryPrimitives.ReadUInt16LittleEndian(envelope.AsSpan(7));
            var error = BinaryPrimitives.ReadUInt16LittleEndian(envelope.AsSpan(9));
            if (error != 0)
            {
                // Error responses can carry route, command and subcommand details.
                if (length == 11)
                {
                    var detail = new byte[9];
                    await stream.ReadExactlyAsync(detail, ct).ConfigureAwait(false);
                    if (!detail.AsSpan(0, 5).SequenceEqual(request.AsSpan(2, 5)) ||
                        !detail.AsSpan(5, 4).SequenceEqual(request.AsSpan(11, 4)))
                        throw new IOException("MC error refers to a different request.");
                }
                else if (length != 2) throw new IOException("Malformed MC error response.");
                throw new PlcDriverException($"MC device returned error {error:X4}.");
            }
            if (length != expected + 2) throw new IOException("Unexpected MC 3E response length.");
            var result = new byte[expected];
            await stream.ReadExactlyAsync(result, ct).ConfigureAwait(false);
            if (bit && expected > 0 && (result.Any(b => (b & 0xee) != 0) || units % 2 != 0 && (result[^1] & 15) != 0))
                throw new IOException("Malformed MC bit data.");
            return result;
        }, token);
    }

    public async Task<PackExecutionResult> ReadPackAsync(PlcConnectionConfig config, ReadPack pack, CancellationToken token)
    {
        bool bit = pack.PackUnitKind == PlcPackUnitKind.Bit;
        var bytes = await Transfer(_clients.Get(config.Id), pack.DeviceCode, pack.StartUnit, pack.UnitCount, bit, null, token)
            .ConfigureAwait(false);
        if (bit)
        {
            var bits = new bool[pack.UnitCount];
            for (int i = 0; i < bits.Length; i++) bits[i] = (bytes[i / 2] & (i % 2 == 0 ? 16 : 1)) != 0;
            return new(DateTimeOffset.UtcNow, Bits: bits);
        }
        var words = new ushort[pack.UnitCount];
        for (int i = 0; i < words.Length; i++) words[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2 * i));
        return new(DateTimeOffset.UtcNow, Words: words);
    }

    public async Task<PlcWriteResponse> WriteAsync(PlcConnectionConfig config, PlcWriteRequest request, CancellationToken token)
    {
        try
        {
            var address = parser.Parse(config, new("write", request.Address, request.DataType, "W"));
            if (address.DeviceCode is "X" or "Y" or "DX" or "DY" || request.Values.Count == 0 ||
                !address.IsBit && WordAccessToBits(address.DeviceCode))
                throw new PlcDriverException("Unsupported Mitsubishi write destination.");
            int count = checked(request.Values.Count * address.UnitSpan);
            byte[] data;
            if (address.IsBit)
            {
                data = new byte[(count + 1) / 2];
                for (int i = 0; i < count; i++)
                    if (FluentModbusAdapter.ParseBool(request.Values[i])) data[i / 2] |= (byte)(i % 2 == 0 ? 16 : 1);
            }
            else
            {
                var words = FluentModbusAdapter.EncodeWords(address.DataType, request.Values);
                data = new byte[2 * words.Length];
                for (int i = 0; i < words.Length; i++)
                    BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2 * i), words[address.UnitSpan == 2 ? i ^ 1 : i]);
            }
            await Transfer(_clients.Get(config.Id), address.DeviceCode, address.StartUnit, count, address.IsBit, data, token)
                .ConfigureAwait(false);
            return new(true, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) { return new(false, DateTimeOffset.UtcNow, ex.Message); }
    }
}
