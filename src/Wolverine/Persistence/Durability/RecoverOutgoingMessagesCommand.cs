using Microsoft.Extensions.Logging;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Transports.Sending;

namespace Wolverine.Persistence.Durability;

public class RecoverOutgoingMessagesCommand : IAgentCommand
{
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
        var settings = runtime.Options.Durability;

        // GH-5587. Sent on this destination's own lane, in the background, so a destination that is slow to accept
        // sends holds up neither the agents queue this command runs on nor any other destination's recovery. A
        // destination whose lane is still busy with an earlier pass gets no second lane, and nothing more is claimed
        // for it until it has taken what it already has; the busy lane goes on with this pass when it finishes. GH-6779: a pass drains the destination page after page while the
        // sending agent has room, rather than sending one page per poll.
        var lanes = DestinationRecovery.LanesFor(runtime);
        if (lanes == null)
        {
            await DestinationRecovery.DrainOutgoingAsync(_store, _sendingAgent, settings, _logger, null,
                cancellationToken, runtime);
            return AgentCommands.Empty;
        }

        var token = settings.Cancellation;
        if (!lanes.TryStart(RecoveryDirection.Outgoing, _sendingAgent.Destination,
                () => DestinationRecovery.DrainOutgoingAsync(_store, _sendingAgent, settings, _logger, lanes, token,
                    runtime)))
        {
            _logger.LogDebug(
                "Outbox recovery for {Destination} is still running from an earlier pass, which goes on with this one when it finishes",
                _sendingAgent.Destination);
        }

        return AgentCommands.Empty;
    }
}
