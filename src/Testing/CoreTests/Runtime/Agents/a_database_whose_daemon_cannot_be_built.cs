using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.Runtime.Agents;
using Xunit;

namespace CoreTests.Runtime.Agents;

/// <summary>
///     Building the projection daemon of a database goes to that database, for its schema among other things. It ran inside
///     the one lock that every start and stop of the store needs, so a database that did not answer held up the agents of
///     all the others.
/// </summary>
public class a_database_whose_daemon_cannot_be_built
{
    private static readonly TimeSpan Patience = 10.Seconds();
    private static readonly string Shard = ShardName.Compose("orders").RelativeUrl;

    private readonly DatabaseId _silent = new("localhost", "silent");
    private readonly DatabaseId _healthy = new("localhost", "healthy");
    private readonly TaskCompletionSource<IProjectionDaemon> _building = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IEventStore _store = Substitute.For<IEventStore>();
    private readonly EventStoreAgents _agents;

    public a_database_whose_daemon_cannot_be_built()
    {
        var usage = new EventStoreUsage
        {
            Database = new DatabaseUsage
            {
                Databases =
                {
                    new DatabaseDescriptor { ServerName = "localhost", DatabaseName = "silent" },
                    new DatabaseDescriptor { ServerName = "localhost", DatabaseName = "healthy" }
                }
            },
            Subscriptions =
            {
                new SubscriptionDescriptor(SubscriptionType.SingleStreamProjection)
                {
                    Lifecycle = ProjectionLifecycle.Async,
                    ShardNames = [ShardName.Compose("orders")]
                }
            }
        };

        _store.Identity.Returns(new EventStoreIdentity("main", "marten"));
        _store.StubUsage(usage);
        var healthy = daemon();
        _store.BuildProjectionDaemonAsync(_healthy).Returns(_ => new ValueTask<IProjectionDaemon>(healthy));
        _store.BuildProjectionDaemonAsync(_silent).Returns(_ => new ValueTask<IProjectionDaemon>(_building.Task));

        _agents = new EventStoreAgents(_store, []);
    }

    private static IProjectionDaemon daemon()
    {
        var daemon = Substitute.For<IProjectionDaemon>();
        daemon.Tracker.Returns(new ShardStateTracker(NullLogger.Instance));
        return daemon;
    }

    private Task<EventSubscriptionAgent> buildAsync(DatabaseId database) =>
        _agents.BuildAgentAsync(new Uri($"event-subscriptions://marten/main/localhost.{database.Name}/{Shard}"), database, Shard);

    [Fact]
    public async Task does_not_hold_up_a_start_in_another_database()
    {
        var silent = buildAsync(_silent);

        var agent = await buildAsync(_healthy).WaitAsync(Patience, TestContext.Current.CancellationToken);
        await agent.StartAsync(CancellationToken.None).WaitAsync(Patience, TestContext.Current.CancellationToken);

        silent.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task does_not_hold_up_a_stop_in_another_database()
    {
        var agent = await buildAsync(_healthy);
        await agent.StartAsync(CancellationToken.None);

        var silent = buildAsync(_silent);

        await agent.StopAsync(CancellationToken.None).WaitAsync(Patience, TestContext.Current.CancellationToken);
        silent.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task builds_one_daemon_however_many_agents_wait_for_it()
    {
        var waiting = Enumerable.Range(0, 5).Select(_ => buildAsync(_silent)).ToArray();
        _building.SetResult(daemon());

        await Task.WhenAll(waiting).WaitAsync(Patience, TestContext.Current.CancellationToken);
        await buildAsync(_silent);

        await _store.Received(1).BuildProjectionDaemonAsync(_silent);
    }

    [Fact]
    public async Task is_tried_again_after_it_failed()
    {
        var failing = buildAsync(_silent);
        _building.SetException(new InvalidOperationException("no such database"));
#pragma warning disable VSTHRD003 // Started a few lines up
        await Should.ThrowAsync<InvalidOperationException>(() => failing);
#pragma warning restore VSTHRD003

        var built = daemon();
        _store.BuildProjectionDaemonAsync(_silent).Returns(new ValueTask<IProjectionDaemon>(built));
        await buildAsync(_silent);
    }
}
