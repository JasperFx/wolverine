using InMemoryMediator.Items;
using InMemoryMediator.Reservations;
using JasperFx.Core;
using JasperFx.Resources;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Weasel.SqlServer;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.Http;
using Wolverine.SqlServer;
using Wolverine;

namespace InMemoryMediator;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public static class InMemoryMediatorProgram
{
    public static async Task<int> RunAsync(string[] args)
    {
        var builder = await CreateBuilderAsync(args);
        var app = builder.Build();
        MapRoutes(app);
        app.MapWolverineEndpoints();

        return await app.RunJasperFxCommands(args);
    }

    public static async Task<WebApplicationBuilder> CreateBuilderAsync(string[] args)
    {
        #region sample_inmediatorprogram
        var builder = WebApplication.CreateBuilder(args);

        var connectionString = builder.Configuration.GetConnectionString("sqlserver")
                               ?? throw new InvalidOperationException("No ConnectionStrings:sqlserver configured");

        builder.Host.UseWolverine(opts =>
        {
            // Stores Wolverine's outbox in the same database as the items
            opts.PersistMessagesWithSqlServer(connectionString);

            // Lets Wolverine use a DbContext inside its transactional middleware
            opts.UseEntityFrameworkCoreTransactions();

            // Wolverine builds the tables for the DbContexts' models at startup too
            opts.UseEntityFrameworkCoreWolverineManagedMigrations();

            // Every handler that uses a DbContext (or returns an EF Core storage action)
            // runs in a transaction with Wolverine's outbox. No [Transactional] needed
            opts.Policies.AutoApplyTransactions();
        });

        // Register the EF Core DbContext
        builder.Services.AddDbContext<ItemsDbContext>(
            x => x.UseSqlServer(connectionString),

            // This is weirdly important! Using Singleton scoping
            // of the options allows Wolverine to significantly
            // optimize the runtime pipeline of the handlers that
            // use this DbContext type
            optionsLifetime: ServiceLifetime.Singleton);
        #endregion

        // Create the in_memory_mediator database itself if it isn't there yet
        await using (var connection = new SqlConnection(connectionString))
        {
            await new SqlServerMigrator().EnsureDatabaseExistsAsync(connection);
        }

        // The command bus half of the sample (Reservations/), on its own DbContext in the same database
        builder.Services.AddDbContext<ReservationsDbContext>(
            x => x.UseSqlServer(connectionString),
            optionsLifetime: ServiceLifetime.Singleton);

        builder.Services.AddSingleton<IRestaurantProxy, RestaurantProxy>();

        // Wolverine configuration can come from more than one place
        builder.Services.ConfigureWolverine(opts =>
        {
            #region sample_inmemorymediator_durable_local_queues
            opts.Policies.UseDurableLocalQueues();
            #endregion

            opts.Durability.KeepAfterMessageHandling = TimeSpan.FromHours(1);

            #region sample_inmemorymediator_retries
            // Retry on transient database connectivity errors
            opts.Policies.OnException<SqlException>()
                .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds());
            #endregion

            #region sample_inmemorymediator_full_tracing
            // Write the same structured log messages for InvokeAsync()
            // as for a message from a queue or a broker
            opts.InvokeTracing = InvokeTracingMode.Full;
            #endregion
        });

        // Build the message storage and EF Core tables at startup
        builder.Services.AddResourceSetupOnStartup();

        // For DoItAllMyselfItemController, the "without Wolverine" contrast
        builder.Services.AddControllers();

        builder.Services.AddWolverineHttp();

        return builder;
    }

    public static void MapRoutes(WebApplication app)
    {
        #region sample_inmemorymediator_usewolverineasmediatorcontroller
        app.MapPost("/items/create", (CreateItemCommand cmd, IMessageBus bus) => bus.InvokeAsync(cmd));
        #endregion

        #region sample_inmemorymediator_withresponsecontroller
        app.MapPost("/items/create-with-response", (CreateItemCommand cmd, IMessageBus bus) => bus.InvokeAsync<ItemCreated>(cmd));
        #endregion

        // Wolverine as a command bus: PublishAsync() puts the command on a durable local queue and
        // returns straight away. The handler runs in the background, and survives a crash in between
        app.MapPost("/reservations", async (AddReservation command, IMessageBus bus) =>
        {
            await bus.PublishAsync(command);
            return Results.Accepted($"/reservations/{command.ReservationId}");
        });

        app.MapPost("/reservations/confirm", async (ConfirmReservation command, IMessageBus bus) =>
        {
            await bus.PublishAsync(command);
            return Results.Accepted($"/reservations/{command.ReservationId}");
        });

        app.MapControllers();
    }
}
