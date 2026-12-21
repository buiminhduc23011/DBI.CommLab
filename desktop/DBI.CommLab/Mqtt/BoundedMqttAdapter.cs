using System.Buffers;
using System.IO;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MQTTnet;
using MQTTnet.Adapter;
using MQTTnet.Channel;
using MQTTnet.Diagnostics.Logger;
using MQTTnet.Formatter;
using MQTTnet.Implementations;
using MQTTnet.Packets;
using MQTTnet.Protocol;

namespace DBI.CommLab.Mqtt;

public readonly record struct IncomingStats(int Count, int Bytes, int PeakCount, int PeakBytes, long Waits);

// MQTTnet queues decoded PUBLISH packets before calling the application. Reserve at the
// fixed header, before the SDK allocates its body. One reader and one ordered callback.
internal sealed class IncomingBudget
{
    private readonly Queue<int> _sizes = new();
    private TaskCompletionSource? _space;
    private int _bytes, _peakCount, _peakBytes;
    private long _waits;

    public IncomingStats Snapshot
    {
        get { lock (_sizes) return new(_sizes.Count, _bytes, _peakCount, _peakBytes, _waits); }
    }

    public async Task AdmitAsync(int size, CancellationToken ct)
    {
        if (size is < 1 or > MqttLimits.PacketBytes) throw new ArgumentOutOfRangeException(nameof(size));
        while (true)
        {
            Task ready;
            lock (_sizes)
            {
                ct.ThrowIfCancellationRequested();
                if (_sizes.Count < MqttLimits.BatchCount && _bytes + size <= MqttLimits.BatchBytes)
                {
                    _sizes.Enqueue(size);
                    _bytes += size;
                    _peakCount = Math.Max(_peakCount, _sizes.Count);
                    _peakBytes = Math.Max(_peakBytes, _bytes);
                    return;
                }
                _waits++;
                ready = (_space ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await ready.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public void Release()
    {
        lock (_sizes)
        {
            _bytes -= _sizes.Dequeue();
            _space?.TrySetResult();
            _space = null;
        }
    }
}

internal sealed class BoundedMqttAdapter : IMqttClientAdapterFactory
{
    public IncomingBudget Budget { get; } = new();
    public volatile bool TooLarge, Malformed, CertificateRejected;
    public volatile uint OutboundLimit = uint.MaxValue;

    public IMqttChannelAdapter CreateClientAdapter(MqttClientOptions options, MqttPacketInspector inspector, IMqttNetLogger logger)
    {
        var channel = new GuardedChannel(new MqttTcpChannel(options), this);
        var formatter = new MqttPacketFormatterAdapter(options.ProtocolVersion,
            new MqttBufferWriter(options.WriterBufferSize, options.WriterBufferSizeMax));
        var adapter = new MqttChannelAdapter(channel, formatter, logger)
        {
            AllowPacketFragmentation = false, PacketInspector = inspector
        };
        return new Acknowledgements(adapter);
    }

    internal sealed class OutboundTooLargeException : Exception;
    internal sealed class DeniedException(MqttPubRecReasonCode code) : Exception
    {
        public MqttPubRecReasonCode Code { get; } = code;
    }

    private sealed class GuardedChannel(IMqttChannel inner, BoundedMqttAdapter owner) : IMqttChannel
    {
        private static readonly UTF8Encoding Strict = new(false, true);
        private int _header, _length, _left;
        private bool _publish;

        public X509Certificate2 ClientCertificate => inner.ClientCertificate;
        public EndPoint RemoteEndPoint => inner.RemoteEndPoint;
        public EndPoint LocalEndPoint => inner.LocalEndPoint;
        public bool IsSecureConnection => inner.IsSecureConnection;
        public Task ConnectAsync(CancellationToken token) => inner.ConnectAsync(token);
        public Task DisconnectAsync(CancellationToken token) => inner.DisconnectAsync(token);
        public void Dispose() => inner.Dispose();

        public Task WriteAsync(ReadOnlySequence<byte> bytes, bool end, CancellationToken token)
        {
            // The factory disables fragmentation so this is the complete encoded packet.
            if (!end || bytes.Length > owner.OutboundLimit) throw new OutboundTooLargeException();
            return inner.WriteAsync(bytes, end, token);
        }

        private InvalidDataException Invalid()
        {
            owner.Malformed = true;
            return new InvalidDataException("Invalid MQTT packet.");
        }

        public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            int read = await inner.ReadAsync(buffer, offset, count, token).ConfigureAwait(false);
            if (read == 0) return 0;
            // Pinned MQTTnet reads exactly the two initial bytes, then individual length
            // octets and finally chunks of one body. Fail closed if that contract changes.
            if (_left > 0)
            {
                if (read > _left) throw Invalid();
                _left -= read;
                if (_left == 0 && _publish) ValidateTopic(buffer);
                return read;
            }
            for (int i = offset; i < offset + read; i++)
            {
                byte b = buffer[i];
                if (_header == 0)
                {
                    _publish = (b >> 4) == 3;
                    if (_publish && ((b & 6) == 6 || (b & 14) == 8)) throw Invalid();
                    _length = 0;
                    _header = 1;
                    continue;
                }
                _length |= (b & 127) << (7 * (_header - 1));
                _header++;
                if (b >= 128)
                {
                    if (_header == 5) throw Invalid();
                    continue;
                }
                int size = _header + _length;
                if (size > MqttLimits.PacketBytes)
                {
                    owner.TooLarge = true;
                    throw new InvalidDataException("MQTT packet exceeds receive limit.");
                }
                if (_header > 2 && b == 0 || _publish && _length < 3 || i != offset + read - 1) throw Invalid();
                _left = _length;
                _header = 0;
                if (_publish) await owner.Budget.AdmitAsync(size, token).ConfigureAwait(false);
            }
            return read;
        }

        // No inbound topic aliases are advertised. Verify UTF-8 before SDK replacement fallback.
        private void ValidateTopic(byte[] body)
        {
            if (body.Length != _length) throw Invalid();
            int size = (body[0] << 8) | body[1];
            if (size == 0 || size > _length - 2) throw Invalid();
            var bytes = body.AsSpan(2, size);
            if (bytes.IndexOfAny((byte)0, (byte)'#', (byte)'+') >= 0) throw Invalid();
            try { Strict.GetCharCount(bytes); }
            catch (DecoderFallbackException) { throw Invalid(); }
        }
    }

    // MQTTnet 5.1.0.1559 normally proceeds to PUBREL even on a negative PUBREC.
    // MQTT 5 §4.3.3 ends that exchange at PUBREC. Stop just this request before the send.
    private sealed class Acknowledgements(IMqttChannelAdapter inner) : IMqttChannelAdapter
    {
        private volatile MqttPubRecPacket? _denied;
        public X509Certificate2 ClientCertificate => inner.ClientCertificate;
        public EndPoint RemoteEndPoint => inner.RemoteEndPoint;
        public EndPoint LocalEndPoint => inner.LocalEndPoint;
        public bool IsSecureConnection => inner.IsSecureConnection;
        public MqttPacketFormatterAdapter PacketFormatterAdapter => inner.PacketFormatterAdapter;
        public long BytesReceived => inner.BytesReceived;
        public long BytesSent => inner.BytesSent;
        public void ResetStatistics() => inner.ResetStatistics();
        public Task ConnectAsync(CancellationToken token) => inner.ConnectAsync(token);
        public Task DisconnectAsync(CancellationToken token) => inner.DisconnectAsync(token);
        public void Dispose() => inner.Dispose();

        public async Task<MqttPacket> ReceivePacketAsync(CancellationToken ct)
        {
            var packet = await inner.ReceivePacketAsync(ct).ConfigureAwait(false);
            if (packet is MqttPubRecPacket rec && (int)rec.ReasonCode >= 128) _denied = rec;
            return packet;
        }

        public Task SendPacketAsync(MqttPacket packet, CancellationToken ct)
        {
            if (packet is MqttPubRelPacket rel && _denied is { } failure && rel.PacketIdentifier == failure.PacketIdentifier)
            {
                _denied = null;
                throw new DeniedException(failure.ReasonCode);
            }
            return inner.SendPacketAsync(packet, ct);
        }
    }
}
