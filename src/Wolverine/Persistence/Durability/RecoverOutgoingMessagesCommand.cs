using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Transports.Sending;

namespace Wolverine.Persistence.Durability;

public class RecoverOutgoingMessagesCommand : IAgentCommand
{
    // The most pages of DurabilitySettings.RecoveryBatchSize envelopes one pass hands to the sending agent
    private const int MaximumPages = 100;

    private readonly IMessageStore _store;
    private readonly ILogger _logger;
    private readonly ISendingAgent _sendingAgent;

    public RecoverOutgoingMessagesCommand(ISendingAgent sendingAgent, IMessageStore store, ILogger logger)
    {
        _sendingAgent = sendingAgent;
        _store = store;
        _logger = logger;
    }

    public async Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime,
        CancellationToken cancellationToken)
    {
        // GH-5587. Sent on this destination's own lane, in the background, so a destination that is slow to accept
        // sends holds up neither the agents queue this command runs on nor any other destination's recovery. A
        // destination whose lane is still busy with an earlier pass is skipped, and nothing more is claimed for it
        // until it has taken what it already has.
        var lanes = DestinationRecovery.LanesFor(runtime);
        if (lanes == null)
        {
            await recoverAsync(runtime.Options.Durability, null, cancellationToken);
            return AgentCommands.Empty;
        }

        var token = runtime.Options.Durability.Cancellation;
        if (!lanes.TryStart(RecoveryDirection.Outgoing, _sendingAgent.Destination,
                () => recoverAsync(runtime.Options.Durability, lanes, token)))
        {
            _logger.LogDebug(
                "Skipping outbox recovery for {Destination} on this pass, because it is still sending the messages recovered for it earlier",
                _sendingAgent.Destination);
        }

        return AgentCommands.Empty;
    }

    /// <summary>
    ///     Keeps taking pages while each one comes back full. One page per pass held the messages that an interruption
    ///     left in the outbox to about 20 a second for each destination at the default settings. Stops after the polling
    ///     time too, so that the rest can go to another node.
    /// </summary>
    private async Task recoverAsync(DurabilitySettings settings, RecoveryLanes? lanes, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        for (var page = 0; page < MaximumPages; page++)
        {
            var taken = await DestinationRecovery.RecoverOutgoingAsync(_store, _sendingAgent,
                settings.AssignedNodeNumber, _logger, lanes, token).ConfigureAwait(false);

            if (taken < settings.RecoveryBatchSize) return;
            if (Stopwatch.GetElapsedTime(started) >= settings.ScheduledJobPollingTime) return;
        }
    }
}
