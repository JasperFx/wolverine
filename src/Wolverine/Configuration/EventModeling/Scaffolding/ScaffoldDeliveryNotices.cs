using JasperFx.Events.EventModeling;

namespace Wolverine.Configuration.EventModeling.Scaffolding;

public static partial class ScaffoldNoticeCodes
{
    /// <summary>
    ///     GH-6682. A message's declared delivery guarantee is not met by an endpoint it crosses; the notice names the
    ///     configuration line that would meet it and the endpoint it goes on.
    /// </summary>
    public const string DeliveryNotMet = "delivery-not-met";

    /// <summary>
    ///     GH-6682. A message's declared ordering is not kept by an endpoint it crosses; the notice names the
    ///     configuration line that would keep it and the endpoint it goes on.
    /// </summary>
    public const string OrderingNotMet = "ordering-not-met";
}

/// <summary>
///     GH-6682 (jasperfx#1438). The scaffold's advice for each declared delivery guarantee or ordering the current
///     configuration does not meet: the exact configuration line that would meet it and the endpoint it goes on. Advice
///     only -- the scaffold never changes configuration, and the durable outbox and inbox are per-endpoint choices to
///     make with the team rather than defaults.
/// </summary>
public static class ScaffoldDeliveryNotices
{
    private const string LocalScheme = "local://";

    /// <summary>One notice per declared guarantee or ordering an observed endpoint does not meet.</summary>
    public static IReadOnlyList<ScaffoldNotice> For(EventModelDescriptor model)
    {
        var notices = new List<ScaffoldNotice>();
        foreach (var message in (model.Messages ?? []).OrderBy(x => x.MessageType.Name, StringComparer.Ordinal))
        {
            if (!message.IsDeclared) continue;

            var name = message.MessageType.Name;
            foreach (var observation in message.Observations)
            {
                if (message.Guarantee is { } guarantee && !MessageDeliveryDescriptor.Satisfies(guarantee, observation) &&
                    DeliveryAdvice(name, guarantee, observation) is { } delivery)
                {
                    add(notices, name, ScaffoldNoticeCodes.DeliveryNotMet,
                        $"to deliver {name} {guarantee}, {delivery}. The scaffold changes no configuration.");
                }

                if (message.Ordering != MessageOrdering.Unordered &&
                    !MessageDeliveryDescriptor.Satisfies(message.Ordering, message.OrderingKey, observation) &&
                    OrderingAdvice(name, message.Ordering, message.OrderingKey, observation) is { } ordering)
                {
                    var declared = MessageDeliveryDescriptor.DescribeOrdering(message.Ordering, message.OrderingKey);
                    add(notices, name, ScaffoldNoticeCodes.OrderingNotMet,
                        $"to keep {name} {declared}, {ordering}. The scaffold changes no configuration.");
                }
            }
        }

        return notices;
    }

    private static void add(List<ScaffoldNotice> notices, string subject, string code, string text)
    {
        // A local queue is both ends, and says the same thing for each
        if (notices.Any(x => x.Subject == subject && x.Message == text)) return;
        notices.Add(new ScaffoldNotice(ScaffoldNoticeKind.Warning, subject, text) { Code = code });
    }

    /// <summary>
    ///     What <paramref name="observation" /> needs to deliver <paramref name="guarantee" />: the end, the exact
    ///     configuration line, and the endpoint it goes on. Null when there is nothing to configure, which is always the
    ///     case for <see cref="DeliveryGuarantee.FireAndForget" />: a guarantee is a floor, and every end keeps it.
    /// </summary>
    public static string? DeliveryAdvice(string messageType, DeliveryGuarantee guarantee, MessageEndpointObservation observation)
    {
        var sender = observation.Side == MessageEndpointSide.Sender;
        var end = sender ? "the sender" : "the listener";
        var endpoint = observation.Endpoint ?? "its endpoint";

        switch (guarantee)
        {
            case DeliveryGuarantee.AtLeastOnce:
            case DeliveryGuarantee.EffectivelyOnce:
                // A durable sender with the outbox; a durable listener with the inbox, or an inline listener that
                // acknowledges after handling on a broker that redelivers (MessageDeliveryDescriptor.Expectation)
                var lossless = sender
                    ? observation.Durability == EndpointDurability.Durable && observation.UsesOutbox
                    : MessageDeliveryDescriptor.HoldsUntilHandled(observation);

                if (!lossless)
                {
                    if (observation.Durability == EndpointDurability.Durable)
                    {
                        return $"{end} on {endpoint} is durable but the application has no message store for the {(sender ? "outbox" : "inbox")}: configure message persistence, such as opts.PersistMessagesWithPostgresql(...) or the store's IntegrateWithWolverine()";
                    }

                    // A local queue is both ends, so the advice is the same from either
                    if (isLocal(endpoint))
                    {
                        return $"the local queue {endpoint} needs {localQueue(endpoint)}.UseDurableInbox(), or opts.Policies.UseDurableLocalQueues() for every local queue; a durable local queue is both the outbox and the inbox, a choice to make with your team";
                    }

                    if (sender)
                    {
                        return $"the sender needs .UseDurableOutbox() on the subscriber rule that sends it to {endpoint}, or opts.Policies.UseDurableOutboxOnAllSendingEndpoints(); the durable outbox is a choice to make with your team, not a default";
                    }

                    // An inline listener that still loses it has no broker redelivering to it, so only the inbox helps
                    return observation.Durability == EndpointDurability.Inline
                        ? $"the listener needs .UseDurableInbox() on the listener {endpoint}, or opts.Policies.UseDurableInboxOnAllListeners(); nothing redelivers to it what it does not acknowledge. The durable inbox is a choice to make with your team, not a default"
                        : $"the listener needs .UseDurableInbox() on the listener {endpoint}, or opts.Policies.UseDurableInboxOnAllListeners(); on a broker that redelivers what is not acknowledged, .ProcessInline() also keeps it, since it acknowledges only after handling. Either is a choice to make with your team, not a default";
                }

                if (guarantee == DeliveryGuarantee.EffectivelyOnce && !sender && !observation.Deduplicated)
                {
                    return $"the listener on {endpoint} needs de-duplication: [Deduplicated] on the handler of {messageType}, or opts.Policies.RequireDeduplicationId(...) for the handlers it should cover, with the publisher setting each message's DeduplicationId (or opts.MessageDeduplication.ByMessage<{messageType}>(...)). An idempotent handler or the inbox's envelope-id check does not count";
                }

                return null;

            case DeliveryGuarantee.AtMostOnce:
                if (sender && isLocal(endpoint))
                {
                    return $"the local queue {endpoint} can never send inline; route {messageType} to a transport endpoint with .SendInline() instead";
                }

                if (sender)
                {
                    return observation.Durability != EndpointDurability.Inline
                        ? $"the sender needs .SendInline() on the subscriber rule that sends it to {endpoint}"
                        : $"the sender on {endpoint} needs no sending failure rule that retries the send";
                }

                if (observation.Durability == EndpointDurability.Durable)
                {
                    return isLocal(endpoint)
                        ? $"the local queue {endpoint} needs {localQueue(endpoint)}.BufferedInMemory()"
                        : $"the listener needs .BufferedInMemory() on the listener {endpoint}, which acknowledges on receipt, or .ProcessInline() where nothing redelivers to it";
                }

                // The broker delivers it again after a crash, so only acknowledging on receipt stops a second handling.
                // GH-6715: a Kafka listener commits only finished records in every mode, buffered too, so
                // .BufferedInMemory() is no answer there
                if (MessageDeliveryDescriptor.HoldsUntilHandled(observation))
                {
                    return isKafka(endpoint)
                        ? $"the listener on {endpoint} acknowledges after handling, so a crash hands {messageType} over again: a Kafka listener commits only finished records whether it is inline or buffered. AtMostOnce on Kafka needs .TailFromLatest(), which never reads a record twice but skips what arrives while no listener runs, or FireAndForget declared instead; either is a choice to make with your team"
                        : $"the listener on {endpoint} acknowledges after handling on a broker that redelivers, so a crash hands {messageType} over again: it needs .BufferedInMemory(), which acknowledges on receipt";
                }

                return $"the listener on {endpoint} needs no error policy that retries or requeues {messageType}: remove the RetryWithCooldown/RetryTimes/Requeue/ScheduleRetry rules that apply to its handler";

            // FireAndForget asks nothing of an end: every configuration keeps it (a guarantee is a floor)
        }

        return null;
    }

    /// <summary>
    ///     What <paramref name="observation" /> needs to keep <paramref name="ordering" />: the end, the exact configuration
    ///     line, and the endpoint it goes on. Null when there is nothing to configure.
    /// </summary>
    public static string? OrderingAdvice(string messageType, MessageOrdering ordering, string? orderingKey,
        MessageEndpointObservation observation)
    {
        var endpoint = observation.Endpoint ?? "its endpoint";
        var member = string.IsNullOrWhiteSpace(orderingKey) ? "Key" : orderingKey.Trim();
        var rule = $"opts.MessagePartitioning.ByMessage<{messageType}>(x => x.{member}.ToString())";

        if (observation.Side == MessageEndpointSide.Sender)
        {
            return ordering switch
            {
                MessageOrdering.OrderedBy => $"the sender on {endpoint} needs a group id for each message to key it by: {rule}",
                MessageOrdering.Sequential => $"the sender on {endpoint} spreads messages over partitions by group id; to keep every message in one sequence, give them all one group id, such as opts.MessagePartitioning.ByMessage<{messageType}>(_ => \"{messageType}\")",
                _ => null
            };
        }

        return ordering switch
        {
            MessageOrdering.Sequential => isLocal(endpoint)
                ? $"the local queue {endpoint} needs {localQueue(endpoint)}.Sequential()"
                : $"the listener needs .Sequential() (and .ListenerCount(1)) on the listener {endpoint}",
            MessageOrdering.OrderedBy when observation.Ordering == MessageOrdering.OrderedBy =>
                $"the listener on {endpoint} partitions by {observation.OrderingKey ?? "another member"}; group {messageType} by {member} instead: {rule}",
            MessageOrdering.OrderedBy => isLocal(endpoint)
                ? $"the local queue {endpoint} needs {localQueue(endpoint)}.PartitionProcessingByGroupId(PartitionSlots.Five), with {rule}"
                : $"the listener needs .PartitionProcessingByGroupId(PartitionSlots.Five) on the listener {endpoint}, with {rule}",
            _ => null
        };
    }

    private static bool isKafka(string endpoint) => endpoint.StartsWith("kafka://", StringComparison.OrdinalIgnoreCase);

    private static bool isLocal(string endpoint) => endpoint.StartsWith(LocalScheme, StringComparison.OrdinalIgnoreCase);

    private static string localQueue(string endpoint)
    {
        var name = endpoint.Substring(LocalScheme.Length).TrimEnd('/');
        return $"opts.LocalQueue(\"{name}\")";
    }
}
