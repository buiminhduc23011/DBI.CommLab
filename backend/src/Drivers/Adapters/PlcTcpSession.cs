using System.IO;
using System.Net;
using System.Net.Sockets;

namespace Backend.Drivers.Adapters;

// One request at a time on a TCP connection. A timed out or malformed response
// invalidates the stream, including any part of a frame which arrives later.
internal sealed class PlcTcpSession : IDisposable
{
    private readonly TcpClient _socket = new() { NoDelay = true };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _closed;
    private ushort _reference;
    public ushort NextReference() => ++_reference;
    public int PduSize { get; set; }

    public async Task OpenAsync(PlcEndpoint target, int defaultPort, CancellationToken token)
    {
        var host = target.Host ?? throw new PlcDriverException("Missing PLC address.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try { await _socket.ConnectAsync(IPAddress.Parse(host), target.Port ?? defaultPort, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("PLC connection timed out."); }
    }

    public async Task<byte[]> ExchangeAsync(Func<NetworkStream, CancellationToken, Task<byte[]>> exchange, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_closed) throw new IOException("PLC connection is closed.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            return await exchange(_socket.GetStream(), timeout.Token).ConfigureAwait(false);
        }
        catch (PlcDriverException) { throw; } // Valid device error or local validation.
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Dispose();
            throw new TimeoutException("PLC response timed out.");
        }
        catch
        {
            Dispose();
            throw;
        }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        _closed = true;
        _socket.Dispose();
    }
}

internal sealed class PlcTcpSessions
{
    private readonly Dictionary<string, PlcTcpSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    public async Task OpenAsync(PlcConnectionConfig config, int port, CancellationToken token,
        Func<PlcTcpSession, CancellationToken, Task>? negotiate = null)
    {
        var session = new PlcTcpSession();
        try
        {
            await session.OpenAsync(config.Endpoint, port, token).ConfigureAwait(false);
            if (negotiate != null) await negotiate(session, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (_sessions)
            {
                if (_sessions.Remove(config.Id, out var previous)) previous.Dispose();
                _sessions.Add(config.Id, session);
            }
        }
        catch { session.Dispose(); throw; }
    }

    public void Close(string id)
    {
        lock (_sessions)
            if (_sessions.Remove(id, out var session)) session.Dispose();
    }

    public PlcTcpSession Get(string id)
    {
        lock (_sessions)
            return _sessions.TryGetValue(id, out var session) ? session : throw new IOException("Missing PLC connection.");
    }
}
