using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace Wolverine.Pubsub.Tests;

/// <summary>
/// GH-6560. Under Serverless and ServerlessWithOutbox no listener ever starts, so a requeue never publishes a copy to the
/// topic: a requeued push is answered with the retry status and Pub/Sub redelivers the original to that subscription
/// alone, and a requeue in a durability pass leaves the inbox row. The GH-5810 warning that a requeue "publishes a copy
/// to the topic", and the AssertRequeuesDoNotFanOut() refusal, are both skipped in those modes. The remedy the warning
/// suggests, NativeAck, could not be applied there anyway, because ServerlessWithOutbox makes the endpoint Durable
/// </summary>
public class requeue_fan_out_warning_under_serverless_6560
{
    private static async Task<RecordingLoggerProvider> startAsync(DurabilityMode mode, Action<WolverineOptions> configure)
    {
        var recorder = new RecordingLoggerProvider();

        using var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(recorder))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = mode;
                configure(opts);
                opts.StubAllExternalTransports();
            }).StartAsync(TestContext.Current.CancellationToken);

        await host.StopAsync(TestContext.Current.CancellationToken);

        return recorder;
    }

    private static string[] fanOutWarnings(RecordingLoggerProvider recorder)
    {
        return recorder.Warnings.Where(x => x.Contains("receives the copy again")).ToArray();
    }

    [Theory]
    [InlineData(DurabilityMode.Serverless)]
    [InlineData(DurabilityMode.ServerlessWithOutbox)]
    public async Task no_warning_when_listeners_never_start(DurabilityMode mode)
    {
        var recorder = await startAsync(mode, opts =>
        {
            opts.UsePubsub("wolverine");
            opts.ListenToPubsubTopic("fanout6560quiet");
        });

        fanOutWarnings(recorder).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(DurabilityMode.Serverless)]
    [InlineData(DurabilityMode.ServerlessWithOutbox)]
    public async Task the_opt_in_does_not_refuse_to_start_when_listeners_never_start(DurabilityMode mode)
    {
        var recorder = await startAsync(mode, opts =>
        {
            opts.UsePubsub("wolverine").AssertRequeuesDoNotFanOut();
            opts.ListenToPubsubTopic("fanout6560assert");
        });

        fanOutWarnings(recorder).ShouldBeEmpty();
    }

    [Fact]
    public async Task still_warns_when_listeners_start()
    {
        var recorder = await startAsync(DurabilityMode.Solo, opts =>
        {
            opts.UsePubsub("wolverine");
            opts.ListenToPubsubTopic("fanout6560solo");
        });

        fanOutWarnings(recorder).ShouldHaveSingleItem();
    }
}
