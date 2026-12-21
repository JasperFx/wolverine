using JasperFx.Resources;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MultiTenantedTodoService;
using Npgsql;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine;

namespace MultiTenantedTodoService;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples.
// A static method, since this assembly's Main() belongs to the test runner
public static class TodoServiceProgram
{
    public static async Task<int> RunAsync(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        Configure(builder);

        var app = builder.Build();
        MapEndpoints(app);

        return await app.RunJasperFxCommands(args);
    }

    public static void Configure(WebApplicationBuilder builder)
    {
        // Wolverine's main database, for its node and other tenant neutral tables
        var connectionString = builder.Configuration.GetConnectionString("postgres")
                               ?? throw new InvalidOperationException("No ConnectionStrings:postgres configured");

        // One database per tenant, each with a connection string named after the tenant
        string[] tenantIds = ["tenant1", "tenant2", "tenant3"];

        #region sample_configuring_wolverine_for_marten_multi_tenancy
        // Adding Marten for persistence
        builder.Services.AddMarten(m =>
            {
                // Not necessary to do this for the runtime, but does help the codegen
                // and diagnostics
                m.Schema.For<Todo>();

                // With multi-tenancy through a database per tenant
                m.MultiTenantedDatabases(tenancy =>
                {
                    foreach (var tenantId in tenantIds)
                    {
                        tenancy.AddSingleTenantDatabase(builder.Configuration.GetConnectionString(tenantId)!, tenantId);
                    }
                });

                // Create any tenant database that isn't there yet
                m.CreateDatabasesForTenants(c =>
                {
                    c.MaintenanceDatabase(new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString);
                    foreach (var tenantId in tenantIds)
                    {
                        c.ForTenant(tenantId).CheckAgainstPgDatabase();
                    }
                });

                m.DatabaseSchemaName = "mttodo";
            })
            .IntegrateWithWolverine(x => x.MainDatabaseConnectionString = connectionString)

            // Build the tenant databases' schema at startup
            .ApplyAllDatabaseChangesOnStartup();

        #endregion

        #region sample_add_resource_setup_on_startup
        builder.Services.AddResourceSetupOnStartup();

        #endregion

        // Creates the main database and the tenant databases when they aren't there yet, ahead of
        // everything else at startup. See CreateDatabases.cs for why CreateDatabasesForTenants()
        // up above isn't enough on its own here
        builder.Services.Insert(0, ServiceDescriptor.Singleton<IHostedService>(_ =>
            new CreateDatabases([connectionString, ..tenantIds.Select(id => builder.Configuration.GetConnectionString(id)!)])));

        #region sample_wolverine_setup_for_marten_multitenancy
        // Wolverine usage is required for WolverineFx.Http
        builder.Host.UseWolverine(opts =>
        {
            // This middleware will apply to the HTTP
            // endpoints as well
            opts.Policies.AutoApplyTransactions();

            // Setting up the outbox on all locally handled
            // background tasks
            opts.Policies.UseDurableLocalQueues();
        });

        #endregion

        builder.Services.AddWolverineHttp();
    }

    public static void MapEndpoints(WebApplication app, Action<WolverineHttpOptions>? configure = null)
    {
        #region sample_configuring_tenant_id_detection_for_todo_service
        // Let's add in Wolverine HTTP endpoints to the routing tree
        app.MapWolverineEndpoints(opts =>
        {
            // Letting Wolverine HTTP automatically detect the tenant id!
            opts.TenantId.IsRouteArgumentNamed("tenant");

            // Assert that the tenant id was successfully detected,
            // or pull the rip cord on the request and return a
            // 400 w/ ProblemDetails
            opts.TenantId.AssertExists();

            opts.WarmUpRoutes = RouteWarmup.Eager;

            configure?.Invoke(opts);
        });

        #endregion
    }
}
