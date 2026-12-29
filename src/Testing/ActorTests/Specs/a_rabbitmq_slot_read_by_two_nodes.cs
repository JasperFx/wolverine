using ActorTests.Backends;
using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
    private static readonly PostgresqlActors Backend = new();

    /// <summary>The base name of the slot queues</summary>
    protected virtual string Topology { get; } = RunScope.BrokerName("actors-specs-two-readers");

    /// <summary>
    ///     GH-6945, GH-7057. Whether the slot queues are declared with a single active consumer. Null leaves Wolverine's
    ///     default, which since 7.5 is a single active consumer for actor slot queues; false opts out of it
    /// </summary>
    protected virtual bool? SingleActiveConsumer => false;

    public IHost One { get; private set; } = null!;
    public IHost Two { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        // GH-7057. Declared afresh by this run: a queue an earlier run left keeps the arguments it was declared with
        await DeleteQueuesAsync(Topology, 2);

        One = await startAsync("actor_specs_reader_one", purge: true);
        Two = await startAsync("actor_specs_reader_two", purge: false);
    }

    internal static async Task DeleteQueuesAsync(string topology, int slots)
    {
        var factory = new RabbitMQ.Client.ConnectionFactory();
        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        for (var slot = 1; slot <= slots; slot++)
        {
            await channel.QueueDeleteAsync($"{topology}{slot}", ifUnused: false, ifEmpty: false);
        }
    }

    private async Task<IHost> startAsync(string schema, bool purge)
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
                    actors.GlobalPartitioned(t => t.UseShardedRabbitQueues(Topology, 2, queues =>
                    {
                        if (SingleActiveConsumer == true) queues.SingleActiveConsumer();
                        if (SingleActiveConsumer == false) queues.WithoutSingleActiveConsumer();
                    }));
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

/// <summary>
///     GH-6945, GH-7057. <see cref="TwoReadersOfOneRabbitMqSlotHost" />, with the slot queues left at Wolverine's default:
///     since 7.5, a single active consumer. Queues of their own, since RabbitMQ will not add the argument to a queue that
///     exists
/// </summary>
public class TwoReadersOfOneSingleActiveConsumerSlotHost : TwoReadersOfOneRabbitMqSlotHost
{
    protected override string Topology { get; } = RunScope.BrokerName("actors-specs-single-reader-default");

    protected override bool? SingleActiveConsumer => null;
}

// GH-6945. What keeps a second node from reading a slot on RabbitMQ, when two nodes both believe they own it? With the
// slot queues declared without a single active consumer (WithoutSingleActiveConsumer(), since 7.5 the opt-out), the
// leader's assignment and nothing else: the broker hands a slot's messages to every node that listens to it
[BobcatFeature("A RabbitMQ slot read by two nodes")]
[BobcatRule("With WithoutSingleActiveConsumer(), only the leader's assignment keeps a second node off a RabbitMQ slot: the broker lets both read it")]
public class a_rabbitmq_slot_read_by_two_nodes(TwoReadersOfOneRabbitMqSlotHost app)
    : ActorVocabulary(app.One), IClassFixture<TwoReadersOfOneRabbitMqSlotHost>
{
    private Dictionary<Guid, int> _receivedByNode = new();

    [Given("two nodes, each listening to every slot queue of one actor topology on RabbitMQ queues declared without a single active consumer")]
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

    [BobcatSpec]
    public async Task two_nodes_listening_to_one_rabbitmq_slot_both_receive_its_messages()
    {
        GivenTwoReaders();

        await WhenRegisteredThroughOneSlotQueue(100);

        ThenBothNodesReceived(100);
    }
}

// GH-6945 (8.2), GH-7057 (7.5). A single active consumer on the sharded queues has the broker keep a second reader off a
// slot. Since 7.5 it is the default for actor slot queues; SingleActiveConsumer() still says so explicitly
[BobcatFeature("A RabbitMQ slot with a single active consumer")]
[BobcatRule("By default an actor slot queue on RabbitMQ has a single active consumer, so the broker hands a slot's messages to only one of the nodes listening to it")]
public class a_rabbitmq_slot_with_a_single_active_consumer(TwoReadersOfOneSingleActiveConsumerSlotHost app)
    : ActorVocabulary(app.One), IClassFixture<TwoReadersOfOneSingleActiveConsumerSlotHost>
{
    private Dictionary<Guid, int> _receivedByNode = new();

    [Given("two nodes, each listening to every slot queue of one actor topology on RabbitMQ queues left at the default")]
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

    [Then("one node handled all {count} registrations, and the other none")]
    public void ThenOneNodeReceivedAll(int count)
    {
        var one = _receivedByNode.GetValueOrDefault(app.One.GetRuntime().Options.UniqueNodeId);
        var two = _receivedByNode.GetValueOrDefault(app.Two.GetRuntime().Options.UniqueNodeId);

        SpecAssert.Check("handled in all", one + two, count);
        SpecAssert.Fact(one == 0 || two == 0, $"only one node handled them. The first handled {one}, the second {two}");
    }

    [BobcatSpec]
    public async Task only_one_node_reads_a_rabbitmq_slot()
    {
        GivenTwoReaders();

        await WhenRegisteredThroughOneSlotQueue(100);

        ThenOneNodeReceivedAll(100);
    }
}

/// <summary>
///     GH-7057. One node whose actor slot queues already exist on the broker, declared without a single active consumer, as
///     an application that ran an earlier version left them. Queues of their own
/// </summary>
public class ExistingSlotQueuesWithoutSingleActiveConsumerHost : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();

    public string Topology { get; } = RunScope.BrokerName("actors-specs-existing-slots");

    internal CapturedLog Log { get; } = new();

    public IHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        // The queues as an earlier version declared them: durable, with Wolverine's dead letter exchange and nothing else
        var factory = new RabbitMQ.Client.ConnectionFactory();
        await using (var connection = await factory.CreateConnectionAsync())
        await using (var channel = await connection.CreateChannelAsync())
        {
            for (var slot = 1; slot <= 2; slot++)
            {
                await channel.QueueDeleteAsync($"{Topology}{slot}", ifUnused: false, ifEmpty: false);
                await channel.QueueDeclareAsync($"{Topology}{slot}", durable: true, exclusive: false, autoDelete: false,
                    arguments: new Dictionary<string, object?> { ["x-dead-letter-exchange"] = "wolverine-dead-letter-queue" });
            }
        }

        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(Log))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Device>();
                opts.AddSagaType<Device>();

                Backend.PersistMessages(opts, "actor_specs_existing_slots");
                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedRabbitQueues(Topology, 2));
                    actors.ReminderPollingTime = 1.Hours();
                });
            }).StartAsync();

        await Host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
    }
}

// GH-7057. RabbitMQ cannot add x-single-active-consumer to a queue that exists, so the new default must not stop an
// application whose slot queues an earlier version declared: the queue is used as it is, and the node says what to do
[BobcatFeature("A RabbitMQ slot with a single active consumer")]
[BobcatRule("A slot queue that already exists without a single active consumer is used as it is, with a warning that says how to migrate")]
public class an_existing_rabbitmq_slot_queue_without_a_single_active_consumer(ExistingSlotQueuesWithoutSingleActiveConsumerHost app)
    : ActorVocabulary(app.Host), IClassFixture<ExistingSlotQueuesWithoutSingleActiveConsumerHost>
{
    private readonly Guid theDevice = Guid.NewGuid();

    [BobcatSpec]
    public async Task an_existing_slot_queue_is_used_as_it_is_and_the_node_warns()
    {
        GivenTheSlotQueuesExistedWithoutASingleActiveConsumer();

        await WhenReceived(new RegisterDevice(theDevice));

        await ThenRegisteredAs(typeof(Device), theDevice, ActorStatus.Active);
        ThenAWarningNaming("x-single-active-consumer", "WithoutSingleActiveConsumer");
    }

    [Given("the slot queues already existed on the broker without a single active consumer when the node started")]
    public void GivenTheSlotQueuesExistedWithoutASingleActiveConsumer()
    {
        // Declared by the fixture before the node started
    }

    [Then("a warning naming {first} and {second} was logged")]
    public void ThenAWarningNaming(string first, string second) =>
        SpecAssert.Fact(app.Log.Has(LogLevel.Warning, first, second),
            $"a warning names {first} and {second}");
}
