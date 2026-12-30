using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport;
using Wolverine.RDBMS;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace ActorTests;

/// <summary>
///     GH-7113. An actor slot on database queues reads its queue every 250 milliseconds by default, and an interval the
///     application sets wins, wherever in its configuration it sets it. The interval of each database's listener is in the
///     transport suites, actor_slot_polling_7113.cs
/// </summary>
public class the_polling_interval_of_actor_slots_7113
{
    private const string Schema = "slot_polling_7113";

    private static async Task<PostgresqlQueueListener> theSlotsListenerAsync(Action<WolverineOptions>? beforeActors = null,
        Action<WolverineOptions>? afterActors = null, Action<PartitionedMessageTopologyWithDatabaseQueues>? onTheSlots = null)
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobPollingTime = 7.Seconds();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema)
                    .EnableMessageTransport(x => x.TransportSchemaName($"{Schema}_queues").AutoProvision());

                opts.Discovery.DisableConventionalDiscovery().IncludeType<PolledActor>();
                opts.AddSagaType<PolledActor>();

                beforeActors?.Invoke(opts);
                opts.UseActors(actors => actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("polled", 1, onTheSlots)));
                afterActors?.Invoke(opts);
            }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = host.GetRuntime();
        var slot = runtime.Options.Transports.GetOrCreate<PostgresqlTransport>().Queues["polled1"];
        var listener = ((ListeningAgent)runtime.Endpoints.FindListeningAgent(slot.Uri)!).Listener
            .ShouldBeOfType<PostgresqlQueueListener>();

        await host.StopAsync(TestContext.Current.CancellationToken);
        return listener;
    }

    [Fact]
    public async Task a_slots_queue_is_read_every_250_milliseconds_by_default()
    {
        var listener = await theSlotsListenerAsync();

        listener.PollingInterval.ShouldBe(250.Milliseconds());
        listener.ScheduledPollingInterval.ShouldBe(7.Seconds());
        listener.LockRetryInterval.ShouldBe(7.Seconds());
    }

    [Fact]
    public async Task an_interval_set_before_use_actors_wins()
    {
        var listener = await theSlotsListenerAsync(
            beforeActors: opts => opts.ListenToPostgresqlQueue("polled1").PollingInterval(2.Seconds()));

        listener.PollingInterval.ShouldBe(2.Seconds());
    }

    [Fact]
    public async Task an_interval_set_after_use_actors_wins()
    {
        var listener = await theSlotsListenerAsync(
            afterActors: opts => opts.ListenToPostgresqlQueue("polled1").PollingInterval(2.Seconds()));

        listener.PollingInterval.ShouldBe(2.Seconds());
    }

    [Fact]
    public async Task an_interval_set_on_the_slots_of_the_topology_wins()
    {
        var listener = await theSlotsListenerAsync(
            onTheSlots: slots => slots.ConfigureListening(x => x.PollingInterval(2.Seconds())));

        listener.PollingInterval.ShouldBe(2.Seconds());
    }
}

public record PollMe([property: SagaIdentity] Guid PolledId);

// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("polled")]
public class PolledActor : Actor
{
    public Guid Id { get; set; }

    public static PolledActor Start(PollMe command) => new() { Id = command.PolledId };
}
