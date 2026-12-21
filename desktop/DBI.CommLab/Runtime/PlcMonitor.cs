using System.Diagnostics;
using System.Globalization;
using Backend.Drivers;
using Backend.Drivers.Parsing;
using DBI.CommLab.Models;

namespace DBI.CommLab.Runtime;

public enum WriteOutcome { Blocked, Unknown, Acknowledged, ReadBack }

/// <summary>Dispatcher-owned state. The runtime runs all transport calls off the UI thread.</summary>
public sealed class PlcMonitor : IAsyncDisposable
{
    private readonly PlcRuntime _runtime = new();
    private ReadItemRequest[] _items = [];
    private readonly List<Register> _rows = [];
    private Task _reading = Task.CompletedTask;
    private PendingWrite? _pending;
    private bool _writing;
    private long _revision;
    private string? _invalid;
    private int _discarded;
    public long Discarded => _runtime.StaleResults + _discarded;

    public PlcProfile? Profile { get; private set; }
    public PlcState State => _runtime.State;
    public bool Writing => _writing;
    public long Skipped { get; private set; }
    public long Errors { get; private set; }
    public long Cycles { get; private set; }
    public int Requests { get; private set; }
    public double LastCycleMs { get; private set; }
    public string? LastError { get; private set; }
    public event Action? Updated;

    public async Task StartAsync(PlcProfile profile)
    {
        if (Profile != null || State != PlcState.Offline || _writing)
            throw new InvalidOperationException("Stop the active PLC before starting another.");
        var config = PlcRules.Connection(profile);
        Profile = profile;
        Errors = Skipped = Cycles = Requests = 0;
        LastCycleMs = 0;
        LastError = null;
        try
        {
            var open = _runtime.ConnectAsync(config);
            var generation = _runtime.Generation;
            Updated?.Invoke();
            await open;
            if (_runtime.Generation != generation || State != PlcState.Connected) return;
            Edited(profile);
            await PollAsync();
        }
        catch
        {
            if (Profile == profile && State == PlcState.Offline) Profile = null;
            Updated?.Invoke();
            throw;
        }
    }

    public async Task StopAsync()
    {
        _revision++;
        _pending = null;
        var stop = _runtime.DisconnectAsync();
        Updated?.Invoke();
        try { await stop; }
        finally
        {
            if (Profile != null)
                foreach (var row in Profile.WatchTables.SelectMany(t => t.Registers)) row.Quality = "N/A";
            Profile = null;
            _items = [];
            _rows.Clear();
            Updated?.Invoke();
        }
    }

    public void Edited(PlcProfile profile)
    {
        if (Profile != profile || State != PlcState.Connected || _runtime.Active is not { } config) return;
        _pending = null;
        _revision++;
        _invalid = null;
        _rows.Clear();
        var items = new List<ReadItemRequest>();
        var parser = new PlcAddressParser();
        foreach (var table in profile.WatchTables)
        foreach (var row in table.Registers)
        {
            try
            {
                PlcRules.Resolve(config, row.Address, row.DataType, parser);
                // IDs from older projects are scoped per table and can contain delimiters.
                var id = $"{table.Id.Length}:{table.Id}{row.Id}";
                items.Add(new(id, row.Address, row.DataType));
                _rows.Add(row);
            }
            catch (ArgumentException error)
            {
                row.Quality = "Bad";
                _invalid ??= $"{table.Name} · {row.Address} · {error.Message}";
            }
        }
        _items = [.. items];
        Updated?.Invoke();
    }

    public Task PollAsync()
    {
        if (State != PlcState.Connected) return Task.CompletedTask;
        if (!_reading.IsCompleted || _writing)
        {
            Skipped++;
            Updated?.Invoke();
            return Task.CompletedTask;
        }
        return _reading = ReadAsync();
    }

    private async Task ReadAsync()
    {
        if (_runtime.Generation is not long generation || State != PlcState.Connected) return;
        var revision = _revision;
        var start = Stopwatch.GetTimestamp();
        // The user may edit the live list between sending the request and receiving a result.
        var items = _items;
        bool lost = false;
        bool SameSession() => _runtime.Generation == generation && State == PlcState.Connected;
        bool Current() => revision == _revision && SameSession();
        try
        {
            var response = await _runtime.ReadAsync(generation, items);
            lost = response.Stats.TransportFailed;
            if (!Current())
            {
                _discarded++;
                // An edit invalidates sample values, but it cannot restore a broken socket.
                if (lost && SameSession())
                {
                    Errors++;
                    LastError = "PLC transport failed during an edit.";
                    await StopAsync();
                }
                return;
            }
            Requests = response.Stats.DriverRequestCount;
            LastError = _invalid;
            for (var i = 0; i < response.Items.Count; i++)
            {
                var result = response.Items[i];
                var row = _rows[i];
                row.Quality = result.Quality;
                if (result.Quality != "Good")
                {
                    LastError ??= $"{row.Address} · {result.Error ?? result.Quality}";
                    continue;
                }
                Apply(row, result);
            }
        }
        catch (Exception error)
        {
            if (!Current()) { _discarded++; return; }
            LastError = error.Message;
            Requests = 0;
            foreach (var row in _rows) row.Quality = "Bad";
        }
        if (LastError != null) Errors++;
        LastCycleMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Cycles++;
        Updated?.Invoke();
        if (lost && SameSession()) await StopAsync();
    }

    private static void Apply(Register row, ReadItemResult result)
    {
        row.Value = result.Value is bool bit ? (bit ? "1" : "0") :
            Convert.ToString(result.Value, CultureInfo.InvariantCulture) ?? "";
        row.LastUpdate = result.TimestampUtc.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        row.Quality = "Good";
    }

    public bool CanWrite(PlcProfile profile, Register row) => !_writing && IsWritable(profile, row);

    private bool IsWritable(PlcProfile profile, Register row)
    {
        if (State != PlcState.Connected || profile != Profile || row.RwMode != "W" ||
            !profile.WatchTables.Any(t => t.Registers.Contains(row)) ||
            !PlcRules.Writable(profile.Protocol, row.Address, row.DataType)) return false;
        try
        {
            var config = PlcRules.Connection(profile);
            PlcRules.Resolve(config, row.Address, row.DataType);
            return _runtime.Active == config;
        }
        catch (ArgumentException) { return false; }
    }

    public sealed class PendingWrite
    {
        internal PendingWrite(long generation, long revision, PlcProfile profile, Register row, string input)
        {
            Generation = generation;
            Revision = revision;
            Profile = profile;
            Row = row;
            Request = new(row.Address, row.DataType, [input]);
            Summary = $"{profile.Protocol} · {PlcRules.Endpoint(PlcRules.Connection(profile))}\n\n" +
                $"Address   {row.Address}\nType         {row.DataType}\nValue       {input}\n\n" +
                $"Profile    {profile.Name.ReplaceLineEndings(" ")}\nTag          {row.TagName.ReplaceLineEndings(" ")}";
        }
        internal long Generation { get; }
        internal long Revision { get; }
        internal PlcProfile Profile { get; }
        internal Register Row { get; }
        internal PlcWriteRequest Request { get; }
        public string Summary { get; }
    }

    public PendingWrite Prepare(PlcProfile profile, Register row, string input)
    {
        _pending = null;
        if (!CanWrite(profile, row)) throw new InvalidOperationException("Target unavailable or read only.");
        if (PlcRules.ValueError(row.DataType, input) is { } error) throw new ArgumentException(error);
        var effective = row.DataType == "Float"
            ? float.Parse(input, NumberStyles.Float, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture)
            : input.Trim();
        return _pending = new(_runtime.Generation!.Value, _revision, profile, row, effective);
    }

    public void Cancel(PendingWrite change)
    {
        if (_pending == change) _pending = null;
    }

    private bool Current(PendingWrite change) =>
        _runtime.Generation == change.Generation && _revision == change.Revision &&
        change.Row.Address == change.Request.Address && change.Row.DataType == change.Request.DataType &&
        IsWritable(change.Profile, change.Row);

    public async Task<WriteOutcome> ConfirmAsync(PendingWrite change)
    {
        if (_pending != change || _writing) return WriteOutcome.Blocked;
        _pending = null;
        _writing = true;
        Updated?.Invoke();
        var outcome = WriteOutcome.Unknown;
        bool SameSession() => _runtime.Generation == change.Generation && State == PlcState.Connected;
        try
        {
            await _reading;
            if (!Current(change)) return WriteOutcome.Blocked;
            var ack = await _runtime.WriteAsync(change.Generation, change.Request);
            if (!SameSession()) return WriteOutcome.Unknown;
            if (!ack.Success)
            {
                LastError = "PLC write not confirmed. Stopped without retry.";
                Errors++;
                await StopAsync();
                return WriteOutcome.Unknown;
            }
            outcome = WriteOutcome.Acknowledged;
            if (!Current(change)) return outcome;
            var request = new ReadItemRequest("readback", change.Request.Address, change.Request.DataType);
            var response = await _runtime.ReadAsync(change.Generation, [request]);
            if (!SameSession()) return outcome;
            if (response.Stats.TransportFailed)
            {
                LastError = "Lost connection during readback.";
                Errors++;
                await StopAsync();
                return outcome;
            }
            if (!Current(change)) return outcome;
            if (response.Items is [{ Quality: "Good" } item])
            {
                Apply(change.Row, item);
                return WriteOutcome.ReadBack;
            }
            change.Row.Quality = "Bad";
            LastError = "Readback failed.";
            Errors++;
            return outcome;
        }
        catch (Exception ex)
        {
            if (SameSession())
            {
                LastError = ex.Message;
                Errors++;
                await StopAsync();
            }
            return outcome;
        }
        finally
        {
            _writing = false;
            Updated?.Invoke();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(); }
        finally { await _runtime.DisposeAsync(); }
    }
}
