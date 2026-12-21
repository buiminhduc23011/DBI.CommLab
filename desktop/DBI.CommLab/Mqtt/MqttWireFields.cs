using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace DBI.CommLab.Mqtt;

// Validate fields where MQTTnet's decoded defaults cannot distinguish invalid wire
// values from omitted ones. Keep bytes with the SDK, never keep a second payload.
internal static class MqttWireFields
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static InvalidDataException Invalid() => new("Invalid MQTT packet.");

    private ref struct Fields(ReadOnlySpan<byte> body)
    {
        private ReadOnlySpan<byte> _data = body;
        public int Remaining => _data.Length;
        public ReadOnlySpan<byte> Take(int count)
        {
            if ((uint)count > (uint)_data.Length) throw Invalid();
            var result = _data[..count];
            _data = _data[count..];
            return result;
        }
        public int Byte() => Take(1)[0];
        public int Short() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
        public int Length()
        {
            int value = 0;
            for (int shift = 0; shift < 28; shift += 7)
            {
                int b = Byte();
                if (b == 0 && shift != 0) throw Invalid();
                value |= (b & 127) << shift;
                if (b < 128) return value;
            }
            throw Invalid();
        }
        public void Text(bool topic = false)
        {
            var bytes = Take(Short());
            if (bytes.Contains((byte)0) || topic && (bytes.IsEmpty || bytes.IndexOfAny((byte)'+', (byte)'#') >= 0))
                throw Invalid();
            try { Utf8.GetCharCount(bytes); }
            catch (DecoderFallbackException) { throw Invalid(); }
        }

        public void Properties(int type)
        {
            var properties = new Fields(Take(Length()));
            ulong seen = 0;
            while (properties.Remaining > 0)
            {
                int key = properties.Length();
                // Topic alias maximum advertised by this client is 0. No inbound aliases are legal.
                if (key is > 0x2a or 0x23) throw Invalid();
                ulong mask = 1UL << key;
                if ((seen & mask) != 0 && key is not (0x26 or 0x0b)) throw Invalid();
                seen |= mask;
                switch (key)
                {
                    case 0x01 or 0x24 or 0x25 or 0x28 or 0x29 or 0x2a:
                        if (properties.Byte() > 1) throw Invalid();
                        break;
                    case 0x02 or 0x11:
                        properties.Take(4);
                        break;
                    case 0x03 or 0x12 or 0x15 or 0x1a or 0x1c or 0x1f:
                        properties.Text();
                        break;
                    case 0x08: properties.Text(topic: true); break;
                    case 0x09 or 0x16: properties.Take(properties.Short()); break;
                    case 0x0b:
                        if (type != 3 || properties.Length() == 0) throw Invalid();
                        break;
                    case 0x13 or 0x22: properties.Take(2); break;
                    case 0x21:
                        if (properties.Short() == 0) throw Invalid();
                        break;
                    case 0x26:
                        properties.Text();
                        properties.Text();
                        break;
                    case 0x27:
                        if (BinaryPrimitives.ReadUInt32BigEndian(properties.Take(4)) == 0) throw Invalid();
                        break;
                    default: throw Invalid();
                }
            }
        }
    }

    public static void Validate(byte header, byte[] body, bool v5)
    {
        int type = header >> 4;
        var data = new Fields(body);
        if (type != 3 && (header & 15) != (type == 6 ? 2 : 0)) throw Invalid();
        switch (type)
        {
            case 2: // CONNACK
                if (data.Byte() != 0) throw Invalid(); // This client always requests a clean session.
                data.Take(1);
                if (v5) data.Properties(type);
                break;
            case 3: // PUBLISH
                data.Text(topic: true);
                if ((header & 6) != 0 && data.Short() == 0) throw Invalid();
                if (v5) data.Properties(type);
                return;
            case 4 or 5 or 6 or 7: // PUBACK, PUBREC, PUBREL, PUBCOMP
                if (data.Short() == 0) throw Invalid();
                if (v5 && data.Remaining > 0)
                {
                    int reason = data.Byte();
                    if (type >= 6 ? reason is not (0 or 0x92) :
                        reason is not (0 or 0x10 or 0x80 or 0x83 or 0x87 or 0x90 or 0x91 or 0x97 or 0x99)) throw Invalid();
                    if (data.Remaining > 0) data.Properties(type);
                }
                break;
            case 9 or 11: // Exactly one filter per request
                if (data.Short() == 0) throw Invalid();
                if (v5) data.Properties(type);
                if (type == 9)
                {
                    int code = data.Byte();
                    if (code is not (0 or 1 or 2 or 0x80) &&
                        (!v5 || code is not (0x83 or 0x87 or 0x8f or 0x91 or 0x97 or 0x9e or 0xa1 or 0xa2)))
                        throw Invalid();
                }
                else if (v5 && data.Byte() is not (0 or 0x11 or 0x80 or 0x83 or 0x87 or 0x8f or 0x91)) throw Invalid();
                break;
            default: return;
        }
        if (data.Remaining != 0) throw Invalid();
    }

    // The pinned v5 encoder also applies a 3.1.1-only rule requiring a username.
    // It encodes an empty placeholder. Remove that field and flag for password-only
    // v5, preserving exactly the generated client ID, properties and binary password.
    public static byte[] PasswordOnly(ReadOnlySpan<byte> packet)
    {
        var data = new Fields(packet);
        if (data.Byte() != 0x10) throw Invalid();
        int length = data.Length();
        if (data.Remaining != length) throw Invalid();
        var body = packet[^length..];
        data.Take(7);
        if (body[6] != 5 || (data.Byte() & 0xc6) != 0xc2) throw Invalid();
        data.Take(2);
        data.Take(data.Length());
        data.Take(data.Short());
        int user = length - data.Remaining;
        if (data.Short() != 0) throw Invalid();
        data.Take(data.Short());
        if (data.Remaining != 0) throw Invalid();
        int size = length - 2;
        int header = size < 128 ? 2 : size < 16384 ? 3 : 4;
        var result = new byte[size + header];
        result[0] = 0x10;
        for (int i = 1; i < header; i++, size >>= 7)
            result[i] = (byte)((size & 127) | (size >= 128 ? 128 : 0));
        body[..user].CopyTo(result.AsSpan(header));
        result[header + 7] &= 0x7f;
        body[(user + 2)..].CopyTo(result.AsSpan(header + user));
        return result;
    }
}
