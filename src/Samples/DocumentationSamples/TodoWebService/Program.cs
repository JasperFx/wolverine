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
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine;

namespace TodoWebService;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public static class TodoWebServiceProgram
{
    public static async Task<int> Main(string[] args)
    {
        #region sample_bootstrapping_wolverine_http
        var builder = WebApplication.CreateBuilder(args);

        var connectionString = builder.Configuration.GetConnectionString("postgres")
                               ?? throw new InvalidOperationException("No ConnectionStrings:postgres configured");

        // Adding Marten for persistence
        builder.Services.AddMarten(opts =>
            {
                opts.Connection(connectionString);
                opts.DatabaseSchemaName = "todo";

                // Create the todo_web_service database itself if it isn't there yet
                opts.CreateDatabasesForTenants(c =>
                    c.MaintenanceDatabase(new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString)
                        .ForTenant()
                        .CheckAgainstPgDatabase());
            })
            // Marten is Wolverine's transactional inbox and outbox
            .IntegrateWithWolverine()
            // Build the schema (Marten's and Wolverine's tables) when the application starts
            .ApplyAllDatabaseChangesOnStartup();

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

        builder.Services.AddOpenApi();

        builder.Services.AddWolverineHttp();

        var app = builder.Build();

        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
        }

        // Let's add in Wolverine HTTP endpoints to the routing tree
        app.MapWolverineEndpoints();

        return await app.RunJasperFxCommands(args);

        #endregion

        // So the tests can bootstrap the application with Alba
    }
}
