using IntegrationTests;
using JasperFx.Core;
using Marten;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Marten;
using Wolverine.Runtime.Partitioning;
using Wolverine.Tracking;
using Xunit;
namespace Wolverine.RabbitMQ.Tests;

public class global_partitioned_sharded_processing
{
    private readonly ITestOutputHelper _output;

    public global_partitioned_sharded_processing(ITestOutputHelper output)
    {
        _output = output;
    }

    private async Task pumpOutMessages(IMessageContext bus)
    {
        var tasks = new Task[5];
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                for (int j = 0; j < 5; j++)
                {
                    var id = Guid.NewGuid();

                    await bus.PublishAsync(new LogA(id));
                    await bus.PublishAsync(new LogB(id));
                    await bus.PublishAsync(new LogC(id));
                    await bus.PublishAsync(new LogD(id));
                    await bus.PublishAsync(new LogD(id));
                    await bus.PublishAsync(new LogC(id));
                    await bus.PublishAsync(new LogB(id));
                    await bus.PublishAsync(new LogA(id));
                }
            });
        }

        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task hammer_it_with_lots_of_messages_global_partitioned()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(LetterMessageHandler));

                opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "gletters_rabbit";
                    m.DisableNpgsqlLogging = true;
                }).IntegrateWithWolverine();

                opts.MessagePartitioning.ByMessage<ILetterMessage>(x => x.Id.ToString());

                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.UseShardedRabbitQueues("gletters", 4);
                    topology.MessagesImplementing<ILetterMessage>();
                });
            }).StartAsync(cancellationToken: TestContext.Current.CancellationToken);

        var tracked = await host
            .TrackActivity()
            .IncludeExternalTransports()
            .Timeout(120.Seconds())
            .ExecuteAndWaitAsync(pumpOutMessages);

        var envelopes = tracked.Executed.Envelopes().ToArray();

        var counts = envelopes.GroupBy(x => x.Destination);
        foreach (var count in counts)
        {
            _output.WriteLine(count.Key?.ToString() + " had " + count.Count());
        }

        // In single-node mode, every slot runs on this node. Global partitioning routes directly to the companion local
        // queues once a slot has caught up; right after the slot starts its messages make a round trip through the slot's
        // own queue first (GH-7122)
        for (var slot = 1; slot <= 4; slot++)
        {
            var local = new Uri($"local://global-gletters{slot}/");
            var queue = new Uri($"rabbitmq://queue/gletters{slot}");
            envelopes.Any(x => x.Destination == local || x.Destination == queue).ShouldBeTrue($"slot {slot}");
        }
    }
}
