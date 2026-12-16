using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Transport.NServiceBus;

namespace SqlServerTests.Transport.NServiceBus.Delivery6700;

public record SqlInteropOrderPlaced(Guid OrderId);

public static class SqlInteropOrderPlacedHandler
{
    public static void Handle(SqlInteropOrderPlaced message)
    {
    }
}

// GH-6700. An NServiceBus SQL Server queue listener acknowledges only after handling, as the Event Model observes it,
// exactly when it receives in a receive transaction (UseReceiveTransaction() + ProcessInline()): a failure or a crash
// rolls the receive back and the row is received again. Without one the listener pops the row with an autocommitted
// delete. Every host here is built the way describe-event-model builds it and never started, so nothing connects to
// SQL Server.
public class nservicebus_sql_server_delivery_observations_6700
{
    private const string ServiceName = "SqlInteropDelivery6700";

    private static async Task<EventModelDescriptor> describe(Action<WolverineOptions> configure)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .ConfigureServices(services => services.AddEventModel(ServiceName,
                    m => m.Message<SqlInteropOrderPlaced>().Delivery(DeliveryGuarantee.AtLeastOnce)))
                .UseWolverine(opts =>
                {
                    opts.ServiceName = ServiceName;
                    opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqlInteropOrderPlacedHandler));
                    opts.Policies.DisableConventionalLocalRouting();
                    opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, "interop6700");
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
        => model.Messages!.Single(x => x.MessageType.Name == nameof(SqlInteropOrderPlaced));

    private static MessageEndpointObservation listener(EventModelDescriptor model)
        => placed(model).Observations.Single(x => x.Side == MessageEndpointSide.Listener);

    [Fact]
    public async Task an_inline_listener_with_a_receive_transaction_acknowledges_after_handling()
    {
        var model = await describe(opts =>
        {
            opts.UseNServiceBusSqlServerInterop();
            opts.ListenToNServiceBusSqlServerQueue("orders")
                .ProcessInline()
                .UseReceiveTransaction()
                .DefaultIncomingMessage<SqlInteropOrderPlaced>();
        });

        var observed = listener(model);
        observed.Endpoint.ShouldBe(NServiceBusSqlServerQueue.ToUri("orders").ToString());
        observed.AcknowledgesAfterHandling.ShouldBeTrue();
        placed(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
    }

    [Fact]
    public async Task an_inline_listener_without_a_receive_transaction_does_not()
    {
        var model = await describe(opts =>
        {
            opts.UseNServiceBusSqlServerInterop();
            opts.ListenToNServiceBusSqlServerQueue("orders")
                .ProcessInline()
                .DefaultIncomingMessage<SqlInteropOrderPlaced>();
        });

        // The destructive pop: the row is gone while the handler runs, so a crash loses the message
        listener(model).AcknowledgesAfterHandling.ShouldBeFalse();
        placed(model).InferredGuarantee.ShouldNotBe(DeliveryGuarantee.AtLeastOnce);
    }

    [Fact]
    public async Task wolverine_sql_server_queues_never_acknowledge_after_handling()
    {
        var model = await describe(opts =>
        {
            opts.ListenToSqlServerQueue("orders6700").DefaultIncomingMessage<SqlInteropOrderPlaced>();
        });

        // A Wolverine database queue is Durable (the pop moves the row into the inbox in one transaction) or buffered,
        // never Inline, so it never reports acknowledging after handling
        listener(model).AcknowledgesAfterHandling.ShouldBeFalse();
    }
}
