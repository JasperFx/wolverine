using JasperFx;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using WebApiWithMarten;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine;

namespace WebApiWithMarten;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public static class WebApiWithMartenProgram
{
    public static async Task<int> Main(string[] args)
    {
        #region sample_integrating_wolverine_with_marten
        var builder = WebApplication.CreateBuilder(args);

        var connectionString = builder.Configuration.GetConnectionString("postgres")
                               ?? throw new InvalidOperationException("No ConnectionStrings:postgres configured");

        builder.Services.AddMarten(opts =>
            {
                opts.Connection(connectionString);
                opts.DatabaseSchemaName = "orders";

                // Create the web_api_with_marten database itself if it isn't there yet
                opts.CreateDatabasesForTenants(c =>
                    c.MaintenanceDatabase(new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString)
                        .ForTenant()
                        .CheckAgainstPgDatabase());
            })
            // Optionally add Marten/Postgresql integration
            // with Wolverine's outbox
            .IntegrateWithWolverine()

            // You can also place the Wolverine database objects
            // into a different database schema, in this case
            // named "wolverine_messages"
            //.IntegrateWithWolverine(x => x.MessageStorageSchemaName = "wolverine_messages")

            // Build the schema (Marten's and Wolverine's tables) when the application starts
            .ApplyAllDatabaseChangesOnStartup();

        builder.Host.UseWolverine(opts =>
        {
            // I've added persistent inbox
            // behavior to the "important"
            // local queue
            opts.LocalQueue("important")
                .UseDurableInbox();

            // ...and OrderCreated is important
            opts.PublishMessage<OrderCreated>()
                .ToLocalQueue("important");
        });

        #endregion

        // The same "create an order" in every style the outbox docs show: an MVC controller,
        // Minimal API endpoints and Wolverine.Http endpoints, side by side
        builder.Services.AddControllers();
        builder.Services.AddWolverineHttp();
        builder.Services.AddOpenApi();

        var app = builder.Build();

        app.MapControllers();

        #region sample_delegate_to_command_bus_from_minimal_api
        // Delegate directly to Wolverine commands. app.MapPostToWolverine<CreateOrder>("/orders/create")
        // from Wolverine.Http does the same with a little less overhead
        app.MapPost("/orders/create", (CreateOrder command, IMessageBus bus)
            => bus.InvokeAsync(command));

        #endregion

        #region sample_create_order_through_minimal_api
        app.MapPost("/orders/minimal", async (CreateOrder command, IDocumentSession session, IMartenOutbox outbox) =>
        {
            var order = new Order
            {
                Id = Guid.CreateVersion7(),
                Description = command.Description
            };

            // Register the new document with Marten
            session.Store(order);

            // Don't worry, this message doesn't go out until
            // after the Marten transaction succeeds
            await outbox.PublishAsync(new OrderCreated(order.Id));

            // Commit the Marten transaction
            await session.SaveChangesAsync();
        });

        #endregion

        // The Wolverine.Http endpoints in Orders/OrderEndpoints.cs
        app.MapWolverineEndpoints();

        app.MapOpenApi();

        // Lot of Wolverine and Marten diagnostics and administrative tools
        // come through JasperFx command line support
        return await app.RunJasperFxCommands(args);

        // So the tests can bootstrap the application with Alba
    }
}
