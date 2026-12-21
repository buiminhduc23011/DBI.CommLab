using Backend.Drivers.Parsing;

namespace Backend.Drivers.Planning;

public sealed class ReadPackPlanner
{
    private readonly PlcAddressParser _addressParser;
    private sealed record Cache(PlcConnectionConfig Connection, ReadItemRequest[] Requests, ReadPlan Plan);
    private Cache? _last;

    public ReadPackPlanner(PlcAddressParser addressParser)
    {
        _addressParser = addressParser;
    }

    public ReadPlan BuildPlan(PlcConnectionConfig connection, IReadOnlyList<ReadItemRequest> items)
    {
        if (items.Count == 0)
        {
            return new ReadPlan(Array.Empty<ReadPack>(), false, 0, 0, 0);
        }

        var cached = Volatile.Read(ref _last);
        if (cached != null && cached.Connection == connection && cached.Requests.SequenceEqual(items))
            return cached.Plan with { CacheHit = true };

        var requests = items.ToArray();
        var bindings = requests.Select(item => new ReadPackItemBinding(item, _addressParser.Parse(connection, item))).ToList();
        var packs = BuildPacks(connection, bindings);
        var plan = new ReadPlan(packs, false, items.Count, bindings.Count, bindings.Count);
        Volatile.Write(ref _last, new Cache(connection, requests, plan));
        return plan;
    }

    private static IReadOnlyList<ReadPack> BuildPacks(PlcConnectionConfig connection, IReadOnlyList<ReadPackItemBinding> bindings)
    {
        var packs = new List<ReadPack>();
        var groups = bindings
            .GroupBy(x => x.Address.GroupKey, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var ordered = group.OrderBy(x => x.Address.StartUnit).ToList();
            var current = new List<ReadPackItemBinding>();
            var currentStart = -1;
            var currentEnd = -1;
            var sample = ordered[0].Address;
            var maxUnits = GetMaxUnits(sample);
            var allowedGap = sample.PackUnitKind switch
            {
                PlcPackUnitKind.Bit => 8,
                PlcPackUnitKind.Word => 2,
                PlcPackUnitKind.Byte => 2,
                _ => 0
            };

            foreach (var binding in ordered)
            {
                if (current.Count == 0)
                {
                    current.Add(binding);
                    currentStart = binding.Address.StartUnit;
                    currentEnd = binding.Address.EndUnit;
                    continue;
                }

                var candidateEnd = Math.Max(currentEnd, binding.Address.EndUnit);
                var candidateUnits = candidateEnd - currentStart + 1;
                var gap = binding.Address.StartUnit - currentEnd - 1;

                // B/L/F/V word reads start at a bit index and return 16 consecutive bits
                // per word. Adjacent head addresses overlap, so do not combine them by word index.
                bool overlapping = sample.ProtocolFamily == "mitsubishi" && !sample.IsBit &&
                    Adapters.MitsubishiMcpXAdapter.WordAccessToBits(sample.DeviceCode);
                if (!overlapping && gap <= allowedGap && candidateUnits <= maxUnits)
                {
                    current.Add(binding);
                    currentEnd = candidateEnd;
                    continue;
                }

                packs.Add(CreatePack(connection, current, currentStart, currentEnd));
                current = new List<ReadPackItemBinding> { binding };
                currentStart = binding.Address.StartUnit;
                currentEnd = binding.Address.EndUnit;
            }

            if (current.Count > 0)
            {
                packs.Add(CreatePack(connection, current, currentStart, currentEnd));
            }
        }

        return packs;
    }

    private static ReadPack CreatePack(PlcConnectionConfig connection, IReadOnlyList<ReadPackItemBinding> items, int startUnit, int endUnit)
    {
        var first = items[0].Address;
        return new ReadPack(
            connection.Id,
            first.GroupKey,
            first.ProtocolFamily,
            first.MemoryArea,
            first.DeviceCode,
            first.PackUnitKind,
            startUnit,
            endUnit - startUnit + 1,
            first.DbNumber,
            items.ToList());
    }

    private static int GetMaxUnits(NormalizedAddress address)
    {
        return address.ProtocolFamily switch
        {
            "modbus" when address.PackUnitKind == PlcPackUnitKind.Bit => 2000,
            "modbus" when address.PackUnitKind == PlcPackUnitKind.Word => 125,
            "delta" when address.PackUnitKind == PlcPackUnitKind.Bit => 2000,
            "delta" when address.PackUnitKind == PlcPackUnitKind.Word => 125,
            "siemens" when address.PackUnitKind == PlcPackUnitKind.Byte => 200,
            "mitsubishi" when address.PackUnitKind == PlcPackUnitKind.Bit => 1024,
            "mitsubishi" when address.PackUnitKind == PlcPackUnitKind.Word => 256,
            _ => 125
        };
    }
}
