using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine.Persistence;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace Wolverine.ComplianceTests;

/// <summary>
/// GH-6433 / GH-6434. A scheduled job poll that a test runs by hand, kept apart from the host's own.
/// <para>
/// Every compliance host polls the same incoming table for due scheduled messages every
/// <see cref="DurabilitySettings.ScheduledJobPollingTime" />, from the node-wide scheduled job agent and from its
/// durability agent. Under load that poll lands inside a test's direct
/// <see cref="IMessageDatabase.PollForScheduledMessagesAsync" /> call in one of two ways. It promotes the test's rows
/// into the host's own runtime first, so the test's spy runtime never sees them (and the host may already have run
/// them). Or it holds the scheduled job lock when one of the test's batches asks for it, and a batch that cannot take
/// the lock ends the drain, as it should when another node is draining. Either is how two nodes share the work, and
/// nothing is lost, but the test then measures two pollers instead of one.
/// </para>
/// <para>
/// So a test stops the host's polling first (<see cref="StopTheHostsScheduledJobPollingAsync" />), and polls with a
/// clock of its own that reads <see cref="ClockAhead" /> ahead of the real one: a row scheduled relative to
/// <see cref="Now" /> is due to this poll and two hours away for any poll the stop did not reach.
/// </para>
/// </summary>
public sealed class TestScheduledPoll
{
    public static readonly TimeSpan ClockAhead = 2.Hours();

    private readonly ShiftableClock _clock = new();

    public TestScheduledPoll()
    {
        _clock.Advance(ClockAhead);
    }

    /// <summary>
    /// Stops every scheduled job poll the host runs against its stores: the node-wide scheduled job agent started at
    /// boot, and the durability agents running on this node. Each stop waits for a poll already in flight. A
    /// durability agent the leader assigns again afterwards starts its scheduled job timer an hour out
    /// </summary>
    public static async Task StopTheHostsScheduledJobPollingAsync(IHost host)
    {
        var runtime = (WolverineRuntime)host.GetRuntime();
        runtime.DurabilitySettings.ScheduledJobFirstExecution = 1.Hours();

        if (runtime.DurableScheduledJobs != null)
        {
            await runtime.DurableScheduledJobs.StopAsync(CancellationToken.None);
        }

        foreach (var agentUri in runtime.Agents.AllRunningAgentUris()
                     .Where(x => x.Scheme == PersistenceConstants.AgentScheme))
        {
            await runtime.Agents.StopLocallyAsync(agentUri);
        }
    }

    /// <summary>
    /// "Now" as this poll reads it. Schedule a row relative to this, not to <see cref="DateTimeOffset.UtcNow" />,
    /// for it to be due to this poll and to nothing else
    /// </summary>
    public DateTimeOffset Now() => _clock.GetUtcNow();

    /// <summary>
    /// The settings to pass to <see cref="IMessageDatabase.PollForScheduledMessagesAsync" />: the host's node number
    /// and this poll's clock. A copy, so nothing the host's own agent reads changes. The time budget is the drain
    /// loop's own stop and not what these tests measure, so it is generous enough that a slow machine cannot end the
    /// loop before the batch limit or a short batch does
    /// </summary>
    public DurabilitySettings SettingsFor(DurabilitySettings hostSettings, int? maxBatchesPerPoll = null)
    {
        return new DurabilitySettings
        {
            AssignedNodeNumber = hostSettings.AssignedNodeNumber,
            Clock = _clock,
            ScheduledJobMaxBatchesPerPoll = maxBatchesPerPoll ?? hostSettings.ScheduledJobMaxBatchesPerPoll,
            ScheduledJobPollingTime = 1.Minutes()
        };
    }
}
