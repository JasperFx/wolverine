using Microsoft.Extensions.Hosting;
using Wolverine.Pulsar.Internal;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace Wolverine.Pulsar;

public static class PulsarReplayExtensions
{
    /// <summary>
    /// Run a bounded, one-shot replay of a Pulsar topic's history back through the normal Wolverine
    /// handler pipeline (GH-3184). Uses a throwaway, non-durable <c>Reader</c> cursor and never touches
    /// any live durable subscription, so steady-state consumption is undisturbed. Replayed messages are
    /// re-handled, so handlers should be idempotent.
    /// </summary>
    /// <param name="host">A running Wolverine host configured with the Pulsar transport.</param>
    /// <param name="request">The bounded window to replay.</param>
    /// <param name="token"></param>
    public static Task<PulsarReplayResult> ReplayPulsarTopicAsync(this IHost host, PulsarReplayRequest request,
        CancellationToken token = default)
    {
        return host.ReplayPulsarTopicAsync(request, null, token);
    }

    /// <summary>
    /// Run a bounded, one-shot Pulsar replay against a specific named broker registered with
    /// <c>AddNamedPulsarBroker()</c>, or the default broker when <paramref name="brokerName"/> is null. See
    /// <see cref="ReplayPulsarTopicAsync(IHost, PulsarReplayRequest, CancellationToken)"/>. GH-6065.
    /// </summary>
    public static async Task<PulsarReplayResult> ReplayPulsarTopicAsync(this IHost host, PulsarReplayRequest request,
        string? brokerName, CancellationToken token = default)
    {
        var runtime = host.GetRuntime();
        var transport = FindTransport(runtime.Options.Transports, brokerName);

        return await new PulsarReplay(transport, runtime).ExecuteAsync(request, token);
    }

    internal static PulsarTransport FindTransport(TransportCollection transports, string? brokerName)
    {
        if (brokerName == null)
        {
            return transports.GetOrCreate<PulsarTransport>();
        }

        // BrokerName lower cases the name, as it did when the broker was registered
        var name = new BrokerName(brokerName);

        return transports.OfType<PulsarTransport>().FirstOrDefault(x => x.Protocol == name.Name)
               ?? throw new ArgumentOutOfRangeException(nameof(brokerName),
                   $"No Pulsar broker named '{brokerName}' is registered. Use AddNamedPulsarBroker() to register it.");
    }
}
