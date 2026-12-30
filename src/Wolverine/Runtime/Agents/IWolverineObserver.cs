using JasperFx.Events;
using JasperFx.Events.Daemon;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Logging;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime.Metrics;
using Wolverine.Runtime.Routing;
using Wolverine.Transports;

namespace Wolverine.Runtime.Agents;

public interface IWolverineObserver
{
    Task AssumedLeadership();

    /// <summary>
    /// The node was leader, detected that its underlying advisory lock had
    /// been released server-side, and has stepped down. Default no-op so
    /// existing custom <see cref="IWolverineObserver"/> implementations are
    /// unaffected. See GH-2602.
    /// </summary>
    Task LostLeadership() => Task.CompletedTask;

    Task NodeStarted();
    Task NodeStopped();
    Task AgentStarted(Uri agentUri);
    Task AgentStopped(Uri agentUri);

    /// <summary>
    /// A locally-owned agent stopped running because of a failure it reported, not because it was asked
    /// to stop. The case this exists for is an event-subscription shard the daemon paused on an
    /// <c>ApplyEventException</c> under a non-skipping error policy: the anti-thrash guards already keep
    /// it from being restarted in a loop, but nothing surfaced it, so the projection's progress simply
    /// flatlined and the only trace was a log line on one node.
    ///
    /// <para>Fires once per transition into the failed state — not on every health-check tick — and again
    /// if the agent recovers and fails anew. <paramref name="failure" /> is the classified reason
    /// (category, the failing event, the root exception type) when the agent can report one, and null
    /// when all that is known is that it stopped. Default no-op so existing observers are unaffected.
    /// See GH-3637 / GH-3638.</para>
    /// </summary>
    Task AgentPaused(Uri agentUri, ShardFailure? failure) => Task.CompletedTask;

    /// <summary>
    /// A locally-owned agent was released from this node after exhausting its node-local auto-restart
    /// budget on a stall that never advanced, so the leader can place it on a healthy peer that
    /// advertises the same capability. <paramref name="failure" /> is the last classified failure the
    /// agent reported, when it reported one. Default no-op so existing observers are unaffected.
    /// See GH-3888.
    /// </summary>
    Task AgentReleased(Uri agentUri, ShardFailure? failure) => Task.CompletedTask;

    /// <summary>
    /// An agent could not be started here for a reason no retry can change — the shard is not registered
    /// on this store, or the daemon has it deliberately paused. <paramref name="reason" /> is the daemon's
    /// own classification (jasperfx#912), passed through rather than re-derived, so a consumer does not
    /// have to parse it back out of the exception text.
    ///
    /// <para>With <see cref="ShardStartFailureReason.RebuildIncomplete" />,
    /// <see cref="ShardStartFailureReason.DefinitionChanged" /> or
    /// <see cref="ShardStartFailureReason.ShardCountChanged" /> the agent isn't broken but waiting. In the first case a
    /// rebuild of its projection was interrupted or abandoned, and the store refuses the shard until the rebuild is
    /// resumed or the projection is rebuilt. In the second the projection changed without a new version, and the store
    /// refuses the shard until it is rebuilt or the changed definition is accepted. In the third its number of shards
    /// changed without a new version, and only a rebuild gets the shard running. The agent stays assigned to this
    /// node, and <see cref="AgentStarted" /> follows once the shard runs. The exception's message says what is wrong.
    /// Fires again when that message changes, for example because the unfinished rebuild was abandoned.</para>
    ///
    /// <para>Fires once per transition, like <see cref="AgentPaused" />, not on every reevaluation. Note
    /// there is no <c>ShardFailure</c> to go with it: the start never got far enough to produce one, which
    /// is exactly why the reason has to travel on its own. Default no-op so existing observers are
    /// unaffected. See GH-4676.</para>
    /// </summary>
    Task AgentStartFailed(Uri agentUri, ShardStartFailureReason reason, Exception exception) =>
        Task.CompletedTask;

    /// <summary>
    ///     GH-5601. This node's heartbeat found no live node in the cluster running the
    ///     <see cref="NodeWorkloads.Messaging" /> workload (<see cref="DurabilitySettings.Workloads" />): nothing
    ///     consumes the application's queues or runs its scheduled messages, and there is no leader, because only a
    ///     Messaging node leads. Fires once per transition on each node that sees it, where the matching warning is
    ///     logged, not on every heartbeat. Default no-op so existing observers are unaffected.
    /// </summary>
    Task NoLiveNodeRunsMessaging() => Task.CompletedTask;

    // Loop through and decide what you want here.
    Task AssignmentsChanged(AssignmentGrid grid, AgentCommands commands);
    
    // TODO -- more for listener stopped/started
    Task StaleNodes(IReadOnlyList<WolverineNode> staleNodes);
    Task RuntimeIsFullyStarted();
    void EndpointAdded(Endpoint endpoint);
    void MessageRouted(Type messageType, IMessageRouter router);

    Task BackPressureTriggered(Endpoint endpoint, IListeningAgent agent);
    Task BackPressureLifted(Endpoint endpoint);
    Task ListenerLatched(Endpoint endpoint);
    Task CircuitBreakerTripped(Endpoint endpoint, CircuitBreakerOptions options);

    /// <summary>
    /// Raised once per <see cref="CircuitBreakerTripped" /> when the listener the breaker paused is accepting
    /// messages again. Wolverine raises the two-argument overload, whose default forwards here, so an observer
    /// written against this member keeps working unchanged. See GH-5446.
    /// </summary>
    Task CircuitBreakerReset(Endpoint endpoint);

    /// <summary>
    /// Raised once per <see cref="CircuitBreakerTripped" /> when the listener the breaker paused is accepting
    /// messages again, saying how it got there: on its own once <see cref="CircuitBreakerOptions.PauseTime" />
    /// elapsed, or through an explicit start or restart while the breaker's pause was still pending. Not raised for
    /// a pause the breaker did not cause. The default forwards to <see cref="CircuitBreakerReset(Endpoint)" />.
    /// See GH-5446.
    /// </summary>
    Task CircuitBreakerReset(Endpoint endpoint, CircuitBreakerResetReason reason) => CircuitBreakerReset(endpoint);

    /// <summary>
    /// An error policy (<c>OnException&lt;T&gt;()...AndPauseProcessing(TimeSpan)</c>) or a rate limit is pausing
    /// the listener for <paramref name="endpoint" /> for <paramref name="pauseTime" />. <paramref name="exception" />
    /// is the failure that matched the error policy, and null for a rate limit pause. Raised as the pause begins, so
    /// always before the matching <see cref="ListenerResumed" />. Not raised for a circuit breaker's pause, which has
    /// <see cref="CircuitBreakerTripped" />, nor for a pause through the listener's own API. Also raised when an inline
    /// or native-ack listener pauses because the message store is down (GH-6932): then <paramref name="exception" /> is
    /// the store's failure and <paramref name="pauseTime" /> is <see cref="Timeout.InfiniteTimeSpan" />, because the
    /// pause lasts until the store answers. Default no-op so existing observers are unaffected. See GH-5945.
    /// </summary>
    Task ListenerPaused(Endpoint endpoint, TimeSpan pauseTime, Exception? exception) => Task.CompletedTask;

    /// <summary>
    /// The listener a <see cref="ListenerPaused" /> paused is accepting messages again, either on its own once the
    /// pause time elapsed or through an explicit start or restart before then. Raised once per pause still pending
    /// when the listener resumes, and not at all when another pause (an operator's, or a circuit breaker's)
    /// replaced it first. Default no-op so existing observers are unaffected. See GH-5945.
    /// </summary>
    Task ListenerResumed(Endpoint endpoint) => Task.CompletedTask;

    void PersistedCounts(Uri storeUri, PersistedCounts counts);
    void MessageHandlingMetricsExported(MessageHandlingMetrics metrics);

    /// <summary>
    /// Called when a new message causation pair is discovered at runtime.
    /// Latched: only fires once per unique (incomingType, outgoingType) pair.
    /// </summary>
    void MessageCausedBy(string incomingMessageType, string outgoingMessageType, string handlerType, string? endpointUri)
    {
        // Default no-op implementation
    }

    /// <summary>
    /// Called when events are appended to an event store during a message/endpoint execution
    /// enrolled in a Wolverine outbox. The store-specific integration (Wolverine.Marten /
    /// Wolverine.Polecat) reads the pending/committed events and reports them here so a custom
    /// observer (e.g. CritterWatch) can attribute each appended event to the executing handler /
    /// endpoint — a relationship that <see cref="MessageCausedBy"/> can't see, because appended
    /// events go to the event store, never to the message outbox. Only fired when
    /// <c>WolverineOptions.Tracking.EnableEventAppendTracking</c> is enabled. Default no-op so
    /// existing observers are unaffected.
    /// </summary>
    void EventsAppended(IReadOnlyList<IEvent> events)
    {
        // Default no-op implementation
    }

    /// <summary>
    /// Called once per database *server* per metrics sweep with the connections currently open on
    /// it and the budget they're measured against. A sibling of <see cref="PersistedCounts"/> rather
    /// than a member of it, because connections are a server-scoped resource while the envelope
    /// counts are database-scoped — in a sharded deployment many databases report against one
    /// budget. Only fired when the budget machinery is active (see
    /// <c>DurabilitySettings.ConnectionBudgets</c>). Default no-op so existing observers are
    /// unaffected. See #3397.
    /// </summary>
    void ConnectionBudget(ConnectionBudgetSnapshot snapshot)
    {
        // Default no-op implementation
    }

    /// <summary>
    /// GH-6426. The open saga instances counted against one message database by the durability metrics sweep, a
    /// sibling of <see cref="PersistedCounts"/> for the same <paramref name="storeUri"/>. The node that owns the
    /// database's durability agent counts, so a cluster reports each database once. The main database carries the
    /// default tenant's counts (<see cref="SagaCount.TenantId"/> null) for every saga storage, and under
    /// database-per-tenant message storage each tenant database carries the counts of the tenants kept in it. One entry
    /// per saga type and tenant that could be counted, zeros included; a saga type its storage cannot count is left
    /// out. Raised at most once per <c>DurabilitySettings.SagaCountPeriod</c> per database, and only while
    /// <c>DurabilitySettings.SagaCountsEnabled</c> and <c>DurabilityMetricsEnabled</c> are true. Default no-op so
    /// existing observers are unaffected.
    /// </summary>
    void SagaCounts(Uri storeUri, IReadOnlyList<SagaCount> counts)
    {
        // Default no-op implementation
    }
}

internal class PersistenceWolverineObserver : IWolverineObserver
{
    private readonly IWolverineRuntime _runtime;

    public PersistenceWolverineObserver(IWolverineRuntime runtime)
    {
        _runtime = runtime;
    }

    public Task BackPressureTriggered(Endpoint endpoint, IListeningAgent agent)
    {
        return Task.CompletedTask;
    }

    public Task BackPressureLifted(Endpoint endpoint)
    {
        return Task.CompletedTask;
    }

    public async Task ListenerLatched(Endpoint endpoint)
    {
        try
        {
            await _runtime.Storage.Nodes.LogRecordsAsync(NodeRecord.For(_runtime.Options,
                NodeRecordType.ListenerLatched, endpoint.Uri));
        }
        catch (NotSupportedException)
        {
            // NullMessageStore does not support node persistence
        }
    }

    public void PersistedCounts(Uri storeUri, PersistedCounts counts)
    {
        // Nothing
    }

    public void MessageHandlingMetricsExported(MessageHandlingMetrics metrics)
    {
        // Nothing
    }

    public async Task AssumedLeadership()
    {
        await _runtime.Storage.Nodes.LogRecordsAsync(NodeRecord.For(_runtime.Options,
            NodeRecordType.LeadershipAssumed, NodeAgentController.LeaderUri));
    }

    public async Task LostLeadership()
    {
        try
        {
            await _runtime.Storage.Nodes.LogRecordsAsync(NodeRecord.For(_runtime.Options,
                NodeRecordType.LeadershipLost, NodeAgentController.LeaderUri));
        }
        catch (NotSupportedException)
        {
            // NullMessageStore does not support node persistence; nothing to log.
        }
    }

    public async Task NodeStarted()
    {
        try
        {
            await _runtime.Storage.Nodes.LogRecordsAsync(NodeRecord.For(_runtime.Options, NodeRecordType.NodeStarted));
        }
        catch (NotSupportedException)
        {
            // NullMessageStore does not support node persistence; a storeless Solo node still
            // fires this bookend (via SoloHeartbeatService) but has nowhere to log it. See #3188.
        }
    }

    public async Task NodeStopped()
    {
        try
        {
            await _runtime.Storage.Nodes.LogRecordsAsync(NodeRecord.For(_runtime.Options, NodeRecordType.NodeStopped));
        }
        catch (NotSupportedException)
        {
            // NullMessageStore does not support node persistence; nothing to log.
        }
    }

    public async Task AgentStarted(Uri agentUri)
    {
        await _runtime.Storage.Nodes.LogRecordsAsync(NodeRecord.For(_runtime.Options, NodeRecordType.AgentStarted,
            agentUri));
    }

    public async Task AgentStopped(Uri agentUri)
    {
        await _runtime.Storage.Nodes.LogRecordsAsync(NodeRecord.For(_runtime.Options, NodeRecordType.AgentStopped,
            agentUri));
    }

    public async Task AgentPaused(Uri agentUri, ShardFailure? failure)
    {
        var record = NodeRecord.For(_runtime.Options, NodeRecordType.AgentPaused, agentUri);

        // NodeRecord.For seeds Description with the agent URI, which the record already carries in
        // AgentUri; the reason is the whole point of this record, so it takes the slot when we have one.
        // Deliberately ShardFailure.ToString() (category + failing event + message) rather than Detail:
        // the full exception text with stack traces belongs in the log line the caller writes, not in a
        // node-record column every store has to hold. NodeRecord.TruncateDescription clamps it to the
        // width every bounded description column declares -- an exception message long enough to overflow
        // it must not turn this diagnostic record into a failed insert.
        if (failure != null)
        {
            record.Description = NodeRecord.TruncateDescription(failure.ToString());
        }

        try
        {
            await _runtime.Storage.Nodes.LogRecordsAsync(record);
        }
        catch (NotSupportedException)
        {
            // NullMessageStore does not support node persistence; a storeless Solo node can still run
            // event-subscription agents, and losing the record must not break the health-check sweep.
        }
    }

    public async Task AgentStartFailed(Uri agentUri, ShardStartFailureReason reason, Exception exception)
    {
        var record = NodeRecord.For(_runtime.Options, NodeRecordType.AgentStartFailed, agentUri);

        // Same shape and reasoning as AgentPaused above, except the reason is a bare enum value rather
        // than a ShardFailure -- a start that never produced an agent has no failure object to describe.
        // The exception's own message rides along because for a Faulted-adjacent cause it is the only
        // thing that names WHAT was misconfigured; the stack trace stays in the log line.
        record.Description = NodeRecord.TruncateDescription($"{reason}: {exception.Message}");

        try
        {
            await _runtime.Storage.Nodes.LogRecordsAsync(record);
        }
        catch (NotSupportedException)
        {
            // NullMessageStore does not support node persistence; losing the diagnostic record must not
            // break the start path that reported it.
        }
    }

    public async Task AgentReleased(Uri agentUri, ShardFailure? failure)
    {
        var record = NodeRecord.For(_runtime.Options, NodeRecordType.AgentReleased, agentUri);

        // Same shape and same reasoning as AgentPaused above: the classified reason takes the
        // Description slot when there is one, clamped to the description column width.
        if (failure != null)
        {
            record.Description = NodeRecord.TruncateDescription(failure.ToString());
        }

        try
        {
            await _runtime.Storage.Nodes.LogRecordsAsync(record);
        }
        catch (NotSupportedException)
        {
            // NullMessageStore does not support node persistence; losing the diagnostic record must not
            // break the release sweep.
        }
    }

    public async Task StaleNodes(IReadOnlyList<WolverineNode> staleNodes)
    {
        var records = staleNodes.Select(x => new NodeRecord
        {
            NodeNumber = x.AssignedNodeNumber,
            RecordType = NodeRecordType.DormantNodeEjected,
            Description = "Health check on Node " + _runtime.Options.Durability.AssignedNodeNumber
        }).ToArray();

        await _runtime.Storage.Nodes.LogRecordsAsync(records);
    }

    public Task RuntimeIsFullyStarted()
    {
        return Task.CompletedTask;
    }

    public void EndpointAdded(Endpoint endpoint)
    {
        // Nothing, this is a hook for CritterWatch
    }

    public void MessageRouted(Type messageType, IMessageRouter router)
    {
        // Nothing, this is a hook for CritterWatch
    }

    public async Task AssignmentsChanged(AssignmentGrid grid, AgentCommands commands)
    {
        if (!commands.Any()) return;

        var records = commands.Select(x => new NodeRecord
        {
            NodeNumber = _runtime.Options.Durability.AssignedNodeNumber,
            RecordType = NodeRecordType.AssignmentChanged,
            Description = x.ToString()!
        }).ToArray();

        await _runtime.Storage.Nodes.LogRecordsAsync(records);
    }

    public Task CircuitBreakerTripped(Endpoint endpoint, CircuitBreakerOptions options)
    {
        return Task.CompletedTask;
    }

    public Task CircuitBreakerReset(Endpoint endpoint)
    {
        return Task.CompletedTask;
    }
}