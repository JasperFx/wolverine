using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport;
using Wolverine.RabbitMQ;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
/// GH-6499, end to end on two real transports from the test docker: sharded RabbitMQ queues that only listen, and
/// sharded PostgreSQL queues that this application publishes and re-routes to. It stands in for a CritterWatch console
/// whose monitored services send straight to their own transport's slots.
/// Lives in this suite rather than PostgresqlTests because it needs a RabbitMQ broker, which the CIPostgresql
/// lane does not start; CIRabbitMQ starts RabbitMQ and PostgreSQL both.
/// </summary>
public class listen_only_slot_sets_on_two_transports_6499 : IAsyncLifetime
{
    private const int SlotCount = 3;

    private IHost _host = null!;
    private GlobalPartitionedMessageTopology _topology = null!;

    public async ValueTask InitializeAsync()
    {
        ListenOnly6499Handler.Received.Clear();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, "listen_only_6499",
                        transportSchema: "listen_only_6499_queues")
                    .AutoProvision()
                    .AutoPurgeOnStartup();

                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();

                // An ordinary listener outside the topology, whose arrivals are re-routed to their slot
                opts.ListenToRabbitQueue("listen-only-6499-inbox");

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ListenOnly6499Handler));

                opts.MessagePartitioning.ByMessage<ListenOnly6499Message>(x => x.Id.ToString());

                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.Message<ListenOnly6499Message>();

                    // Listen on both transports' slots, publish and re-route only to the last one
                    topology.AllowListenOnlySlots();
                    topology.UseShardedRabbitQueues("listen-only-6499-rabbit", SlotCount);
                    topology.UseShardedPostgresqlQueues("listen_only_6499_pg", SlotCount);
                });
            }).StartAsync();

        _topology = _host.GetRuntime().Options.MessagePartitioning.GlobalPartitionedTopologies.Single();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Endpoint[] rabbitSlots() => _topology.ListenOnlyTopologies.Single().Slots.ToArray();
    private Endpoint[] postgresSlots() => _topology.ExternalTopology!.Slots.ToArray();

    private Uri inboxUri() => _host.GetRuntime().Options.Transports.AllEndpoints()
        .Single(x => x.EndpointName == "listen-only-6499-inbox").Uri;

    [Fact]
    public void both_slot_sets_listen_exclusively_and_bridge_into_the_same_companion_queues()
    {
        rabbitSlots().ShouldAllBe(x => x.Uri.Scheme == "rabbitmq");
        postgresSlots().ShouldAllBe(x => x is PostgresqlQueue);

        var companions = _topology.LocalTopology!.Slots;
        for (var i = 0; i < SlotCount; i++)
        {
            foreach (var slot in new[] { rabbitSlots()[i], postgresSlots()[i] })
            {
                slot.IsListener.ShouldBeTrue();
                slot.ListenerScope.ShouldBe(ListenerScope.Exclusive);
                slot.GlobalPartitionLocalQueueUri.ShouldBe(companions[i].Uri);

                _host.GetRuntime().Endpoints.FindListeningAgent(slot.Uri)!.Status
                    .ShouldBe(ListeningStatus.Accepting);
            }
        }
    }

    // A re-route settles its source delivery without executing it, so a tracked session would wait on the source
    // forever. Wait on the handler instead
    private static async Task waitForHandled(IEnumerable<ListenOnly6499Message> messages)
    {
        var ids = messages.Select(x => x.Id).ToHashSet();
        var deadline = DateTimeOffset.UtcNow.Add(60.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (ids.IsSubsetOf(ListenOnly6499Handler.Received.Select(x => x.Message.Id))) return;
            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        }

        var missing = ids.Except(ListenOnly6499Handler.Received.Select(x => x.Message.Id)).Count();
        throw new TimeoutException($"{missing} of {ids.Count} messages were not handled within 60 seconds");
    }

    [Fact]
    public async Task a_message_arriving_on_a_listen_only_slot_is_handled_through_its_companion_queue()
    {
        // What a monitored service on RabbitMQ does: send straight to one of its own transport's slots
        var sent = Enumerable.Range(0, SlotCount).Select(i => new ListenOnly6499Message(Guid.NewGuid(), i)).ToArray();

        var bus = _host.MessageBus();
        foreach (var message in sent)
        {
            await bus.EndpointFor(rabbitSlots()[message.SentToSlot].Uri).SendAsync(message);
        }

        await waitForHandled(sent);

        foreach (var (message, destination) in ListenOnly6499Handler.Received.Where(x => sent.Contains(x.Message)))
        {
            // Received on the RabbitMQ slot it was sent to, then run by the bridge in that slot's companion queue
            destination.ShouldBe(rabbitSlots()[message.SentToSlot].Uri);
        }
    }

    [Fact]
    public async Task publishing_and_re_routing_never_go_to_the_listen_only_slots()
    {
        var published = Enumerable.Range(0, 12).Select(_ => new ListenOnly6499Message(Guid.NewGuid(), -1)).ToArray();
        var reRouted = Enumerable.Range(0, 12).Select(_ => new ListenOnly6499Message(Guid.NewGuid(), -1)).ToArray();

        var bus = _host.MessageBus();
        foreach (var message in published)
        {
            await bus.PublishAsync(message);
        }

        foreach (var message in reRouted)
        {
            // Arrives on an ordinary listener outside the topology, so the interceptor re-routes it
            await bus.EndpointFor(inboxUri()).SendAsync(message);
        }

        await waitForHandled(published.Concat(reRouted));

        // Each message runs at the address it was delivered to: the publish target's slot, or, because this node
        // owns that slot, its companion queue. Never a RabbitMQ slot
        var expected = published.Concat(reRouted).Select(x => x.Id).ToHashSet();
        var listenOnly = rabbitSlots().Select(x => x.Uri).ToHashSet();
        foreach (var (message, destination) in ListenOnly6499Handler.Received.Where(x => expected.Contains(x.Message.Id)))
        {
            listenOnly.ShouldNotContain(destination!);
            destination!.Scheme.ShouldBeOneOf("local", "postgresql");
        }
    }
}

public record ListenOnly6499Message(Guid Id, int SentToSlot);

public static class ListenOnly6499Handler
{
    public static readonly ConcurrentBag<(ListenOnly6499Message Message, Uri? Destination)> Received = new();

    public static void Handle(ListenOnly6499Message message, Envelope envelope)
    {
        Received.Add((message, envelope.Destination));
    }
}
