using ActorTests.Backends;
using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;
using Wolverine.Kafka;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace ActorTests.Specs.KafkaSlots;

/// <summary>
///     GH-6945 (8.4). Two nodes that both believe they own every slot of one actor topology on Kafka topics: each runs
///     alone (<see cref="DurabilityMode.Solo" />), so each starts a listener on every slot topic, in the same consumer
///     group. Each keeps its own message store; what they share is the broker's slot topics
/// </summary>
public class TwoReadersOfOneKafkaSlotHost : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();

    private readonly string _topology = RunScope.BrokerName("actors-specs-kafka-readers");

    public IHost One { get; private set; } = null!;
    public IHost Two { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        One = await startAsync("actor_specs_kafka_one");
        Two = await startAsync("actor_specs_kafka_two");
    }

    private async Task<IHost> startAsync(string schema)
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Device>();
                opts.AddSagaType<Device>();

                Backend.PersistMessages(opts, schema);

                // One consumer group for both nodes, as the nodes of one service share one by default
                opts.UseKafka("localhost:9092").AutoProvision()
                    .ConfigureConsumers(c => c.GroupId = _topology);

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedKafkaTopics(_topology, 2,
                        topics => topics.ConfigureListening(x => x.BeginAtEarliest())));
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

// GH-6945 (8.4). On Kafka the consumer group keeps a second reader off a slot topic with one partition: Kafka gives a
// partition to one member of the group at a time
// Run by CIActorsKafka, which starts Kafka, rather than CIActors, which does not
[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
[BobcatFeature("A Kafka slot read by two nodes")]
[BobcatRule("On Kafka the consumer group keeps a second node off a slot topic with one partition")]
public class a_kafka_slot_read_by_two_nodes(TwoReadersOfOneKafkaSlotHost app)
    : ActorVocabulary(app.One), IClassFixture<TwoReadersOfOneKafkaSlotHost>
{
    private Dictionary<Guid, int> _receivedByNode = new();

    [Given("two nodes in one consumer group, each listening to every slot topic of one actor topology on Kafka")]
    public void GivenTwoReaders()
    {
        foreach (var node in new[] { app.One, app.Two })
        {
            var slots = node.GetRuntime().ActorRuntime()!.AllSlots();
            SpecAssert.Fact(slots.All(x => x.IsOwned), "every slot is owned by this node");
        }
    }

    [When("{count} devices are registered through the first slot's topic")]
    public async Task WhenRegisteredThroughOneSlotTopic(int count)
    {
        var slotTopic = app.One.GetRuntime().ActorRuntime()!.AllSlots().First().External.Uri;

        var session = await app.One.TrackActivity().AlsoTrack(app.Two).Timeout(120.Seconds())
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async context =>
            {
                for (var i = 0; i < count; i++)
                {
                    await context.EndpointFor(slotTopic).SendAsync(new RegisterDevice(Guid.NewGuid()));
                }
            }));

        _receivedByNode = session.MessageSucceeded.RecordsInOrder()
            .Where(x => x.Envelope?.Message is RegisterDevice)
            .GroupBy(x => x.UniqueNodeId)
            .ToDictionary(x => x.Key, x => x.Count());
    }

    [Then("one node handled all {count} registrations, and the other none")]
    public void ThenOneNodeReceivedAll(int count)
    {
        var one = _receivedByNode.GetValueOrDefault(app.One.GetRuntime().Options.UniqueNodeId);
        var two = _receivedByNode.GetValueOrDefault(app.Two.GetRuntime().Options.UniqueNodeId);

        SpecAssert.Check("handled in all", one + two, count);
        SpecAssert.Fact(one == 0 || two == 0, $"only one node handled them. The first handled {one}, the second {two}");
    }

    [BobcatSpec]
    public async Task only_one_node_in_the_group_reads_a_kafka_slot()
    {
        GivenTwoReaders();

        await WhenRegisteredThroughOneSlotTopic(100);

        ThenOneNodeReceivedAll(100);
    }
}
