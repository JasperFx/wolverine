using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using JasperFx;
using Marten;
using Npgsql;
using SagaFaults.Inventory;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Transports.Tcp;

namespace SagaFaults.Orders;

// A class of its own rather than top-level statements: the specifications start both services in one process, and two
// top-level Program classes would both be the global Program
public class SagaFaultsOrdersProgram
{
    public static async Task<int> Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        var connectionString = builder.Configuration.GetConnectionString("postgres")
                               ?? throw new InvalidOperationException("No ConnectionStrings:postgres configured");

        builder.Services.AddMarten(opts =>
            {
                opts.Connection(connectionString);
                opts.DatabaseSchemaName = "orders";

                // Create the saga_faults database itself if it isn't there yet
                opts.CreateDatabasesForTenants(c =>
                    c.MaintenanceDatabase(new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString)
                        .ForTenant()
                        .CheckAgainstPgDatabase());

                // Both versions of the saga are called Order, so give the fault-handling one a document alias of its own
                opts.Schema.For<FaultHandling.Order>().DocumentAlias("fault_handling_order");
            })
            // Marten stores the Order saga, and is the orders service's transactional inbox and outbox
            .IntegrateWithWolverine()
            .ApplyAllDatabaseChangesOnStartup();

        builder.Services.AddSingleton<Ledger>();

        var ordersPort = builder.Configuration.GetValue<int>("Ports:Orders");
        var inventoryPort = builder.Configuration.GetValue<int>("Ports:Inventory");

        builder.Host.UseWolverine(opts =>
        {
            opts.ServiceName = "orders";

            opts.Policies.AutoApplyTransactions();

            // The two services talk over Wolverine's TCP transport, so the sample needs no message broker. Durable at
            // both ends: a dead letter, and the fault that goes back with it, are written in one transaction
            opts.ListenAtPort(ordersPort).UseDurableInbox();
            opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
            opts.Policies.UseDurableLocalQueues();

            opts.PublishMessage<ReserveInventory>().ToPort(inventoryPort);
            opts.PublishMessage<CheckStock>().ToPort(inventoryPort);

            // Messages for a saga are grouped by its id, read from the saga-id header when the message has no saga id
            // member, so a saga's replies and faults can be partitioned by saga
            opts.MessagePartitioning.UseInferredMessageGrouping();

            // Record the message history of every document saga: what each message was, the outcome, and what the saga
            // sent. CritterWatch shows it as the saga's timeline
            #region sample_record_saga_history_for_every_saga
            opts.Policies.RecordSagaHistory();
            #endregion

            // Every failure is retried twice, so three attempts, then dead-lettered (or compensated)
            opts.OnException<Exception>().RetryTimes(2);

            // Two versions of the Order saga live here, one per section of the sagas docs page. Orders:Saga picks the one
            // this service runs: Compensating (the default) or FaultHandling
            var otherSaga = builder.Configuration["Orders:Saga"] == "FaultHandling"
                ? typeof(Compensation.Order)
                : typeof(FaultHandling.Order);

            opts.Discovery.CustomizeHandlerDiscovery(q =>
                q.Excludes.WithCondition("The Order saga this service is not running", t => t == otherSaga));
        });

        builder.Services.AddWolverineHttp();

        var app = builder.Build();

        // The HTTP endpoints are in Orders/OrderEndpoints.cs
        app.MapWolverineEndpoints();

        return await app.RunJasperFxCommands(args);
    }
}
