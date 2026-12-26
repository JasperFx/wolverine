using JasperFx.Core;
using Wolverine.Configuration;
using Wolverine.Transports;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// Reports what the listeners and senders already know. It only contacts Azure when they cannot tell: to see whether a
/// failed send would work now, and in an application that has no listener to report anything
/// </summary>
internal class AzureEventHubsHealthCheck : WolverineTransportHealthCheck
{
    private readonly AzureEventHubsTransport _transport;
    private readonly TimeProvider _clock;

    public AzureEventHubsHealthCheck(AzureEventHubsTransport transport, TimeProvider? clock = null)
    {
        _transport = transport;
        _clock = clock ?? TimeProvider.System;
    }

    public override string TransportName => "Azure Event Hubs";

    // A named broker has a scheme of its own, which is what its endpoint URIs carry
    public override string Protocol => _transport.Protocol;

    /// <summary>
    /// Test seam for the check of a hub's send link
    /// </summary>
    internal Func<AzureEventHub, Task<bool>> CheckSending { get; set; } = hub => hub.CheckSendingAsync();

    public override async Task<TransportHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var data = new Dictionary<string, object>();
        var messages = new List<string>();
        var status = TransportHealthStatus.Healthy;

        void report(TransportHealthStatus severity, string message)
        {
            if (severity > status) status = severity;
            messages.Add(message);
        }

        var listeners = _transport.Listeners;
        foreach (var listener in listeners)
        {
            var name = listener.HubName;
            data[$"{name}: running"] = listener.IsRunning;

            // None at all is fine when there are more nodes than partitions
            data[$"{name}: partitions"] = listener.OwnedPartitions.Order().Join(", ");

            if (!listener.IsRunning)
            {
                report(TransportHealthStatus.Unhealthy, $"The listener for event hub {name} has stopped processing");
            }

            foreach (var problem in listener.Problems.Current)
            {
                data[$"{name}: last error"] = $"{problem.At:O} {problem.Exception.Message}";

                // Without the hub's partitions there is no connection at all. Anything else leaves the rest working
                report(problem is { Activity: EventHubActivity.ReadHub, Kind: EventHubProblemKind.Failing }
                    ? TransportHealthStatus.Unhealthy
                    : TransportHealthStatus.Degraded, $"The listener for event hub {name} {problem}");
            }
        }

        var senders = _transport.Hubs.Where(x => x.SendProblems.Current.Count > 0).ToList();
        if (listeners.Count == 0 && senders.Count == 0)
        {
            senders.AddRange(_transport.Hubs.Where(x => x.Role == EndpointRole.Application).Take(1));
        }

        foreach (var hub in senders)
        {
            try
            {
                if (await CheckSending(hub).WaitAsync(cancellationToken))
                {
                    hub.SendProblems.Succeeded(EventHubActivity.Send);
                }
                else
                {
                    report(TransportHealthStatus.Degraded, $"Event hub {hub.HubName} does not exist");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                data[$"{hub.HubName}: last error"] = e.Message;
                report(e is EventHubRefusedException ? TransportHealthStatus.Degraded : TransportHealthStatus.Unhealthy,
                    $"Event hub {hub.HubName} cannot be sent to: {e.Message}");
            }
        }

        return new TransportHealthResult(TransportName, Protocol, status,
            messages.Count == 0 ? null : messages.Join("; "), _clock.GetUtcNow(), data);
    }
}
