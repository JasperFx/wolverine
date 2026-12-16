using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport.MassTransit;
using Wolverine.Postgresql.Transport.NServiceBus;

namespace PostgresqlTests.Transport.Interop.Delivery6700;

public record PgInteropOrderPlaced(Guid OrderId);

public static class PgInteropOrderPlacedHandler
{
    public static void Handle(PgInteropOrderPlaced message)
    {
    }
}

// GH-6700. Whether an interop database queue listener acknowledges only after handling, as the Event Model observes it.
// An NServiceBus queue does only with UseReceiveTransaction(): without it the listener pops the row with an
// autocommitted delete. A MassTransit queue always does: MassTransit leases what it hands over and delivers it again
// when the lease runs out. Every host here is built the way describe-event-model builds it and never started, so
// nothing connects to PostgreSQL.
public class interop_queue_delivery_observations_6700
{
    private const string ServiceName = "PgInteropDelivery6700";

    private static async Task<EventModelDescriptor> describe(Action<WolverineOptions> configure)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .ConfigureServices(services => services.AddEventModel(ServiceName,
                    m => m.Message<PgInteropOrderPlaced>().Delivery(DeliveryGuarantee.AtLeastOnce)))
                .UseWolverine(opts =>
                {
                    opts.ServiceName = ServiceName;
                    opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(PgInteropOrderPlacedHandler));
                    opts.Policies.DisableConventionalLocalRouting();
                    opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "interop6700");
                    configure(opts);
                })
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            return await WolverineEventModelExport.AssembleAsync(host.Services,
                token: TestContext.Current.CancellationToken);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    private static MessageDeliveryDescriptor placed(EventModelDescriptor model)
        => model.Messages!.Single(x => x.MessageType.Name == nameof(PgInteropOrderPlaced));

    private static MessageEndpointObservation listener(EventModelDescriptor model)
        => placed(model).Observations.Single(x => x.Side == MessageEndpointSide.Listener);

    [Fact]
    public async Task an_inline_nservicebus_listener_with_a_receive_transaction_acknowledges_after_handling()
    {
        var model = await describe(opts =>
        {
            opts.UseNServiceBusPostgresqlInterop();
            opts.ListenToNServiceBusPostgresqlQueue("orders")
                .ProcessInline()
                .UseReceiveTransaction()
                .DefaultIncomingMessage<PgInteropOrderPlaced>();
        });

        var observed = listener(model);
        observed.Endpoint.ShouldBe(NServiceBusPostgresqlQueue.ToUri("orders").ToString());
        observed.AcknowledgesAfterHandling.ShouldBeTrue();
        placed(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
    }

    [Fact]
    public async Task an_inline_nservicebus_listener_without_a_receive_transaction_does_not()
    {
        var model = await describe(opts =>
        {
            opts.UseNServiceBusPostgresqlInterop();
            opts.ListenToNServiceBusPostgresqlQueue("orders")
                .ProcessInline()
                .DefaultIncomingMessage<PgInteropOrderPlaced>();
        });

        // The destructive pop: the row is gone while the handler runs, so a crash loses the message
        listener(model).AcknowledgesAfterHandling.ShouldBeFalse();
        placed(model).InferredGuarantee.ShouldNotBe(DeliveryGuarantee.AtLeastOnce);
    }

    [Fact]
    public async Task an_inline_masstransit_listener_acknowledges_after_handling()
    {
        var model = await describe(opts =>
        {
            opts.UseMassTransitPostgresqlInterop();
            opts.ListenToMassTransitPostgresqlQueue("orders")
                .ProcessInline()
                .DefaultIncomingMessage<PgInteropOrderPlaced>();
        });

        var observed = listener(model);
        observed.Endpoint.ShouldBe(MassTransitPostgresqlQueue.ToUri("orders").ToString());
        observed.AcknowledgesAfterHandling.ShouldBeTrue();
        placed(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
    }

    [Fact]
    public async Task a_buffered_masstransit_listener_does_not()
    {
        var model = await describe(opts =>
        {
            opts.UseMassTransitPostgresqlInterop();
            opts.ListenToMassTransitPostgresqlQueue("orders")
                .BufferedInMemory()
                .DefaultIncomingMessage<PgInteropOrderPlaced>();
        });

        // A buffered listener acknowledges on receipt, whatever stands behind it
        listener(model).AcknowledgesAfterHandling.ShouldBeFalse();
    }

    [Fact]
    public async Task wolverine_postgresql_queues_never_acknowledge_after_handling()
    {
        var model = await describe(opts =>
        {
            opts.ListenToPostgresqlQueue("orders6700").DefaultIncomingMessage<PgInteropOrderPlaced>();
        });

        // A Wolverine database queue is Durable (the pop moves the row into the inbox in one transaction) or buffered,
        // never Inline, so it never reports acknowledging after handling
        listener(model).AcknowledgesAfterHandling.ShouldBeFalse();
    }
}
