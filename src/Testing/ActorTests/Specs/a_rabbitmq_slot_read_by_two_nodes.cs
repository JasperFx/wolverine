using ActorTests.Backends;
using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.RabbitMQ;
using Wolverine.Tracking;

namespace ActorTests.Specs.RabbitMqSlots;

/// <summary>
///     GH-6945. Two nodes that both believe they own every slot of one actor topology on RabbitMQ queues: each runs
///     alone (<see cref="DurabilityMode.Solo" />), so each starts a listener on every slot queue. Each keeps its own
///     message store; what they share is the broker's slot queues
/// </summary>
public class TwoReadersOfOneRabbitMqSlotHost : IAsyncLifetime
{
    public static readonly string Topology = RunScope.BrokerName("actors-specs-two-readers");

    private static readonly PostgresqlActors Backend = new();

    public IHost One { get; private set; } = null!;
    public IHost Two { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        One = await startAsync("actor_specs_reader_one", purge: true);
        Two = await startAsync("actor_specs_reader_two", purge: false);
    }

    private static async Task<IHost> startAsync(string schema, bool purge)
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Device>();
                opts.AddSagaType<Device>();

                Backend.PersistMessages(opts, schema);

                var rabbit = opts.UseRabbitMq().AutoProvision();
                if (purge) rabbit.AutoPurgeOnStartup();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedRabbitQueues(Topology, 2));
                    actors.ReminderPollingTime = 1.Hours();
                });
            }).StartAsync();

        await host.ResetResourceState();
        return host;
    }

    public async ValueTask DisposeAsync()
    {
        await Two.StopAsync();
        Two.Dispose();
        await One.StopAsync();
        One.Dispose();
    }
}

// GH-6945. What keeps a second node from reading a slot on RabbitMQ, when two nodes both believe they own it? The
// leader's assignment, and nothing else: the slot queues are not declared with a single active consumer, so the broker
// hands a slot's messages to every node that listens to it
[BobcatFeature("A RabbitMQ slot read by two nodes")]
public class a_rabbitmq_slot_read_by_two_nodes(TwoReadersOfOneRabbitMqSlotHost app)
    : ActorVocabulary(app.One), IClassFixture<TwoReadersOfOneRabbitMqSlotHost>
{
    private Dictionary<Guid, int> _receivedByNode = new();

    [Given("two nodes, each listening to every slot queue of one actor topology on RabbitMQ")]
    public void GivenTwoReaders()
    {
        foreach (var node in new[] { app.One, app.Two })
        {
            var slots = node.GetRuntime().ActorRuntime()!.AllSlots();
            SpecAssert.Fact(slots.All(x => x.IsOwned), "every slot is owned by this node");
        }
    }

    [When("{count} devices are registered through the first slot's queue")]
    public async Task WhenRegisteredThroughOneSlotQueue(int count)
    {
        var slotQueue = app.One.GetRuntime().ActorRuntime()!.AllSlots().First().External.Uri;

        var session = await app.One.TrackActivity().AlsoTrack(app.Two).Timeout(60.Seconds())
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async context =>
            {
                for (var i = 0; i < count; i++)
                {
                    await context.EndpointFor(slotQueue).SendAsync(new RegisterDevice(Guid.NewGuid()));
                }
            }));

        _receivedByNode = session.MessageSucceeded.RecordsInOrder()
            .Where(x => x.Envelope?.Message is RegisterDevice)
            .GroupBy(x => x.UniqueNodeId)
            .ToDictionary(x => x.Key, x => x.Count());
    }

    [Then("both nodes handled some of the {count} registrations, {count} in all")]
    public void ThenBothNodesReceived(int count)
    {
        var one = _receivedByNode.GetValueOrDefault(app.One.GetRuntime().Options.UniqueNodeId);
        var two = _receivedByNode.GetValueOrDefault(app.Two.GetRuntime().Options.UniqueNodeId);

        SpecAssert.Check("handled in all", one + two, count);
        SpecAssert.Fact(one > 0, $"the first node handled some. It handled {one}");
        SpecAssert.Fact(two > 0, $"the second node handled some. It handled {two}");
    }

    [BobcatSpec(Rule = "On RabbitMQ only the leader's assignment keeps a second node off a slot: the broker lets both read it")]
    public async Task two_nodes_listening_to_one_rabbitmq_slot_both_receive_its_messages()
    {
        GivenTwoReaders();

        await WhenRegisteredThroughOneSlotQueue(100);

        ThenBothNodesReceived(100);
    }
}
