using System.Buffers;
using System.IO;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Collections.Concurrent;
using System.Security.Cryptography;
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
    private readonly ConcurrentQueue<bool> _deliver = new();
    public bool DeliverQosTwo() => _deliver.TryDequeue(out var deliver) && deliver;
    public bool PasswordOnly { get; set; }
    public volatile int FailedCompletion = -1;
    public IncomingBudget Budget { get; } = new();
    public volatile bool TooLarge, Malformed, CertificateRejected;
    public volatile uint OutboundLimit = uint.MaxValue;

    public IMqttChannelAdapter CreateClientAdapter(MqttClientOptions options, MqttPacketInspector inspector, IMqttNetLogger logger)
    {
        var channel = new GuardedChannel(new MqttTcpChannel(options), this, options.ProtocolVersion == MqttProtocolVersion.V500);
        var formatter = new MqttPacketFormatterAdapter(options.ProtocolVersion,
            new MqttBufferWriter(options.WriterBufferSize, options.WriterBufferSizeMax));
        var adapter = new MqttChannelAdapter(channel, formatter, logger)
        {
            AllowPacketFragmentation = false, PacketInspector = inspector
        };
        return new Acknowledgements(adapter, this);
    }

    internal sealed class OutboundTooLargeException : Exception;
    internal sealed class DeniedException(MqttPubRecReasonCode code) : Exception
    {
        public MqttPubRecReasonCode Code { get; } = code;
    }

    private sealed class GuardedChannel(IMqttChannel inner, BoundedMqttAdapter owner, bool v5) : IMqttChannel
    {
        private byte _flags;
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
            if (owner.PasswordOnly && bytes.FirstSpan[0] == 0x10)
            {
                if (!v5 || !bytes.IsSingleSegment) throw Invalid();
                return SendCredentials(MqttWireFields.PasswordOnly(bytes.FirstSpan), token);
            }
            return inner.WriteAsync(bytes, end, token);
        }

        private async Task SendCredentials(byte[] packet, CancellationToken token)
        {
            try { await inner.WriteAsync(new ReadOnlySequence<byte>(packet), true, token).ConfigureAwait(false); }
            finally { CryptographicOperations.ZeroMemory(packet); }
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
                if (_left == 0)
                {
                    if (buffer.Length != _length) throw Invalid();
                    try { MqttWireFields.Validate(_flags, buffer, v5); }
                    catch (InvalidDataException) { throw Invalid(); }
                }
                return read;
            }
            for (int i = offset; i < offset + read; i++)
            {
                byte b = buffer[i];
                if (_header == 0)
                {
                    _flags = b;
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
                if (_length == 0 && b == 0 && (_flags >> 4) is not (13 or 14 or 15)) throw Invalid();
                _left = _length;
                _header = 0;
                if (_publish) await owner.Budget.AdmitAsync(size, token).ConfigureAwait(false);
            }
            return read;
        }

    }

    // MQTTnet 5.1.0.1559 normally proceeds to PUBREL even on a negative PUBREC.
    // MQTT 5 §4.3.3 ends that exchange at PUBREC. Stop just this request before the send.
    private sealed class Acknowledgements(IMqttChannelAdapter inner, BoundedMqttAdapter owner) : IMqttChannelAdapter
    {
        // Updated on the single packet reader, in wire order, before MQTTnet enqueues
        // messages for its independent callback task. A repeated QoS 2 PUBLISH still
        // gets a PUBREC, but only the first is delivered until the matching PUBREL.
        private readonly HashSet<ushort> _outstanding = [];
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
            if (packet is MqttPublishPacket { QualityOfServiceLevel: MqttQualityOfServiceLevel.ExactlyOnce } publish)
                owner._deliver.Enqueue(_outstanding.Add(publish.PacketIdentifier));
            else if (packet is MqttPubRelPacket release) _outstanding.Remove(release.PacketIdentifier);
            else if (packet is MqttPubCompPacket complete && complete.ReasonCode != MqttPubCompReasonCode.Success)
                owner.FailedCompletion = complete.PacketIdentifier;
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
