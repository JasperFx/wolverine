using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.AmazonSqs;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace Wolverine.AmazonSns.Tests;

public record SnsPing(string Name);

public record SnsPong(string Name);

public static class SnsPingHandler
{
    public static SnsPong Handle(SnsPing ping) => new(ping.Name);
}

/// <summary>
/// GH-6794. SNS has no listeners, so it never had a reply endpoint, and request/reply over an SNS topic always timed
/// out. It now borrows the reply endpoint of the SQS transport it is paired with
/// </summary>
public class request_reply_over_sns_6794 : IAsyncLifetime
{
    private readonly string theName = "sns-rr-" + Guid.NewGuid().ToString("N")[..8];
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        #region sample_request_reply_over_sns
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SnsPingHandler));

                // SNS has no listeners of its own, so the replies to a request published to an SNS
                // topic come back through the SQS transport's per-node response queue
                opts.UseAmazonSqsTransportLocally()
                    .AutoProvision()
                    .EnableSystemQueues();

                opts.UseAmazonSnsTransportLocally()
                    .AutoProvision();

                opts.ListenToSqsQueue(theName).ReceiveSnsTopicMessage();

                opts.PublishMessage<SnsPing>()
                    .ToSnsTopic(theName)
                    .SubscribeSqsQueue(theName);
            }).StartAsync();
        #endregion
    }

    public async ValueTask DisposeAsync()
    {
        var options = _host.Services.GetRequiredService<WolverineOptions>();

        foreach (var queue in options.AmazonSqsTransport().Queues)
        {
            await queue.TeardownAsync(NullLogger.Instance);
        }

        foreach (var topic in options.AmazonSnsTransport().Topics)
        {
            await topic.TeardownAsync(NullLogger.Instance);
        }

        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public void the_sns_sender_stamps_the_sqs_response_queue_as_its_reply_uri()
    {
        var runtime = _host.GetRuntime();
        var replyQueue = runtime.Options.AmazonSqsTransport().ReplyEndpoint()!;
        replyQueue.IsUsedForReplies.ShouldBeTrue();

        var sender = runtime.Endpoints.GetOrBuildSendingAgent(new Uri("sns://" + theName));
        sender.ReplyUri.ShouldBe(replyQueue.Uri);
    }

    [Fact]
    public async Task invoke_async_over_an_sns_topic_gets_the_reply()
    {
        var (_, pong) = await _host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(2.Minutes())
            .InvokeAndWaitAsync<SnsPong>(new SnsPing("Josh Allen"));

        pong!.Name.ShouldBe("Josh Allen");
    }
}

public class request_reply_over_sns_without_a_reply_endpoint_6794
{
    [Fact]
    public async Task invoke_async_is_refused_up_front_naming_the_sqs_system_queues()
    {
        var name = "sns-rr-none-" + Guid.NewGuid().ToString("N")[..8];

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();

                // No system queues, so the SQS transport has no dedicated reply endpoint for SNS to use
                opts.UseAmazonSqsTransportLocally();
                opts.UseAmazonSnsTransportLocally().AutoProvision();

                opts.PublishMessage<SnsPing>().ToSnsTopic(name);
            }).StartAsync(TestContext.Current.CancellationToken);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            host.MessageBus().InvokeAsync<SnsPong>(new SnsPing("Josh Allen"), TestContext.Current.CancellationToken,
                    30.Seconds())
                .WaitAsync(10.Seconds()));

        ex.Message.ShouldContain("EnableSystemQueues()");
    }
}
