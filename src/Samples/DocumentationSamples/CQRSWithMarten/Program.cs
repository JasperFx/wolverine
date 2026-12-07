using JasperFx.Core;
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
using TeleHealth.Boards;
using TeleHealth.Shifts;
using Wolverine.ErrorHandling;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine;

namespace TeleHealth;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public static class TeleHealthProgram
{
    public static async Task<int> Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        #region sample_configuring_wolverine_event_subscriptions
        builder.Host.UseWolverine(opts =>
        {
            // I'm choosing to process any ChartingFinished event messages
            // in a separate, local queue with persistent messages for the inbox/outbox
            opts.PublishMessage<ChartingFinished>()
                .ToLocalQueue("charting")
                .UseDurableInbox();

            // If we encounter a concurrency exception, just try it immediately
            // up to 3 times total
            opts.Policies.OnException<ConcurrencyException>().RetryTimes(3);

            // It's an imperfect world, and sometimes transient connectivity errors
            // to the database happen
            opts.Policies.OnException<NpgsqlException>()
                .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds());

            // Automatic usage of transactional middleware as
            // Wolverine recognizes that an HTTP endpoint or message handler
            // persists data
            opts.Policies.AutoApplyTransactions();
        });

        #endregion

        builder.Services.AddWolverineHttp();

        // Wolverine.HTTP uses ASP.NET Core's JSON options. Enums as names: "Paused", "Ready"
        builder.Services.ConfigureHttpJsonOptions(x => x.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        #region sample_opting_into_wolverine_event_publishing
        builder.Services.AddMarten(opts =>
            {
                var connString = builder
                    .Configuration
                    .GetConnectionString("postgres")!;

                opts.Connection(connString);
                opts.DatabaseSchemaName = "telehealth";

                // Create the telehealth_sample database itself if it isn't there yet
                opts.CreateDatabasesForTenants(c =>
                    c.MaintenanceDatabase(new NpgsqlConnectionStringBuilder(connString) { Database = "postgres" }.ConnectionString)
                        .ForTenant()
                        .CheckAgainstPgDatabase());

                // The Board and ProviderShift aggregates are kept up to date
                // in the same transaction that appends their events
                opts.Projections.Snapshot<Board>(SnapshotLifecycle.Inline);
                opts.Projections.Snapshot<ProviderShift>(SnapshotLifecycle.Inline);
            })

            // Enroll Marten in the Wolverine outbox and opt into
            // forwarding events to the Wolverine outbox on SaveChangesAsync()
            .IntegrateWithWolverine(x => x.UseFastEventForwarding = true)

            // Build Marten's and Wolverine's tables when the application starts
            .ApplyAllDatabaseChangesOnStartup();

        #endregion

        var app = builder.Build();

        app.MapWolverineEndpoints();

        return await app.RunJasperFxCommands(args);

    }
}
