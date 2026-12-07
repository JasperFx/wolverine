using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Kafka.Internals;
using Wolverine.Tracking;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6126. The kafka-replay command replayed on a host it built but never started: no handler was compiled, so every
/// record found no handler and was still counted as replayed, and the transport never registered the LZ4, Zstd and
/// Snappy codecs. The command now starts the host with its external listeners disabled, and a replay on a host that
/// has not started throws instead of reporting a false success.
/// </summary>
public class kafka_replay_command_6126
{
    private static void configure(WolverineOptions opts, string topic, string liveGroup)
    {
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
    public async Task a_replay_on_a_host_that_has_not_started_is_refused()
    {
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts => configure(opts, "never-started", "never-started"))
            .Build();

        var e = await Should.ThrowAsync<InvalidOperationException>(() =>
            host.ReplayKafkaTopicAsync(new KafkaReplayRequest { Topic = "never-started" },
                TestContext.Current.CancellationToken));

        e.Message.ShouldContain("started host");
    }

    [Fact]
    public async Task the_command_runs_the_handlers_and_does_not_consume_from_the_live_listeners()
    {
        var topic = Guid.NewGuid().ToString();

        // Another node writes three records and handles them
        using (var writer = await WolverineHost.ForAsync(opts => configure(opts, topic, Guid.NewGuid().ToString())))
        {
            var writerSink = writer.Services.GetRequiredService<NodeSink>();
            for (var i = 0; i < 3; i++)
            {
                await writer.SendAsync(new HotTailMessage { Id = "m-" + i });
            }

            await waitForCountAsync(writerSink.Received, 3);
        }

        // What `kafka-replay` gets from BuildHost(): a built host that has not started. Its listener is in a group of
        // its own reading from the earliest offset, so had it run, it would have handled all three records again
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts => configure(opts, topic, Guid.NewGuid().ToString()))
            .Build();
        var sink = host.Services.GetRequiredService<NodeSink>();

        var result = await KafkaReplayCommand.ReplayAsync(host, new KafkaReplayRequest { Topic = topic }, null,
            TestContext.Current.CancellationToken);

        result.RecordsReplayed.ShouldBe(3);
        sink.Received.OrderBy(x => x).ShouldBe(["m-0", "m-1", "m-2"]);
    }

    private static async Task waitForCountAsync(System.Collections.Concurrent.ConcurrentBag<string> bag, int count)
    {
        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (bag.Count < count && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        bag.Count.ShouldBeGreaterThanOrEqualTo(count);
    }
}
