using ItemService.Items;
using ItemService.Orders;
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
using Weasel.EntityFrameworkCore;
using Weasel.SqlServer;
using Wolverine.EntityFrameworkCore;
using Wolverine.Http;
using Wolverine.SqlServer;
using Wolverine;

namespace ItemService;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public static class ItemServiceProgram
{
    public static async Task<int> Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        // Just the normal work to get the connection string out of
        // application configuration
        var connectionString = builder.Configuration.GetConnectionString("sqlserver")
                               ?? throw new InvalidOperationException("No ConnectionStrings:sqlserver configured");

        // Wolverine's resource setup builds tables, but not a SQL Server database. Create
        // efcore_sample if it isn't there yet, before anything tries to connect to it
        await new SqlServerMigrator().EnsureDatabaseExistsAsync(new SqlConnection(connectionString));

        #region sample_optimized_efcore_registration
        // If you're okay with this, this will register the DbContext as normally,
        // but make some Wolverine specific optimizations at the same time
        builder.Services.AddDbContextWithWolverineIntegration<ItemsDbContext>(
            x => x.UseSqlServer(connectionString), "wolverine");

        #endregion

        // The Order saga is stored by EF Core too. Registering a DbContext that maps the
        // saga type is all it takes
        builder.Services.AddDbContextWithWolverineIntegration<OrdersDbContext>(
            x => x.UseSqlServer(connectionString), "wolverine");

        #region sample_register_initial_data
        // Seed data that will be applied every time
        // host.ResetAllDataAsync<ItemsDbContext>() is invoked (typical test flow).
        builder.Services.AddInitialData<ItemsDbContext, SeedSampleItems>();

        // For small inline seed data, the lambda overload avoids
        // having to author a dedicated IInitialData<T> class:
        //
        //     builder.Services.AddInitialData<ItemsDbContext>(async (ctx, ct) =>
        //     {
        //         ctx.Items.Add(new Item { Name = "Demo" });
        //         await ctx.SaveChangesAsync(ct);
        //     });
        #endregion

        // A DbContext registered without Wolverine's integration. Wolverine's
        // transactional middleware works with it all the same
        builder.Services.AddDbContext<ItemsDbContextWithoutOutbox>(
            x => x.UseSqlServer(connectionString));

        #region sample_registering_efcore_middleware
        builder.Host.UseWolverine(opts =>
        {
            // Setting up Sql Server-backed message storage
            // This requires a reference to Wolverine.SqlServer
            opts.PersistMessagesWithSqlServer(connectionString, "wolverine");

            // Set up Entity Framework Core as the support
            // for Wolverine's transactional middleware
            opts.UseEntityFrameworkCoreTransactions();

            // Let Wolverine build and migrate the tables of the registered
            // DbContext types along with its own, instead of EF Core migrations
            opts.UseEntityFrameworkCoreWolverineManagedMigrations();

            // Wrap every handler and endpoint that uses a DbContext
            // in the EF Core transactional middleware
            opts.Policies.AutoApplyTransactions();

            // Enrolling all local queues into the
            // durable inbox/outbox processing
            opts.Policies.UseDurableLocalQueues();
        });

        #endregion

        #region sample_resource_setup_on_startup
        // This is rebuilding the persistent storage database schema on startup
        builder.Services.AddResourceSetupOnStartup();

        #endregion

        // Only for the controller in Items/CreateItemController.cs, which shows the DbContext outbox
        // from outside of Wolverine
        builder.Services.AddControllers();

        builder.Services.AddWolverineHttp();

        var app = builder.Build();

        app.MapControllers();
        app.MapWolverineEndpoints();

        #region sample_using_jasperfx_for_command_line_parsing
        // Opt into using JasperFx for command parsing
        return await app.RunJasperFxCommands(args);

        #endregion

    }
}
