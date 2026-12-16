using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;
using Xunit;

namespace Wolverine.Pubsub.Tests.BufferedAcks6715;

public record PubsubCartPriced6715(Guid CartId);

public static class PubsubCartPriced6715Handler
{
    public static void Handle(PubsubCartPriced6715 message)
    {
    }
}

// GH-6715. Pub/Sub delivers a message again once its ack deadline passes without an Ack, so an inline listener
// acknowledges after handling. A buffered listener answers the subscriber callback with Ack as soon as the message is
// queued in memory, so a crash loses what is still in the buffer: the Event Model never reports it with
// AcknowledgesAfterHandling. Every host here is built the way describe-event-model builds it and never started, so no
// broker is needed.
public class buffered_listener_acknowledgement_6715
{
    // Built and read the way describe-event-model does: the host is never started
    private static async Task<MessageEndpointObservation> listenerFor(Action<WolverineOptions> configure)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .ConfigureServices(services => services.AddEventModel("Pubsub6715",
                    m => m.Message<PubsubCartPriced6715>().Delivery(DeliveryGuarantee.FireAndForget)))
                .UseWolverine(opts =>
                {
                    opts.ServiceName = "Pubsub6715";
                    opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(PubsubCartPriced6715Handler));
                    configure(opts);
                })
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var model = await WolverineEventModelExport.AssembleAsync(host.Services,
                token: TestContext.Current.CancellationToken);

            return model.Messages!.Single(x => x.MessageType.Name == nameof(PubsubCartPriced6715)).Observations
                .Single(x => x.Side == MessageEndpointSide.Listener);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    [Theory]
    [InlineData(EndpointMode.Inline, true)]
    [InlineData(EndpointMode.BufferedInMemory, false)]
    public async Task a_pubsub_listener_acknowledges_after_handling_only_when_inline(EndpointMode mode, bool expected)
    {
        var observed = await listenerFor(opts =>
        {
            opts.UsePubsub("wolverine");
            opts.PublishMessage<PubsubCartPriced6715>().ToPubsubTopic("carts6715");
            var listener = opts.ListenToPubsubTopic("carts6715");
            if (mode == EndpointMode.Inline) listener.ProcessInline();
            else listener.BufferedInMemory();
        });

        observed.AcknowledgesAfterHandling.ShouldBe(expected);
    }
}
