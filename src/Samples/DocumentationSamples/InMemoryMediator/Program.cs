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
    public static async Task<int> Main(string[] args)
    {
        #region sample_inmediatorprogram
        var builder = WebApplication.CreateBuilder(args);

        var connectionString = builder.Configuration.GetConnectionString("sqlserver")
                               ?? throw new InvalidOperationException("No ConnectionStrings:sqlserver configured");

        // Create the in_memory_mediator database itself if it isn't there yet
        await using (var connection = new SqlConnection(connectionString))
        {
            await new SqlServerMigrator().EnsureDatabaseExistsAsync(connection);
        }

        builder.Host.UseWolverine(opts =>
        {
            opts.PersistMessagesWithSqlServer(connectionString);

            // If you're also using EF Core, you may want this as well
            opts.UseEntityFrameworkCoreTransactions();

            // Wolverine builds the tables for the DbContexts' models at startup too
            opts.UseEntityFrameworkCoreWolverineManagedMigrations();

            // Every handler that uses a DbContext (or returns an EF Core storage action)
            // runs in a transaction with Wolverine's outbox. No [Transactional] needed
            opts.Policies.AutoApplyTransactions();

            opts.Policies.UseDurableLocalQueues();
            opts.Durability.KeepAfterMessageHandling = TimeSpan.FromHours(1);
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

        // The command bus half of the sample (Reservations/), on its own DbContext in the same database
        builder.Services.AddDbContext<ReservationsDbContext>(
            x => x.UseSqlServer(connectionString),
            optionsLifetime: ServiceLifetime.Singleton);

        builder.Services.AddSingleton<IRestaurantProxy, RestaurantProxy>();

        // Wolverine configuration can come from more than one place
        builder.Services.ConfigureWolverine(opts =>
        {
            // Retry on transient database connectivity errors
            opts.OnException<SqlException>()
                .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds());
        });

        // Build the message storage and EF Core tables at startup
        builder.Services.AddResourceSetupOnStartup();

        // For DoItAllMyselfItemController, the "without Wolverine" contrast
        builder.Services.AddControllers();

        builder.Services.AddWolverineHttp();

        var app = builder.Build();

        #region sample_inmemorymediator_usewolverineasmediatorcontroller
        app.MapPost("/items/create", (CreateItemCommand cmd, IMessageBus bus) => bus.InvokeAsync(cmd));
        #endregion

        #region sample_inmemorymediator_withresponsecontroller
        app.MapPost("/items/create2", (CreateItemCommand cmd, IMessageBus bus) => bus.InvokeAsync<ItemCreated>(cmd));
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
        app.MapWolverineEndpoints();

        return await app.RunJasperFxCommands(args);

    }
}
