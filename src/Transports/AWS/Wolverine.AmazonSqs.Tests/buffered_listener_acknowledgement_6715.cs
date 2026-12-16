using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.AmazonSqs.Internal;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;
using Xunit;

namespace Wolverine.AmazonSqs.Tests.BufferedAcks6715;

public record SqsCartPriced6715(Guid CartId);

public static class SqsCartPriced6715Handler
{
    public static void Handle(SqsCartPriced6715 message)
    {
    }
}

// GH-6715. An SQS message reappears once its visibility timeout runs out unless it is deleted, so an inline listener
// acknowledges after handling. A buffered listener acknowledges each delivery as soon as it is queued in memory
// (BufferedReceiver posts the CompleteAsync that deletes the message on receipt), so a crash loses what is still in the
// buffer: the Event Model never reports it with AcknowledgesAfterHandling.
public class buffered_listener_acknowledgement_6715
{
    [Theory]
    [InlineData(EndpointMode.Inline, true)]
    [InlineData(EndpointMode.BufferedInMemory, false)]
    public void only_a_listener_that_acknowledges_after_handling_reports_it(EndpointMode mode, bool expected)
    {
        var endpoint = new AmazonSqsQueue("carts", new AmazonSqsTransport());
        endpoint.Mode = mode;

        // The broker would deliver an unacknowledged message again; it is the buffered listener that lets go early
        endpoint.RedeliversUnacknowledged.ShouldBeTrue();
        endpoint.BufferedListenerSettlesAfterHandling.ShouldBeFalse();
        EventModelDelivery.AcknowledgesAfterHandling(endpoint).ShouldBe(expected);
    }

    // The observation the Event Model reads, on a host built the way describe-event-model builds it and never started.
    // LocalStack is pointed at a port nothing listens on, so this passes with LocalStack stopped
    [Theory]
    [InlineData(EndpointMode.Inline, true)]
    [InlineData(EndpointMode.BufferedInMemory, false)]
    public async Task the_listener_observation_follows_when_it_acknowledges(EndpointMode mode, bool expected)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .ConfigureServices(services => services.AddEventModel("Sqs6715",
                    m => m.Message<SqsCartPriced6715>().Delivery(DeliveryGuarantee.FireAndForget)))
                .UseWolverine(opts =>
                {
                    opts.ServiceName = "Sqs6715";
                    opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqsCartPriced6715Handler));
                    opts.UseAmazonSqsTransportLocally(1);
                    opts.PublishMessage<SqsCartPriced6715>().ToSqsQueue("carts6715");
                    var listener = opts.ListenToSqsQueue("carts6715");
                    if (mode == EndpointMode.Inline) listener.ProcessInline();
                    else listener.BufferedInMemory();
                })
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var model = await WolverineEventModelExport.AssembleAsync(host.Services,
                token: TestContext.Current.CancellationToken);
            var observed = model.Messages!.Single(x => x.MessageType.Name == nameof(SqsCartPriced6715)).Observations
                .Single(x => x.Side == MessageEndpointSide.Listener);

            observed.AcknowledgesAfterHandling.ShouldBe(expected);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }
}
