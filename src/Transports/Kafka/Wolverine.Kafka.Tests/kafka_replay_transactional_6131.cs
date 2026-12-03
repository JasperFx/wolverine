using System.Text;
using Dekaf;
using Dekaf.Admin;
using Dekaf.Producer;
using Dekaf.Serialization;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Util;
using DekafClient = Dekaf.Kafka;

namespace Wolverine.Kafka.Tests;

// GH-6131. A replay finished a partition when it saw a record at end - 1. After a transactional write that offset
// holds the commit or abort marker, which no consumer is handed, so the replay polled until its token was
// cancelled, and the kafka-replay command, which passes none, never exited. Consumers read committed records by
// default, so these replays read with read_committed.
public class kafka_replay_transactional_6131
{
    [Fact]
    public async Task replay_ends_when_the_topic_ends_with_a_committed_transaction()
    {
        var topic = "replay-committed-" + Guid.NewGuid();
        await writeInOneTransactionAsync(topic, commit: true, "committed-0", "committed-1");

        var (result, sink, endedByItself) = await replayAsync(topic);

        endedByItself.ShouldBeTrue("The replay ran until its token was cancelled");
        result.RecordsReplayed.ShouldBe(2);
        sink.Received.ShouldBe(["committed-0", "committed-1"]);
    }

    [Fact]
    public async Task replay_ends_when_the_range_holds_only_aborted_records()
    {
        var topic = "replay-aborted-" + Guid.NewGuid();
        await writeInOneTransactionAsync(topic, commit: false, "aborted-0");

        var (result, sink, endedByItself) = await replayAsync(topic);

        endedByItself.ShouldBeTrue("The replay ran until its token was cancelled");
        result.RecordsReplayed.ShouldBe(0);
        sink.Received.ShouldBeEmpty();
    }

    private static async Task<(KafkaReplayResult Result, PolicyTextSink Sink, bool EndedByItself)> replayAsync(
        string topic)
    {
        using var host = await WolverineHost.ForAsync(opts =>
        {
            opts.UseKafka(KafkaContainerFixture.ConnectionString);
            opts.Policies.Add(new PolicyTextSerializerPolicy());
            opts.Services.AddSingleton<PolicyTextSink>();
            opts.Discovery.DisableConventionalDiscovery().IncludeType<PolicyTextHandler>();
        });

        // Before the fix, only this token ended the replay
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(30.Seconds());

        var result = await host.ReplayKafkaTopicAsync(new KafkaReplayRequest { Topic = topic }, timeout.Token);

        return (result, host.Services.GetRequiredService<PolicyTextSink>(), !timeout.IsCancellationRequested);
    }

    private static async Task writeInOneTransactionAsync(string topic, bool commit, params string[] texts)
    {
        var token = TestContext.Current.CancellationToken;

        await using (var admin = DekafClient.CreateAdminClient()
                         .WithBootstrapServers(KafkaContainerFixture.ConnectionString).Build())
        {
            await admin.CreateTopicsAsync([new NewTopic { Name = topic }], cancellationToken: token);
        }

        await using var producer = await DekafClient.CreateProducer<string, byte[]>()
            .WithBootstrapServers(KafkaContainerFixture.ConnectionString)
            .WithTransactionalId("replay-6131-" + Guid.NewGuid())
            .BuildAsync(token);
        await producer.InitTransactionsAsync(token);

        await using var transaction = producer.BeginTransaction();
        foreach (var text in texts)
        {
            await transaction.ProduceAsync(new ProducerMessage<string, byte[]>
            {
                Topic = topic,
                Key = "k",
                Value = Encoding.UTF8.GetBytes(text),
                Headers = new Headers()
                    .Add(EnvelopeConstants.ContentTypeKey, PolicyTextSerializer.TextContentType)
                    .Add(EnvelopeConstants.MessageTypeKey, typeof(PolicyTextMessage).ToMessageTypeName())
            }, token);
        }

        if (commit)
        {
            await transaction.CommitAsync(token);
        }
        else
        {
            await transaction.AbortAsync(token);
        }
    }
}
