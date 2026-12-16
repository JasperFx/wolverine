using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;
using Wolverine.Runtime;
using Xunit;

namespace Wolverine.Nats.Tests.BufferedAcks6715;

public record NatsCartPriced6715(Guid CartId);

public static class NatsCartPriced6715Handler
{
    public static void Handle(NatsCartPriced6715 message)
    {
    }
}

// GH-6715. A JetStream consumer with explicit acks delivers a message again once its AckWait runs out, so an inline
// listener acknowledges after handling. A buffered listener acks each JetStream delivery as soon as it is queued in
// memory (BufferedReceiver posts the CompleteAsync that sends the ack on receipt), so a crash loses what is still in
// the buffer: the Event Model never reports it with AcknowledgesAfterHandling. Every host here is built the way
// describe-event-model builds it and never started, so no broker is needed.
public class buffered_listener_acknowledgement_6715
{
    private static MessageEndpointObservation listenerFor(Action<WolverineOptions> configure)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.ServiceName = "Nats6715";
                    opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(NatsCartPriced6715Handler));
                    configure(opts);
                })
                .Build();

            return EventModelDelivery.ObservationsFor(host.Services.GetRequiredService<IWolverineRuntime>(), typeof(NatsCartPriced6715))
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
    public void a_jetstream_listener_acknowledges_after_handling_only_when_inline(EndpointMode mode, bool expected)
    {
        var observed = listenerFor(opts =>
        {
            opts.UseNats("nats://localhost:1");
            opts.PublishMessage<NatsCartPriced6715>().ToNatsSubject("carts6715");
            var listener = opts.ListenToNatsSubject("carts6715").UseJetStream("CARTS6715");
            if (mode == EndpointMode.Inline) listener.ProcessInline();
            else listener.BufferedInMemory();
        });

        observed.AcknowledgesAfterHandling.ShouldBe(expected);
    }

    // Core NATS acknowledges nothing, whatever the mode
    [Theory]
    [InlineData(EndpointMode.Inline)]
    [InlineData(EndpointMode.BufferedInMemory)]
    public void a_core_nats_listener_never_acknowledges_after_handling(EndpointMode mode)
    {
        var observed = listenerFor(opts =>
        {
            opts.UseNats("nats://localhost:1");
            opts.PublishMessage<NatsCartPriced6715>().ToNatsSubject("carts6715");
            var listener = opts.ListenToNatsSubject("carts6715");
            if (mode == EndpointMode.Inline) listener.ProcessInline();
            else listener.BufferedInMemory();
        });

        observed.AcknowledgesAfterHandling.ShouldBeFalse();
    }
}
