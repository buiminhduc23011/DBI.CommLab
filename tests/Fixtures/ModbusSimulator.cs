using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace CommLab.Fixtures;

/// <summary>Independent TCP peer. Records PDU fields before acknowledging a write.</summary>
public sealed class ModbusSimulator : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _server;
    private int _connections, _reads;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int Connections => Volatile.Read(ref _connections);
    public int Reads => Volatile.Read(ref _reads);
    public ConcurrentQueue<(int Unit, int Function, int Address, int Value)> Writes { get; } = new();
    public bool DropWriteReply { get; init; }
    public bool DropReadReply { get; set; }
    public Task? PauseReads { get; set; }
    public Task? PauseWrites { get; set; }
    public bool SplitReply { get; init; }
    public int? FlipResponseByte { get; set; }
    public ushort[] Words { get; } = new ushort[65536];
    public bool[] Coils { get; } = new bool[65536];

    public ModbusSimulator()
    {
        Words[0] = 1450;
        _listener.Start();
        _server = ServeAsync(_stop.Token);
    }

    private async Task ServeAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(token);
                Interlocked.Increment(ref _connections);
                try { await ServeClientAsync(client.GetStream(), token); }
                catch (IOException) { /* Peer closed a partial request. */ }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
    }

    private async Task ServeClientAsync(NetworkStream stream, CancellationToken token)
    {
        var header = new byte[7];
        while (await stream.ReadAtLeastAsync(header, header.Length, false, token) == header.Length)
        {
            var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
            if (length is < 6 or > 254 || header[2] != 0 || header[3] != 0)
                throw new InvalidDataException("Invalid MBAP header.");
            var request = new byte[length - 1];
            await stream.ReadExactlyAsync(request, token);
            var address = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(1));
            var value = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(3));
            byte fc = request[0];
            byte[] response;
            if (fc is 1 or 2 or 3 or 4 or 16 && address + value > Words.Length)
            {
                if (fc == 16) Writes.Enqueue((header[6], fc, address, value));
                response = [(byte)(fc | 0x80), 2];
            }
            else if (fc is 1 or 2 or 3 or 4)
            {
                Interlocked.Increment(ref _reads);
                if (PauseReads is { } pause) await pause.WaitAsync(token);
                if (DropReadReply) return;
                int bytes = fc < 3 ? (value + 7) / 8 : value * 2;
                response = new byte[bytes + 2];
                response[0] = fc;
                response[1] = checked((byte)bytes);
                for (int i = 0; i < value; i++)
                {
                    if (fc >= 3) BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2 + i * 2), Words[address + i]);
                    else if (Coils[address + i]) response[2 + i / 8] |= (byte)(1 << (i % 8));
                }
            }
            else if (fc is 5 or 6 or 15 or 16)
            {
                Writes.Enqueue((header[6], fc, address, value));
                if (fc == 5) Coils[address] = value == 0xff00;
                if (fc == 6) Words[address] = value;
                if (fc == 15)
                    for (int i = 0; i < value; i++)
                        Coils[address + i] = (request[6 + i / 8] & (1 << (i % 8))) != 0;
                if (PauseWrites is { } pending) await pending.WaitAsync(token);
                if (fc == 16)
                    for (int i = 0; i < value; i++)
                        Words[address + i] = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(6 + 2 * i));
                if (DropWriteReply) return;
                response = request[..5];
            }
            else throw new InvalidDataException($"Unexpected Modbus function {fc}.");
            BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4), checked((ushort)(response.Length + 1)));
            var packet = header.Concat(response).ToArray();
            if (FlipResponseByte is { } index) packet[index] ^= 1;
            if (SplitReply)
            {
                await stream.WriteAsync(packet.AsMemory(0, 5), token);
                await Task.Delay(15, token);
                await stream.WriteAsync(packet.AsMemory(5), token);
            }
            else await stream.WriteAsync(packet, token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        // AcceptTcpClientAsync observes cancellation. Do not free its handle mid-AcceptEx.
        try { await _server; }
        finally
        {
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
