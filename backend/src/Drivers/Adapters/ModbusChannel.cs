using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using DBI.Drivers.Modbus;

namespace Backend.Drivers.Adapters;

// The DBI message builder owns transaction IDs. TCP reads can return any prefix of a reply.
internal sealed class ModbusChannel : IDisposable
{
    private readonly TcpClient _client = new() { NoDelay = true };
    private readonly ModbusTCPMessage _builder = new();
    private readonly SemaphoreSlim _io = new(1, 1);
    private volatile bool _closed;

    public bool IsConnected => !_closed && _client.Connected;

    public async Task ConnectAsync(PlcEndpoint endpoint, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await _client.ConnectAsync(IPAddress.Parse(endpoint.Host ?? throw new PlcDriverException("Host required.")),
                endpoint.Port ?? 502, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { throw new TimeoutException("PLC connection timed out."); }
    }

    public void Dispose()
    {
        _closed = true;
        _client.Dispose();
    }

    public async Task<PackExecutionResult> ReadAsync(byte unit, int function, int start, int length, CancellationToken cancellation)
    {
        if (start < 0 || length < 1 || length > (function < 3 ? 2000 : 125) || start + (long)length > 65536)
            throw new PlcDriverException("Read outside the Modbus address range.");
        ushort index = (ushort)start, count = (ushort)length;
        int bytes = function < 3 ? (length + 7) / 8 : length * 2;
        var reply = await ExchangeAsync(() => function switch
        {
            1 => _builder.ReadCoils(unit, index, count),
            2 => _builder.ReadDiscreteInputs(unit, index, count),
            3 => _builder.ReadHoldingRegisters(unit, index, count),
            4 => _builder.ReadInputRegisters(unit, index, count),
            _ => throw new PlcDriverException("Invalid read function.")
        }, bytes, cancellation).ConfigureAwait(false);
        if (function < 3)
        {
            var bits = new bool[length];
            for (int i = 0; i < length; ++i) bits[i] = (reply[2 + i / 8] & 1 << (i % 8)) != 0;
            return new(DateTimeOffset.UtcNow, Bits: bits);
        }
        var words = new ushort[length];
        for (int i = 0; i < length; ++i) words[i] = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(2 + i * 2));
        return new(DateTimeOffset.UtcNow, Words: words);
    }

    public Task WriteWordsAsync(byte unit, int start, ushort[] words, bool multiple, CancellationToken token)
    {
        if (words.Length is < 1 or > 123 || start < 0 || start + (long)words.Length > 65536)
            throw new PlcDriverException("Register write outside the Modbus range.");
        return ExchangeAsync(() => !multiple && words.Length == 1
            ? _builder.WriteSingleRegister(unit, (ushort)start, words[0])
            : _builder.WriteMultipleRegisters(unit, (ushort)start, words), null, token);
    }

    public Task WriteBitsAsync(byte unit, int start, bool[] bits, bool multiple, CancellationToken token)
    {
        if (bits.Length is < 1 or > 1968 || start < 0 || start + (long)bits.Length > 65536)
            throw new PlcDriverException("Coil write outside the Modbus range.");
        return ExchangeAsync(() => !multiple && bits.Length == 1
            ? _builder.WriteSingleCoil(unit, (ushort)start, bits[0])
            : _builder.WriteMultipleCoils(unit, (ushort)start, bits), null, token);
    }

    private async Task<byte[]> ExchangeAsync(Func<byte[]> build, int? readBytes, CancellationToken token)
    {
        await _io.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_closed) throw new IOException("PLC channel is closed.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var ct = timeout.Token;
            var request = build();
            var stream = _client.GetStream();
            await stream.WriteAsync(request, ct).ConfigureAwait(false);
            var header = new byte[7];
            await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
            if (!header.AsSpan(0, 4).SequenceEqual(request.AsSpan(0, 4)) || header[6] != request[6] || length is < 3 or > 254)
                throw new IOException("Unexpected Modbus transaction, unit or length.");
            var pdu = new byte[length - 1];
            await stream.ReadExactlyAsync(pdu, ct).ConfigureAwait(false);
            if (pdu[0] == (request[7] | 128) && pdu.Length == 2)
                throw new PlcDriverException($"Modbus exception {pdu[1]} on function {request[7]}.");
            if (pdu[0] != request[7]) throw new IOException("Unexpected Modbus function.");
            if (readBytes != null)
            {
                if (pdu.Length != readBytes + 2 || pdu[1] != readBytes) throw new IOException("Wrong Modbus byte count.");
            }
            else if (!pdu.AsSpan().SequenceEqual(request.AsSpan(7, 5)))
                throw new IOException("Write acknowledgement does not match address, value or length.");
            return pdu;
        }
        catch (PlcDriverException) { throw; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Dispose();
            throw new TimeoutException("Modbus response timed out.");
        }
        catch
        {
            // A late response must never be consumed by the next transaction.
            Dispose();
            throw;
        }
        finally { _io.Release(); }
    }
}
