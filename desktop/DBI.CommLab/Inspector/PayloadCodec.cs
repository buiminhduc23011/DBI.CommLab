using System.Text;
using System.Text.Json;

namespace DBI.CommLab.Mqtt;

public enum PayloadMode { Text, JSON, HEX }
public sealed record PayloadPage(string Text, int Index, int Count, string? Error = null);

public static class PayloadCodec
{
    // One page has the same input byte budget as one long Output line.
    public const int PageBytes = MqttLimits.LogLineBytes;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public static byte[] Encode(PayloadMode mode, string input)
    {
        if (mode == PayloadMode.HEX) return FromHex(input);
        if (mode is not (PayloadMode.Text or PayloadMode.JSON)) throw new ArgumentException("Select a payload format.");
        try
        {
            if (input.Length > MqttLimits.PayloadBytes || Utf8.GetByteCount(input) > MqttLimits.PayloadBytes)
                throw TooLarge();
            var bytes = Utf8.GetBytes(input);
            if (mode == PayloadMode.JSON) CheckJson(bytes);
            return bytes;
        }
        catch (EncoderFallbackException) { throw new ArgumentException("Invalid UTF-8 text."); }
    }

    private static bool CheckJson(ReadOnlySpan<byte> bytes)
    {
        try
        {
            // Every level needs at least its opening and closing delimiter.
            // Validate iteratively, even when the indented form would be enormous.
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = MqttLimits.PayloadBytes / 2 });
            long indent = 0;
            while (reader.Read())
            {
                indent += 2L * reader.CurrentDepth;
                if (reader.ValueIsEscaped && reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName)
                    _ = reader.GetString(); // Includes surrogate-pair validation.
            }
            return indent <= PageBytes;
        }
        catch (JsonException e)
        {
            throw new ArgumentException($"Invalid JSON at line {e.LineNumber + 1}, byte {e.BytePositionInLine + 1}.");
        }
        catch (InvalidOperationException) { throw new ArgumentException("Invalid JSON string."); }
    }

    private static ArgumentException TooLarge() => new("Payload exceeds 512 KiB.");

    private static byte[] FromHex(string input)
    {
        var bytes = new byte[Math.Min(input.Length / 2, MqttLimits.PayloadBytes)];
        int n = 0, high = -1;
        foreach (char c in input)
        {
            if (high < 0 && char.IsWhiteSpace(c)) continue;
            int digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => throw new ArgumentException("HEX expects pairs of digits 00–FF.")
            };
            if (high == -1) high = digit;
            else
            {
                if (n == MqttLimits.PayloadBytes) throw TooLarge();
                bytes[n++] = (byte)(high * 16 + digit);
                high = -1;
            }
        }
        if (high >= 0) throw new ArgumentException("Incomplete HEX byte.");
        return n == bytes.Length ? bytes : bytes[..n];
    }

    public static PayloadPage View(MqttEvent item, PayloadMode mode, int page = 0)
    {
        if (!item.Complete) return new("", 0, 1, $"Payload not stored · {item.Length:N0} B exceeds 512 KiB.");
        var data = item.Payload.Span;
        var count = Math.Max(1, (data.Length + PageBytes - 1) / PageBytes);
        if (mode != PayloadMode.HEX && count > 1)
        {
            int start = (count - 1) * PageBytes;
            while (start < data.Length && (data[start] & 0xc0) == 0x80) start++;
            if (start == data.Length) count--;
        }
        page = Math.Clamp(page, 0, count - 1);
        int first = page * PageBytes, last = Math.Min(data.Length, first + PageBytes);
        if (mode == PayloadMode.HEX)
        {
            var hex = Convert.ToHexString(data[first..last]);
            return new(hex.Length == 0 ? "" : string.Create(hex.Length / 2 * 3 - 1, hex, (output, input) =>
            {
                for (int i = 0; i < input.Length / 2; i++)
                {
                    if (i > 0) output[i * 3 - 1] = ' ';
                    output[i * 3] = input[i * 2];
                    output[i * 3 + 1] = input[i * 2 + 1];
                }
            }), page, count);
        }
        try
        {
            Utf8.GetCharCount(data);
            if (mode == PayloadMode.JSON)
            {
                if (CheckJson(data) && count == 1)
                {
                    using var document = JsonDocument.Parse(item.Payload);
                    var pretty = JsonSerializer.Serialize(document.RootElement, Pretty);
                    if (pretty.Length <= PageBytes) return new(pretty, 0, 1);
                }
            }
            // A continuation octet belongs to the page that starts its scalar.
            while (first < data.Length && (data[first] & 0xc0) == 0x80) first++;
            while (last < data.Length && (data[last] & 0xc0) == 0x80) last++;
            return new(Visible(Utf8.GetString(data[first..last])), page, count);
        }
        catch (DecoderFallbackException) { return new("", 0, 1, "Invalid UTF-8 · choose HEX to inspect bytes."); }
        catch (ArgumentException e) { return new("", 0, 1, e.Message); }
    }

    // The exact form distinguishes any two UTF-16 strings, even if a particular
    // font would draw identical glyphs. It is for display only, never reparsed.
    public static string Exact(string input) => Escape(input, true, true);
    public static string Visible(string input, bool oneLine = false) => Escape(input, oneLine, false);

    private static string Escape(string input, bool oneLine, bool exact)
    {
        StringBuilder? result = null;
        for (int i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (oneLine && c == '\\')
            {
                result ??= new StringBuilder(input[..i]);
                result.Append(@"\\");
                continue;
            }
            if (exact ? c is < '!' or > '~' : Hidden(c, oneLine))
            {
                result ??= new StringBuilder(input[..i]);
                result.Append(@"\u").Append(((int)c).ToString("X4"));
            }
            else if (!exact && c == '\uDB40' && i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
            {
                // Supplementary variation selectors and Unicode tags.
                result ??= new StringBuilder(input[..i]);
                result.Append(@"\uDB40\u").Append(((int)input[++i]).ToString("X4"));
            }
            else result?.Append(c);
        }
        return result?.ToString() ?? input;
    }

    private static bool Hidden(char c, bool oneLine) =>
        char.IsControl(c) && (oneLine || c is not ('\t' or '\n' or '\r')) ||
        char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ||
        c is '\u034F' or '\u115F' or '\u1160' or '\u3164' or '\uFFA0' or '\u2028' or '\u2029'
            or >= '\u180B' and <= '\u180F' or >= '\uFE00' and <= '\uFE0F';
}
