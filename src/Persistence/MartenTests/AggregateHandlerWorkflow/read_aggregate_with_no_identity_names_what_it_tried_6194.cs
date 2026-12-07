using IntegrationTests;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Events.Projections;
using Marten;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Tracking;

namespace MartenTests.AggregateHandlerWorkflow;

/// <summary>
///     GH-6194: [ReadAggregate] given no argument name, on a message whose identity is named neither like the aggregate
///     nor "Id", used to fail with "Unable to determine a value variable named ''".
/// </summary>
public class read_aggregate_with_no_identity_names_what_it_tried_6194 : PostgresqlContext, IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private IHost _host = null!;

    public read_aggregate_with_no_identity_names_what_it_tried_6194(ITestOutputHelper output)
    {
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        _host = await WolverineHost.ForAsync(opts =>
        {
            opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "gh6194";
                    m.Projections.Snapshot<Gh6194PurchaseOrder>(SnapshotLifecycle.Inline);
                })
                .UseLightweightSessions()
                .IntegrateWithWolverine();

            // Only compiled when the test asks for it, so the refused shape doesn't stop the host
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6194PurchaseOrderHandler));
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Auto;
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public void the_refusal_lists_the_names_it_looked_for_and_suggests_naming_one()
    {
        var ex = Should.Throw<InvalidEntityLoadUsageException>(
            () => _host.GetRuntime().Handlers.HandlerFor<Gh6194ShowPurchaseOrder>());
        _output.WriteLine(ex.ToString());

        ex.Message.ShouldNotContain("named ''");
        ex.Message.ShouldContain("looked for a value of type Guid named 'Gh6194PurchaseOrderId' or 'Id'");
        ex.Message.ShouldContain("[ReadAggregate(\"orderId\")]");
    }
}

public record Gh6194OrderPlaced(string Customer);

public record Gh6194ShowPurchaseOrder(Guid OrderNumber, Guid CustomerNumber);

public class Gh6194PurchaseOrder
{
    public Guid Id { get; set; }
    public string Customer { get; set; } = "";

    public static Gh6194PurchaseOrder Create(Gh6194OrderPlaced placed) => new() { Customer = placed.Customer };
}

public static class Gh6194PurchaseOrderHandler
{
    public static void Handle(Gh6194ShowPurchaseOrder command, [ReadAggregate] Gh6194PurchaseOrder order)
    {
    }
}
