using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using MQTTnet.Extensions.ManagedClient;
using Wolverine.Transports.Sending;

namespace Wolverine.MQTT.Internals;

/// <summary>
///     GH-7149. An inline endpoint hands its messages to the managed client's queue in memory, and they count as sent
///     even while the client is disconnected. So a stop has to look after that queue as it does after a sending agent
/// </summary>
public partial class MqttTransport : IDrainsAtShutdown
{
    private long _lastAttemptStarted;

    private IEnumerable<IManagedMqttClient> clientsWithPendingMessages()
    {
        return Tenants.Select(x => x.Client).Prepend(Client)
            .OfType<IManagedMqttClient>().Where(x => x.PendingApplicationMessagesCount > 0);
    }

    // The client reconnects by itself and then sends its queue, so the last attempt is to give it the time
    private bool isWaitingForConnection => _lastAttemptStarted > 0 &&
                                           Stopwatch.GetElapsedTime(_lastAttemptStarted) < ShutdownDrain.LastAttemptTime;

    bool IDrainsAtShutdown.HoldsMessages => clientsWithPendingMessages().Any();

    bool IDrainsAtShutdown.IsSending =>
        clientsWithPendingMessages().Any(x => x.IsConnected || isWaitingForConnection);

    bool IDrainsAtShutdown.TryResumeForLastAttempt()
    {
        if (_lastAttemptStarted > 0 || !clientsWithPendingMessages().Any()) return false;

        _lastAttemptStarted = Stopwatch.GetTimestamp();
        return true;
    }

    bool IDrainsAtShutdown.HasGivenUp { get; set; }

    void IDrainsAtShutdown.FlushBatches()
    {
    }

    void IDrainsAtShutdown.WarnAboutUnsentMessages()
    {
        var topics = clientsWithPendingMessages().OfType<ManagedMqttClient>().SelectMany(x => x.PendingTopics())
            .GroupBy(x => x).ToArray();
        if (topics.Length == 0) return;

        var names = topics.Take(ShutdownDrain.MaximumIds).Select(x => $"{x.Count()} x {x.Key}").Join(", ");
        if (topics.Length > ShutdownDrain.MaximumIds) names += ", ...";

        _logger.LogWarning(
            "{Count} message(s) in the queue of the MQTT client for {Protocol} were not sent, or not confirmed as sent, before the application stopped. Nothing else has a copy, so take them as lost. An endpoint with SendInline() leaves its messages in that queue while the client is disconnected. Topics: {Topics}",
            topics.Sum(x => x.Count()), Protocol, names);
    }
}
