using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Kafka.Internals;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6226. Since GH-6126, kafka-replay starts the application's host with its external listeners disabled, next to the
/// running application. Under DurabilityMode.Solo that start cleared the node table and released the ownership of
/// every inbox and outbox row, and the stop released the rows of node 1, the running application's own number, so the
/// running application ran its in-flight messages again. The command's host now starts without Solo's node agents and
/// ownership releases, under a node number of its own.
/// </summary>
public class kafka_replay_command_on_a_solo_application_6226
{
    private const string Schema = "kafka_replay_solo_6226";

    private static void configure(WolverineOptions opts, string topic, string liveGroup)
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);

        opts.UseKafka(KafkaContainerFixture.ConnectionString).AutoProvision();
        opts.PublishAllMessages().ToKafkaTopic(topic).SendInline();
        opts.ListenToKafkaTopic(topic)
            .ProcessInline()
            .ConfigureConsumer(x =>
            {
                x.GroupId = liveGroup;
                x.AutoOffsetReset = Dekaf.Consumer.AutoOffsetReset.Earliest;
            });

        opts.Services.AddSingleton<NodeSink>();
        opts.Discovery.DisableConventionalDiscovery().IncludeType<HotTailHandler>();
    }

    [Fact]
    public async Task the_command_leaves_the_running_application_s_inbox_alone()
    {
        var topic = Guid.NewGuid().ToString();

        // The running application, in Solo mode, so node 1
        using var app = await WolverineHost.ForAsync(opts => configure(opts, topic, Guid.NewGuid().ToString()));
        var runtime = app.GetRuntime();
        await runtime.Storage.Admin.ClearAllAsync();
        runtime.Options.Durability.AssignedNodeNumber.ShouldBe(1);

        var appSink = app.Services.GetRequiredService<NodeSink>();
        for (var i = 0; i < 3; i++)
        {
            await app.SendAsync(new HotTailMessage { Id = "m-" + i });
        }

        await waitForCountAsync(appSink, 3);

        // A message the running application still holds in its inbox, as a handler that has not finished would
        var held = ObjectMother.Envelope();
        held.Destination = new Uri("kafka://topic/held-by-the-running-application");
        held.DeliverBy = null;
        held.OwnerId = 1;
        await runtime.Storage.Inbox.StoreIncomingAsync(held);

        // What kafka-replay runs, in another process of the same application
        using var command = Host.CreateDefaultBuilder()
            .UseWolverine(opts => configure(opts, topic, Guid.NewGuid().ToString()))
            .Build();
        var commandSink = command.Services.GetRequiredService<NodeSink>();

        var result = await KafkaReplayCommand.ReplayAsync(command, new KafkaReplayRequest { Topic = topic }, null,
            TestContext.Current.CancellationToken);

        // The replay itself still runs the handlers
        result.RecordsReplayed.ShouldBe(3);
        commandSink.Received.OrderBy(x => x).ShouldBe(["m-0", "m-1", "m-2"]);

        // The running application's row is still its own. Before GH-6226 the command's start released every row, and
        // its stop released node 1's rows again. Nothing listens at the row's destination, so the running application's
        // own recovery could not have taken it back either
        var incoming = await runtime.Storage.Admin.AllIncomingAsync();
        incoming.Single(x => x.Id == held.Id).OwnerId.ShouldBe(1);
    }

    [Fact]
    public async Task the_command_s_host_runs_under_a_node_number_of_its_own()
    {
        var topic = Guid.NewGuid().ToString();

        using var command = Host.CreateDefaultBuilder()
            .UseWolverine(opts => configure(opts, topic, Guid.NewGuid().ToString()))
            .Build();

        // AutoProvision creates the topic empty as the host starts, so the replay itself has nothing to do
        var replayed = await KafkaReplayCommand.ReplayAsync(command, new KafkaReplayRequest { Topic = topic }, null,
            TestContext.Current.CancellationToken);

        replayed.RecordsReplayed.ShouldBe(0);

        // Not node 1, which is the running Solo application's number, and so not the rows its stop releases
        var number = command.GetRuntime().Options.Durability.AssignedNodeNumber;
        number.ShouldNotBe(1);
        number.ShouldNotBe(0);
    }

    private static async Task waitForCountAsync(NodeSink sink, int count)
    {
        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (sink.Received.Count < count && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        sink.Received.Count.ShouldBeGreaterThanOrEqualTo(count);
    }
}
