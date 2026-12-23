using MQTTnet;
using MQTTnet.Protocol;
using static DBI.CommLab.Mqtt.MqttResult;

namespace DBI.CommLab.Mqtt;

public sealed partial class MqttSession
{
    public Task<MqttResult> SubscribeAsync(Subscription subscription, CancellationToken token)
    {
        if (TopicRules.FilterError(subscription.Filter, _profile.Version) is { } invalid)
            return Task.FromResult(new MqttResult(MqttCode.Invalid, invalid));
        if (subscription.Qos is < 0 or > 2)
            return Task.FromResult(new MqttResult(MqttCode.Invalid, "Choose QoS 0, 1 or 2."));
        return Execute(null, (link, ct) => SetFilter(link, subscription, false, ct), token);
    }

    private async Task<MqttResult> SetFilter(Link link, Subscription subscription, bool restoring, CancellationToken ct)
    {
        var (filter, requested) = subscription;
        var capabilities = link.Options!;
        if (_profile.Version == "5.0" && (!capabilities.WildcardSubscriptionAvailable && filter.IndexOfAny(['+', '#']) >= 0 ||
            !capabilities.SharedSubscriptionAvailable && filter.StartsWith("$share/", StringComparison.Ordinal)))
            return new(MqttCode.SubscriptionDenied, "The broker does not support this filter.");
        var options = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(filter, (MqttQualityOfServiceLevel)requested).Build();
        var response = await link.Client.SubscribeAsync(options, ct).ConfigureAwait(false);
        var code = response.Items.Single().ResultCode;
        lock (_gate)
        {
            // A decoded excessive grant is a protocol error even when the command
            // deadline expires before we acquire the lock. Manual stop still wins.
            if ((int)code < 128 && (int)code > requested)
            {
                if (!Current(link, CancellationToken.None)) return Stale;
                link.Lost.TrySetResult(InvalidPacket);
                return InvalidPacket;
            }
            if (!CanCommitFilter(link, ct)) return Stale;
            if ((int)code >= 128)
                return new(MqttCode.SubscriptionDenied, "SUBACK · " + code);
            if (!restoring)
            {
                _desired[filter] = subscription;
                _active[filter] = new(filter, requested, (int)code);
            }
        }
        return new(MqttCode.Subscribed, $"SUBACK · QoS {(int)code} granted (requested {requested}).", (int)code);
    }

    public Task<MqttResult> UnsubscribeAsync(string filter, CancellationToken token)
    {
        if (TopicRules.FilterError(filter, _profile.Version) is { } invalid)
            return Task.FromResult(new MqttResult(MqttCode.Invalid, invalid));
        return Execute(null, async (link, ct) =>
        {
            var options = new MqttClientUnsubscribeOptionsBuilder().WithTopicFilter(filter).Build();
            var response = await link.Client.UnsubscribeAsync(options, ct).ConfigureAwait(false);
            var code = response.Items.Single().ResultCode;
            if (code is not (MqttClientUnsubscribeResultCode.Success or MqttClientUnsubscribeResultCode.NoSubscriptionExisted))
                return new(MqttCode.SubscriptionDenied, "UNSUBACK · " + code);
            lock (_gate)
            {
                if (!CanCommitFilter(link, ct)) return Stale;
                _desired.Remove(filter);
                _active.Remove(filter);
            }
            return new(MqttCode.Unsubscribed, "UNSUBACK · " + code);
        }, token);
    }

    public Task<MqttResult> PublishAsync(long generation, string topic, ReadOnlyMemory<byte> payload, int qos,
        bool retain, CancellationToken token)
    {
        if (TopicRules.NameError(topic) is { } invalid) return Task.FromResult(new MqttResult(MqttCode.Invalid, invalid));
        if (qos is < 0 or > 2 || payload.Length > MqttLimits.PayloadBytes)
            return Task.FromResult(new MqttResult(MqttCode.Invalid, "Choose QoS 0–2 and a payload up to 512 KiB."));
        // Own the bytes before returning control to an editor or awaiting network work.
        var bytes = payload.ToArray();
        return Execute(generation, async (link, ct) =>
        {
            if (_profile.Version == "5.0" && ((int)link.Options!.MaximumQoS < qos || retain && !link.Options.RetainAvailable))
                return new(MqttCode.PublishDenied, "The broker does not support the selected QoS or retain option.");
            var packet = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(bytes)
                .WithQualityOfServiceLevel((MqttQualityOfServiceLevel)qos).WithRetainFlag(retain).Build();
            var response = await link.Client.PublishAsync(packet, ct).ConfigureAwait(false);
            if (qos == 2 && response.PacketIdentifier == link.Adapter.FailedCompletion)
            {
                var failure = new MqttResult(MqttCode.Uncertain, "PUBCOMP · broker lost the packet ID after PUBREC. " + Uncertain.Message);
                link.Lost.TrySetResult(failure);
                return failure;
            }
            if (response.ReasonCode is not (MqttClientPublishReasonCode.Success or MqttClientPublishReasonCode.NoMatchingSubscribers))
                return new(MqttCode.PublishDenied, "Publish rejected · " + response.ReasonCode);
            lock (_gate)
            {
                if (!Current(link, ct)) return Uncertain;
                _sent++;
                _sentBytes += bytes.Length;
            }
            if (qos == 0) return new(MqttCode.Sent, "QoS 0 · sent without broker acknowledgement.");
            if (response.ReasonCode == MqttClientPublishReasonCode.NoMatchingSubscribers)
                return new(MqttCode.NoSubscribers, "Broker acknowledged · no matching subscribers.");
            return new(MqttCode.Acknowledged, qos == 1 ? "PUBACK · broker acknowledged." : "PUBREC / PUBCOMP · broker acknowledged.");
        }, token);
    }

    // Called under _gate after receiving an ACK. If the deadline won, the broker may
    // already have changed membership. Reject further commands on this connection.
    private bool CanCommitFilter(Link link, CancellationToken token)
    {
        if (Current(link, token)) return true;
        if (token.IsCancellationRequested && Current(link, CancellationToken.None))
            link.Lost.TrySetResult(new(MqttCode.Timeout, "Filter confirmation expired. Closing the connection."));
        return false;
    }

    private bool Current(Link link, CancellationToken token) =>
        link == _link && _state != MqttState.Disconnecting && _lifetime?.IsCancellationRequested == false &&
        link.Generation == _generation && link.Client.IsConnected &&
        !link.Lost.Task.IsCompleted && !token.IsCancellationRequested && !link.End.IsCancellationRequested;

    private async Task<MqttResult> Execute(long? generation, Func<Link, CancellationToken, Task<MqttResult>> send,
        CancellationToken token)
    {
        Link link;
        lock (_gate)
        {
            if (_disposed) return Disposed;
            if (token.IsCancellationRequested) return Cancelled;
            if (_state != MqttState.Connected || _link == null || !Current(_link, token)) return Offline;
            if (generation != null && generation != _generation) return Stale;
            link = _link;
            if (!link.Command.Wait(0)) return Busy;
        }
        try
        {
            using var command = CancellationTokenSource.CreateLinkedTokenSource(token, link.End.Token);
            command.CancelAfter(MqttLimits.Timeout);
            MqttResult outcome;
            try
            {
                outcome = await Task.Run(async () =>
                {
                    lock (_gate)
                        if (!Current(link, command.Token)) return Cancelled;
                    return await send(link, command.Token).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex.GetBaseException() is BoundedMqttAdapter.DeniedException denied)
            {
                outcome = new(MqttCode.PublishDenied, "PUBREC · " + denied.Code);
            }
            catch (Exception ex) when (ex.GetBaseException() is BoundedMqttAdapter.OutboundTooLargeException)
            {
                outcome = new(MqttCode.PacketTooLarge, "Packet exceeds the broker's maximum size. Nothing sent.");
            }
            catch (Exception ex)
            {
                // A late acknowledgement must never match a later command. Retire the clean
                // connection, restore only the last confirmed filters, never the publish.
                var failure = Failure(link, ex);
                if (!link.Lifetime.IsCancellationRequested && link.Client.IsConnected) link.Lost.TrySetResult(failure);
                // Retire also cancels link.End. That is not a user cancellation.
                // Retain the protocol verdict even if teardown ran before the SDK continuation.
                if (generation.HasValue) outcome = Uncertain;
                else if (link.Adapter.Malformed || link.Adapter.TooLarge) outcome = failure;
                else if (token.IsCancellationRequested || link.Lifetime.IsCancellationRequested) outcome = Cancelled;
                else if (link.Lost.Task.IsCompletedSuccessfully)
                    outcome = await link.Lost.Task.ConfigureAwait(false);
                else outcome = link.End.IsCancellationRequested ? Cancelled : failure;
            }
            lock (_gate)
            {
                if (_link == link && _state == MqttState.Connected) _last = outcome;
            }
            return outcome;
        }
        finally { link.Command.Release(); }
    }
}
