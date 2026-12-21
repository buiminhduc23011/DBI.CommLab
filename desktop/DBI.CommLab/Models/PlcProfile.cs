using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace DBI.CommLab.Models;

public sealed class PlcProfile
{
    public static IReadOnlyList<string> Protocols { get; } =
        ["Modbus TCP", "Siemens S7-1200", "Siemens S7-1500", "Mitsubishi FX3U", "Mitsubishi FX5U", "Delta AS", "Delta DVP"];

    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Primary PLC";
    public string Protocol { get; set; } = "Modbus TCP";
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 502;
    public int PollIntervalMs { get; set; } = 1000;
    public int? StationId { get; set; }
    public int? Rack { get; set; }
    public int? Slot { get; set; }
    public int? NetworkNo { get; set; }
    public int? StationNo { get; set; }
    public List<WatchTable> WatchTables { get; init; } = [];
}

public sealed class WatchTable
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Watch Table 1";
    public List<Register> Registers { get; init; } = [];
}

public sealed class Register : INotifyPropertyChanged
{
    private string _value = "", _quality = "N/A", _lastUpdate = "-";
    private string _tagName = "", _address = "", _dataType = "Int16", _rwMode = "R";
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string TagName { get => _tagName; set => Change(ref _tagName, value); }
    public string Address { get => _address; set => Change(ref _address, value); }
    public string DataType { get => _dataType; set => Change(ref _dataType, value); }
    public string RwMode { get => _rwMode; set => Change(ref _rwMode, value); }
    public string Value { get => _value; set => Change(ref _value, value); }
    public string LastUpdate { get => _lastUpdate; set => Change(ref _lastUpdate, value); }
    [JsonIgnore] public string Quality { get => _quality; set => Change(ref _quality, value); }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Change(ref string field, string value, [CallerMemberName] string? name = null)
    {
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new(name));
    }
}
