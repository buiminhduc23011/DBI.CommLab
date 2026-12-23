using Backend.Drivers;
using Backend.Drivers.Adapters;
using Backend.Drivers.Execution;
using Backend.Drivers.Parsing;
using Backend.Drivers.Planning;

namespace DBI.CommLab.Runtime;

public enum PlcState { Offline, Connecting, Connected, Stopping }

/// <summary>A session owns a single adapter and serializes all access, including teardown.</summary>
public sealed class PlcRuntime : IAsyncDisposable
{
    private sealed class Session(long generation, PlcConnectionConfig config, IPlcAdapter adapter)
    {
        public long Generation { get; } = generation;
        public PlcConnectionConfig Config { get; } = config;
        public IPlcAdapter Adapter { get; } = adapter;
        public PlcReadExecutor Reader { get; } = new(new ReadPackPlanner(new PlcAddressParser()));
        public SemaphoreSlim Io { get; } = new(1);
        public CancellationTokenSource Lifetime { get; } = new();
        public TaskCompletionSource<long> Open { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PlcState State { get; set; } = PlcState.Connecting;
    }

    private readonly object _sync = new();
    private readonly Func<PlcConnectionConfig, IPlcAdapter> _factory;
    private Session? _current;
    private long _generation, _stale;
    private bool _disposed;

    public PlcRuntime(Func<PlcConnectionConfig, IPlcAdapter>? factory = null) => _factory = factory ?? CreateAdapter;

    public PlcState State { get { lock (_sync) return _current?.State ?? PlcState.Offline; } }
    public long StaleResults => Interlocked.Read(ref _stale);
    public long? Generation { get { lock (_sync) return _current?.Generation; } }
    public PlcConnectionConfig? Active { get { lock (_sync) return _current?.Config; } }

    private static IPlcAdapter CreateAdapter(PlcConnectionConfig config)
    {
        var parser = new PlcAddressParser();
        IPlcAdapter adapter = config.Protocol switch
        {
            "Modbus TCP" => new FluentModbusAdapter(parser),
            "Siemens S7-1200" or "Siemens S7-1500" => new SiemensS7Adapter(parser),
            "Mitsubishi FX3U" or "Mitsubishi FX5U" => new MitsubishiMcpXAdapter(parser),
            "Delta AS" or "Delta DVP" => new DeltaPlcAdapter(parser),
            _ => throw new PlcDriverException("Unsupported PLC protocol.")
        };
        if (adapter.DriverKey != config.DriverKey) throw new PlcDriverException("Driver and protocol do not match.");
        return adapter;
    }

    public Task<long> ConnectAsync(PlcConnectionConfig config, CancellationToken cancellation = default)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellation.ThrowIfCancellationRequested();
            if (_current is { } existing)
            {
                if (existing.Config != config || existing.State == PlcState.Stopping)
                    throw new InvalidOperationException("Stop the active PLC before opening another connection.");
                return existing.Open.Task.WaitAsync(cancellation);
            }
            var session = new Session(++_generation, config, _factory(config));
            _current = session;
            // Start the connect under the IO lease. A concurrent Stop must never overtake it.
            session.Io.Wait();
            _ = Task.Run(() => OpenAsync(session, cancellation));
            return session.Open.Task;
        }
    }

    private async Task OpenAsync(Session s, CancellationToken cancel)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, s.Lifetime.Token);
        Exception? failure = null;
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            await s.Adapter.ConnectAsync(s.Config, linked.Token).ConfigureAwait(false);
            lock (_sync)
            {
                CheckCurrent(s, linked.Token);
                s.State = PlcState.Connected;
                s.Open.TrySetResult(s.Generation);
            }
        }
        catch (Exception ex) { failure = ex; }
        finally { s.Io.Release(); }

        if (failure is null) return;
        try { await StopAsync(s).ConfigureAwait(false); }
        catch (Exception ex) { failure = new AggregateException(failure, ex); }
        if (failure is OperationCanceledException) s.Open.TrySetCanceled();
        else s.Open.TrySetException(failure);
    }

    public Task<ReadBatchResponse> ReadAsync(long generation, IReadOnlyList<ReadItemRequest> items,
        CancellationToken cancellation = default) =>
        UseAsync(generation, (s, ct) => s.Reader.ExecuteAsync(s.Config, s.Adapter, items, ct), cancellation);

    public Task<PlcWriteResponse> WriteAsync(long generation, PlcWriteRequest request,
        CancellationToken cancellation = default) =>
        UseAsync(generation, (s, ct) => s.Adapter.WriteAsync(s.Config, request, ct), cancellation);

    private async Task<T> UseAsync<T>(long generation, Func<Session, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        Session session;
        CancellationTokenSource operation;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_current is not { State: PlcState.Connected } s || s.Generation != generation)
                throw new InvalidOperationException("PLC offline or target changed.");
            session = s;
            operation = CancellationTokenSource.CreateLinkedTokenSource(ct, s.Lifetime.Token);
        }

        using (operation)
        {
            await session.Io.WaitAsync(operation.Token).ConfigureAwait(false);
            try
            {
                // Several 1.x drivers do synchronous socket IO even though their contract returns a Task.
                var result = await Task.Run(() =>
                {
                    operation.Token.ThrowIfCancellationRequested();
                    return action(session, operation.Token);
                }).ConfigureAwait(false);
                lock (_sync) CheckCurrent(session, operation.Token);
                return result;
            }
            finally { session.Io.Release(); }
        }
    }

    private void CheckCurrent(Session session, CancellationToken token)
    {
        if (_current == session && session.State != PlcState.Stopping && !token.IsCancellationRequested) return;
        Interlocked.Increment(ref _stale);
        throw new OperationCanceledException("Discarded a late PLC result.", token);
    }

    public Task DisconnectAsync()
    {
        lock (_sync) return _current is null ? Task.CompletedTask : StopAsync(_current);
    }

    private Task StopAsync(Session s)
    {
        lock (_sync)
        {
            if (s.State == PlcState.Stopping) return s.Closed.Task;
            s.State = PlcState.Stopping;
            s.Lifetime.Cancel();
            _ = Task.Run(async () =>
            {
                await s.Io.WaitAsync().ConfigureAwait(false);
                Exception? failure = null;
                try { await s.Adapter.DisconnectAsync(s.Config, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { failure = ex; }
                finally
                {
                    s.Io.Release();
                    s.Lifetime.Dispose();
                    lock (_sync)
                    {
                        if (_current == s) _current = null;
                        if (failure is null) s.Closed.TrySetResult();
                        else s.Closed.TrySetException(failure);
                    }
                }
            });
            return s.Closed.Task;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            _disposed = true;
            return new ValueTask(DisconnectAsync());
        }
    }
}
