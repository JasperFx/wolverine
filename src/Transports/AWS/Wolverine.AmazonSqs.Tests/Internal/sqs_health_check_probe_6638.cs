using Amazon.SQS;
using Amazon.SQS.Model;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Wolverine.AmazonSqs.Internal;
using Wolverine.Transports;

namespace Wolverine.AmazonSqs.Tests.Internal;

/// <summary>
/// GH-6638. The SQS health check probed with <c>ListQueues</c>, an account-level action that takes no queue ARN, so
/// an IAM role scoped to its own queue was denied it and a transport that was receiving messages reported
/// Unhealthy. It now probes one of the transport's own queues with <c>GetQueueAttributes</c>, and lists queues only
/// when it knows none.
/// </summary>
public class sqs_health_check_probe_6638
{
    private readonly IAmazonSQS theClient = Substitute.For<IAmazonSQS>();
    private readonly AmazonSqsTransport theTransport = new();

    public sqs_health_check_probe_6638()
    {
        theTransport.Client = theClient;

        theClient.GetQueueUrlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new GetQueueUrlResponse { QueueUrl = urlFor(call.Arg<string>()) });

        theClient.GetQueueAttributesAsync(Arg.Any<string>(), Arg.Any<List<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => new GetQueueAttributesResponse
            {
                Attributes = new Dictionary<string, string>
                {
                    ["QueueArn"] = "arn:aws:sqs:us-east-1:000000000000:" + call.Arg<string>().Split('/').Last()
                }
            });

        theClient.ListQueuesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ListQueuesResponse { QueueUrls = [urlFor("wolverine-one"), urlFor("wolverine-two")] });
    }

    private static string urlFor(string queueName) => $"http://localhost:4566/000000000000/{queueName}";

    private SqsHealthCheck theHealthCheck => new(theTransport);

    private async Task<AmazonSqsQueue> resolvedQueueAsync(string queueName)
    {
        theClient.CreateQueueAsync(Arg.Is<CreateQueueRequest>(x => x.QueueName == queueName), Arg.Any<CancellationToken>())
            .Returns(new CreateQueueResponse { QueueUrl = urlFor(queueName) });

        var queue = theTransport.Queues[queueName];
        await queue.SetupAsync(theClient);
        return queue;
    }

    [Fact]
    public async Task probes_a_known_queue_with_get_queue_attributes_and_never_lists_queues()
    {
        theTransport.Queues["orders"].IsListener = true;

        var result = await theHealthCheck.CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Healthy);
        result.Message.ShouldBeNull();
        result.Data!["Probe"].ShouldBe("GetQueueAttributes");
        result.Data!["ProbeQueue"].ShouldBe("orders");
        result.Data!["ProbeQueueArn"].ShouldBe("arn:aws:sqs:us-east-1:000000000000:orders");
        result.Data!.ContainsKey("QueueCount").ShouldBeFalse();

        await theClient.Received(1).GetQueueAttributesAsync(urlFor("orders"),
            Arg.Is<List<string>>(x => x.SequenceEqual(new[] { "QueueArn" })), Arg.Any<CancellationToken>());

        await theClient.DidNotReceive().ListQueuesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await theClient.DidNotReceive().ListQueuesAsync(Arg.Any<ListQueuesRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task prefers_a_queue_the_application_listens_to_over_one_it_only_sends_to()
    {
        // Registered first and already resolved, so only the listener preference can pick the other one
        await resolvedQueueAsync("outbound");
        theTransport.Queues["inbound"].IsListener = true;

        var result = await theHealthCheck.CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Healthy);
        result.Data!["ProbeQueue"].ShouldBe("inbound");

        await theClient.Received(1).GetQueueAttributesAsync(urlFor("inbound"), Arg.Any<List<string>>(),
            Arg.Any<CancellationToken>());
        await theClient.DidNotReceive().GetQueueAttributesAsync(urlFor("outbound"), Arg.Any<List<string>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task probes_a_queue_it_only_sends_to_when_it_listens_to_none()
    {
        theTransport.Queues["outbound"].IsListener = false;

        var result = await theHealthCheck.CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Healthy);
        result.Data!["ProbeQueue"].ShouldBe("outbound");
        await theClient.DidNotReceive().ListQueuesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task uses_an_already_resolved_queue_url_without_looking_it_up()
    {
        var queue = await resolvedQueueAsync("orders");
        queue.IsListener = true;

        var result = await theHealthCheck.CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Healthy);
        await theClient.DidNotReceive().GetQueueUrlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await theClient.Received(1).GetQueueAttributesAsync(urlFor("orders"), Arg.Any<List<string>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task falls_back_to_listing_queues_when_the_transport_knows_none()
    {
        var result = await theHealthCheck.CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Healthy);
        result.Data!["Probe"].ShouldBe("ListQueues");
        result.Data!["QueueCount"].ShouldBe(2);
        result.Data!.ContainsKey("ProbeQueue").ShouldBeFalse();

        await theClient.Received(1).ListQueuesAsync("wolverine", Arg.Any<CancellationToken>());
        await theClient.DidNotReceive()
            .GetQueueAttributesAsync(Arg.Any<string>(), Arg.Any<List<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task a_failing_list_queues_fallback_is_unhealthy()
    {
        theClient.ListQueuesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonSQSException("ListQueues is down"));

        var result = await theHealthCheck.CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Unhealthy);
        result.Message!.ShouldContain("ListQueues is down");
    }

    [Fact]
    public async Task a_get_queue_attributes_failure_is_unhealthy_and_names_the_queue()
    {
        theTransport.Queues["orders"].IsListener = true;
        theClient.GetQueueAttributesAsync(Arg.Any<string>(), Arg.Any<List<string>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonSQSException("Access to the resource is denied"));

        var result = await theHealthCheck.CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Unhealthy);
        result.Message!.ShouldContain("'orders'");
        result.Message!.ShouldContain("Access to the resource is denied");
        result.Data!["ProbeQueue"].ShouldBe("orders");

        // A failed probe on a known queue does not go on to try the account-level listing
        await theClient.DidNotReceive().ListQueuesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task a_queue_url_lookup_failure_is_unhealthy_and_names_the_queue()
    {
        theTransport.Queues["missing"].IsListener = true;
        theClient.GetQueueUrlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new QueueDoesNotExistException("The specified queue does not exist"));

        var result = await theHealthCheck.CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Unhealthy);
        result.Message!.ShouldContain("'missing'");
    }

    [Fact]
    public async Task no_client_is_still_degraded_without_probing_anything()
    {
        theTransport.Client = null;
        theTransport.Queues["orders"].IsListener = true;

        var result = await theHealthCheck.CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Degraded);
        theClient.ReceivedCalls().ShouldBeEmpty();
    }
}
