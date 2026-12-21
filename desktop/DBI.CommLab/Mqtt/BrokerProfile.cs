using System.Net;
using System.Text;
using System.Text.Json.Serialization;

namespace DBI.CommLab.Mqtt;

public sealed record Subscription([property: JsonRequired] string Filter, [property: JsonRequired] int Qos);

public sealed record BrokerProfile
{
    [JsonRequired] public string Id { get; init; } = Guid.NewGuid().ToString("N");
    [JsonRequired] public string Name { get; init; } = "Local broker";
    [JsonRequired] public string Host { get; init; } = "127.0.0.1";
    [JsonRequired] public int Port { get; init; } = 1883;
    [JsonRequired] public string Version { get; init; } = "5.0";
    [JsonRequired] public string ClientId { get; init; } = "DBI" + Guid.NewGuid().ToString("N")[..20];
    [JsonRequired] public bool Tls { get; init; }
    [JsonRequired] public bool Reconnect { get; init; }
    [JsonRequired] public List<Subscription> Filters { get; init; } = [];
    [JsonIgnore] public string Endpoint =>
        $"{(Tls ? "TLS" : "TCP")} · {(Host.Contains(':') ? "[" + Host + "]" : Host)}:{Port} · MQTT {Version}";

    [JsonIgnore]
    public string? Error
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Id) || string.IsNullOrWhiteSpace(Name) || Name.Any(char.IsControl))
                return "Enter a broker name.";
            if (string.IsNullOrWhiteSpace(Host) || Host != Host.Trim() || Host.Contains('%') ||
                Host.StartsWith('[') || Uri.CheckHostName(Host) == UriHostNameType.Unknown ||
                IPAddress.TryParse(Host, out var address) && address.AddressFamily ==
                    System.Net.Sockets.AddressFamily.InterNetwork && address.ToString() != Host)
                return "Enter a DNS name or unambiguous IP address, without scheme, credentials or port.";
            if (Port is < 1 or > 65535) return "Port must be 1 to 65535.";
            if (Version is not ("3.1.1" or "5.0")) return "Choose MQTT 3.1.1 or 5.0.";
            if (string.IsNullOrWhiteSpace(ClientId) || !TopicRules.StringValid(ClientId) || ClientId.Any(char.IsControl))
                return "Enter a valid client ID.";
            if (Filters == null) return "Missing filter list.";
            var unique = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in Filters)
                if (s == null || s.Qos is < 0 or > 2 || TopicRules.FilterError(s.Filter, Version) != null || !unique.Add(s.Filter))
                    return "Invalid or duplicate filter.";
            return null;
        }
    }
}

public static class TopicRules
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static bool StringValid(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > ushort.MaxValue || text.Contains('\0')) return false;
        try { return Utf8.GetByteCount(text) <= ushort.MaxValue; }
        catch (EncoderFallbackException) { return false; }
    }

    public static string? NameError(string? topic) =>
        !StringValid(topic) ? "Use a topic of 1–65535 UTF-8 bytes without NUL." :
        topic!.Contains('+') || topic.Contains('#') ? "Publish to a concrete topic without wildcards." : null;

    public static string? FilterError(string? filter, string version = "5.0")
    {
        if (!StringValid(filter)) return "Use a filter of 1–65535 UTF-8 bytes without NUL.";
        if (filter!.StartsWith("$share/", StringComparison.Ordinal) && version == "5.0")
        {
            int end = filter.IndexOf('/', 7);
            if (end <= 7 || end == filter.Length - 1 || filter.AsSpan(7, end - 7).IndexOfAny('+', '#') >= 0)
                return "Use $share/group/filter with a concrete, non-empty group.";
        }
        for (int i = 0; i < filter.Length; i++)
        {
            if (filter[i] is not ('#' or '+')) continue;
            if (i > 0 && filter[i - 1] != '/' || i + 1 < filter.Length && (filter[i] == '#' || filter[i + 1] != '/'))
                return "Use + for one complete level or # as the last complete level.";
        }
        return null;
    }

    public static bool Matches(string filter, string topic, string version = "5.0")
    {
        if (FilterError(filter, version) != null || NameError(topic) != null) return false;
        if (version == "5.0" && filter.StartsWith("$share/", StringComparison.Ordinal))
            filter = filter[(filter.IndexOf('/', 7) + 1)..];
        if (topic.StartsWith('$') && filter[0] is '#' or '+') return false;
        var levels = topic.Split('/');
        var pattern = filter.Split('/');
        for (int i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == "#") return true;
            if (i == levels.Length || pattern[i] != "+" && pattern[i] != levels[i]) return false;
        }
        return pattern.Length == levels.Length;
    }
}
