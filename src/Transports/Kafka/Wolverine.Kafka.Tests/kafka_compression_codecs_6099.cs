using Dekaf;
using Dekaf.Producer;
using Dekaf.Protocol.Records;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Tracking;
using DekafClient = Dekaf.Kafka;

namespace Wolverine.Kafka.Tests;

// GH-6099. Dekaf itself only decompresses gzip, so a listener failed on every LZ4, Zstd or Snappy batch and
// fetched the same batch again forever. The transport now registers those codecs when it connects. The
// producer below compresses through the same process-wide registry, so it needs that registration as well.
public class kafka_compression_codecs_6099
{
    [Theory]
    [InlineData(CompressionType.Lz4)]
    [InlineData(CompressionType.Zstd)]
    [InlineData(CompressionType.Snappy)]
    public async Task a_listener_reads_compressed_records(CompressionType compression)
    {
        var topic = $"compressed-{compression}-{Guid.NewGuid():N}".ToLowerInvariant();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKafka(KafkaContainerFixture.ConnectionString).AutoProvision();
                opts.Policies.DisableConventionalLocalRouting();
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(CompressedMessageHandler));
                opts.Services.AddResourceSetupOnStartup();

                opts.ListenToKafkaTopic(topic)
                    .ReceiveRawJson<CompressedMessage>()
                    .BeginAtEarliest();
            }).StartAsync(TestContext.Current.CancellationToken);

        var session = await host.TrackActivity().IncludeExternalTransports().Timeout(60.Seconds())
            .WaitForMessageToBeReceivedAt<CompressedMessage>(host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await using var producer = await DekafClient.CreateProducer<string, byte[]>()
                    .WithBootstrapServers(KafkaContainerFixture.ConnectionString)
                    .UseCompression(compression)
                    .BuildAsync(CancellationToken.None);

                await producer.ProduceAsync(new ProducerMessage<string, byte[]>
                {
                    Topic = topic,
                    Key = "compressed",
                    Value = System.Text.Encoding.UTF8.GetBytes($"{{\"codec\":\"{compression}\"}}")
                }, CancellationToken.None);
            }));

        session.Received.SingleMessage<CompressedMessage>().Codec.ShouldBe(compression.ToString());
    }
}

public record CompressedMessage(string Codec);

public static class CompressedMessageHandler
{
    public static void Handle(CompressedMessage message)
    {
    }
}
