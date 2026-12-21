using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using Backend.Drivers.Parsing;
using Sharp7;

namespace Backend.Drivers.Adapters;

// ISO-on-TCP, one S7 ANY item per PDU. Verify the reference, parameters and
// actual byte count before exposing a value. Sharp7 supplies the area/type codes.
public sealed class SiemensS7Adapter(PlcAddressParser parser) : IPlcAdapter
{
    private readonly PlcTcpSessions _clients = new();
    public string DriverKey => "sharp7";

    public Task ConnectAsync(PlcConnectionConfig config, CancellationToken cancellationToken)
    {
        int rack = config.Endpoint.Rack ?? 0, slot = config.Endpoint.Slot ?? 1;
        if (rack is < 0 or > 7 || slot is < 0 or > 31)
            throw new PlcDriverException("Invalid S7 rack or slot.");
        var selector = (byte)((rack << 5) | slot);
        return _clients.OpenAsync(config, 102, cancellationToken, async (session, token) =>
        {
            await session.ExchangeAsync(async (stream, ct) =>
            {
                byte[] connect = [3, 0, 0, 22, 17, 0xe0, 0, 0, 0, 1, 0, 0xc0, 1, 10, 0xc1, 2, 1, 0, 0xc2, 2, 1, selector];
                var confirm = await Send(stream, connect, ct).ConfigureAwait(false);
                if (confirm.Length < 11 || confirm[4] != confirm.Length - 5 || confirm[5] != 0xd0 ||
                    Word(confirm, 6) != 1 || confirm[10] != 0)
                    throw new IOException("Invalid COTP connection confirmation.");
                for (var index = 11; index < confirm.Length;)
                {
                    if (index + 2 > confirm.Length || index + 2 + confirm[index + 1] > confirm.Length)
                        throw new IOException("Malformed COTP option.");
                    var option = confirm[index];
                    int length = confirm[index + 1];
                    if (option is 0xc1 or 0xc2 && (length != 2 || Word(confirm, index + 2) != (option == 0xc2 ? 256 + selector : 256)))
                        throw new IOException("Unexpected COTP transport selector.");
                    index += length + 2;
                }
                var setup = Job(session, 8, 0);
                setup[17] = 0xf0;
                SetWord(setup, 19, 1);
                SetWord(setup, 21, 1);
                SetWord(setup, 23, 480);
                var reply = await Send(stream, setup, ct).ConfigureAwait(false);
                Check(reply, setup, 8);
                if (reply.Length != 27 || reply[20] != 0 || Word(reply, 21) == 0 || Word(reply, 23) == 0 ||
                    Word(reply, 25) is < 240 or > 480)
                    throw new IOException("Invalid S7 negotiation.");
                session.PduSize = Word(reply, 25);
                return Array.Empty<byte>();
            }, token).ConfigureAwait(false);
        });
    }

    public Task DisconnectAsync(PlcConnectionConfig config, CancellationToken cancellationToken)
    {
        _clients.Close(config.Id);
        return Task.CompletedTask;
    }

    private static int Word(byte[] bytes, int position) => BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(position));
    private static void SetWord(byte[] bytes, int position, int value) =>
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(position), checked((ushort)value));

    private static byte[] Job(PlcTcpSession session, int parameterBytes, int dataBytes)
    {
        var request = new byte[17 + parameterBytes + dataBytes];
        request[0] = 3;
        SetWord(request, 2, request.Length);
        request[4] = 2;
        request[5] = 0xf0;
        request[6] = 0x80;
        request[7] = 0x32;
        request[8] = 1;
        SetWord(request, 11, session.NextReference());
        SetWord(request, 13, parameterBytes);
        SetWord(request, 15, dataBytes);
        return request;
    }

    private static async Task<byte[]> Send(NetworkStream stream, byte[] request, CancellationToken ct)
    {
        await stream.WriteAsync(request, ct).ConfigureAwait(false);
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int length = Word(header, 2);
        if (header[0] != 3 || header[1] != 0 || length is < 7 or > 487)
            throw new IOException("Invalid S7 TPKT header or length.");
        var response = new byte[length];
        header.CopyTo(response, 0);
        await stream.ReadExactlyAsync(response.AsMemory(4), ct).ConfigureAwait(false);
        return response;
    }

    private static void Check(byte[] reply, byte[] request, int parameters)
    {
        if (reply.Length < 19 + parameters || !reply.AsSpan(4, 4).SequenceEqual(request.AsSpan(4, 4)) ||
            reply[8] != 3 || Word(reply, 9) != 0 || Word(reply, 11) != Word(request, 11) ||
            Word(reply, 13) != parameters || Word(reply, 15) != reply.Length - 19 - parameters ||
            reply[19] != request[17])
            throw new IOException("Unexpected S7 function, PDU reference or length.");
        // A PDU-level failure is not an item status. Do not keep a channel usable
        // based on the error field alone when the rest of the envelope may be invalid.
        if (Word(reply, 17) != 0) throw new IOException($"S7 PDU error {Word(reply, 17):X4}.");
    }

    private static Task<byte[]> Transfer(PlcTcpSession session, string area, int db, int startBit, int count,
        bool bit, byte[]? payload, CancellationToken token) => session.ExchangeAsync(async (stream, ct) =>
    {
        // Exclude TPKT/COTP. S7 write overhead is 10 + 14 + 4, read response 12 + 2 + 4.
        int maximum = session.PduSize - (payload == null ? 18 : 28);
        if (db is < 0 or > 65535 || startBit < 0 || count < 1 || count > maximum ||
            startBit + (bit ? 1 : 8L * count) > 0x1000000)
            throw new PlcDriverException("Unsupported S7 address or span.");
        var job = Job(session, 14, payload == null ? 0 : 4 + payload.Length);
        if (job.Length > session.PduSize + 7) throw new PlcDriverException("S7 request too long.");
        job[17] = payload == null ? (byte)4 : (byte)5;
        job[18] = 1;
        job[19] = 0x12;
        job[20] = 10;
        job[21] = 0x10;
        job[22] = bit ? (byte)S7WordLength.Bit : (byte)S7WordLength.Byte;
        SetWord(job, 23, count);
        SetWord(job, 25, db);
        job[27] = (byte)(area switch
        {
            "DB" => S7Area.DB, "M" => S7Area.MK, "I" => S7Area.PE, "Q" => S7Area.PA,
            _ => throw new PlcDriverException("Unsupported S7 area.")
        });
        job[28] = (byte)(startBit >> 16);
        SetWord(job, 29, startBit & 65535);
        if (payload != null)
        {
            job[32] = bit ? (byte)3 : (byte)4;
            SetWord(job, 33, bit ? 1 : count * 8);
            payload.CopyTo(job, 35);
        }
        var response = await Send(stream, job, ct).ConfigureAwait(false);
        if (response.Length > session.PduSize + 7) throw new IOException("S7 reply exceeded negotiated PDU size.");
        Check(response, job, 2);
        if (response.Length < 22 || response[20] != 1)
            throw new IOException("Invalid S7 item count or PDU size.");
        if (response[21] != 0xff)
        {
            if (payload != null ? response.Length != 22 :
                response.Length != 25 || response[22] != 0 || Word(response, 23) != 0)
                throw new IOException("Malformed S7 item error.");
            throw new PlcDriverException($"S7 device item status {response[21]:X2}.");
        }
        if (payload != null)
        {
            if (response.Length != 22) throw new IOException("Unexpected S7 write receipt length.");
            return Array.Empty<byte>();
        }
        if (response.Length != 25 + count || response[22] != 4 || Word(response, 23) != count * 8)
            throw new IOException("Unexpected S7 data size or transport type.");
        return response[25..];
    }, token);

    public async Task<PackExecutionResult> ReadPackAsync(PlcConnectionConfig config, ReadPack pack, CancellationToken token)
    {
        var bytes = await Transfer(_clients.Get(config.Id), pack.MemoryArea, pack.DbNumber ?? 0,
            checked(pack.StartUnit * 8), pack.UnitCount, false, null, token).ConfigureAwait(false);
        return new(DateTimeOffset.UtcNow, Bytes: bytes);
    }

    public async Task<PlcWriteResponse> WriteAsync(PlcConnectionConfig config, PlcWriteRequest request, CancellationToken token)
    {
        try
        {
            var address = parser.Parse(config, new("write", request.Address, request.DataType, "W"));
            if (address.MemoryArea == "I" || request.Values.Count == 0 ||
                (address.IsBit && request.Values.Count != 1) ||
                (!address.IsBit && (address.DeviceCode.EndsWith('W') ? 2 : address.DeviceCode.EndsWith('D') ? 4 : -1)
                    != PlcDataTypeParser.GetByteCount(address.DataType)))
                throw new PlcDriverException("Unsupported Siemens write destination or selector width.");
            byte[] payload;
            if (address.IsBit) payload = [FluentModbusAdapter.ParseBool(request.Values[0]) ? (byte)1 : (byte)0];
            else
            {
                var words = FluentModbusAdapter.EncodeWords(address.DataType, request.Values);
                payload = new byte[words.Length * 2];
                for (int i = 0; i < words.Length; i++) SetWord(payload, 2 * i, words[i]);
            }
            await Transfer(_clients.Get(config.Id), address.MemoryArea, address.DbNumber ?? 0,
                checked(address.StartUnit * 8 + address.BitOffset), payload.Length, address.IsBit, payload, token).ConfigureAwait(false);
            return new(true, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) { return new(false, DateTimeOffset.UtcNow, ex.Message); }
    }
}
