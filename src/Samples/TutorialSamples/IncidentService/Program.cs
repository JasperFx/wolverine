using IncidentService;
using JasperFx.Events.Projections;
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
using System.Text.Json.Serialization;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine;

namespace IncidentService;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public static class IncidentServiceProgram
{
    public static async Task<int> RunAsync(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        var connectionString = builder.Configuration.GetConnectionString("postgres")
                               ?? throw new InvalidOperationException("No ConnectionStrings:postgres configured");

        builder.Services.AddMarten(opts =>
            {
                opts.Connection(connectionString);
                opts.DatabaseSchemaName = "incidents";

                // Create the incident_service database itself if it isn't there yet
                opts.CreateDatabasesForTenants(c =>
                    c.MaintenanceDatabase(new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString)
                        .ForTenant()
                        .CheckAgainstPgDatabase());

                // Keep the Incident document up to date in the same transaction that appends its events,
                // so a read straight out of the database is always consistent with the stream
                opts.Projections.Snapshot<Incident>(SnapshotLifecycle.Inline);

                // An archived incident stream moves to its own PostgreSQL partition
                opts.Events.UseArchivedStreamPartitioning = true;

                // An optimization you'd want with FetchForWriting(), which the aggregate handler workflow uses
                opts.Projections.UseIdentityMapForAggregates = true;
            })

            // Another performance optimization if you're starting from scratch
            .UseLightweightSessions()

            // This adds configuration with Wolverine's transactional outbox and
            // Marten middleware support to Wolverine
            .IntegrateWithWolverine()

            // Build Marten's and Wolverine's tables when the application starts
            .ApplyAllDatabaseChangesOnStartup();

        builder.Host.UseWolverine(opts =>
        {
            // This is almost an automatic default to have
            // Wolverine apply transactional middleware to any
            // endpoint or handler that uses persistence services
            opts.Policies.AutoApplyTransactions();
        });

        // To add Wolverine.HTTP services to the IoC container
        builder.Services.AddWolverineHttp();

        // Wolverine.HTTP uses ASP.NET Core's JSON options. Enums as names, so a client
        // can send "Email" and "Database"
        builder.Services.ConfigureHttpJsonOptions(x => x.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        var app = builder.Build();

        app.MapWolverineEndpoints();

        // Using the expanded command line options for the Critter Stack
        // that are helpful for code generation, database migrations, and diagnostics
        return await app.RunJasperFxCommands(args);
    }
}

#region sample_program_marker
// Adding this just makes it easier to bootstrap your
// application in a test harness project. Only a convenience
public partial class Program;

#endregion
