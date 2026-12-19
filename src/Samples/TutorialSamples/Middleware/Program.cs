using AppWithMiddleware;
using JasperFx.Core;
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
using Wolverine.FluentValidation;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine;

namespace AppWithMiddleware;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public class Program
{
    public static async Task<int> RunAsync(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        var connectionString = builder.Configuration.GetConnectionString("postgres")
                               ?? throw new InvalidOperationException("No ConnectionStrings:postgres configured");

        builder.Services.AddMarten(opts =>
            {
                opts.Connection(connectionString);
                opts.DatabaseSchemaName = "accounts";

                // Create the app_with_middleware database itself if it isn't there yet
                opts.CreateDatabasesForTenants(c =>
                    c.MaintenanceDatabase(new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString)
                        .ForTenant()
                        .CheckAgainstPgDatabase());
            })
            // This is the Wolverine integration for the outbox/inbox,
            // transactional middleware, and scheduled messages
            .IntegrateWithWolverine()

            // Build Marten's and Wolverine's tables when the application starts
            .ApplyAllDatabaseChangesOnStartup();

        ConfigureWolverine(builder);

        builder.Services.AddWolverineHttp();

        var app = builder.Build();

        // Accounts/AccountEndpoints.cs, plus two routes that hand the request
        // body straight to Wolverine as a message
        app.MapWolverineEndpoints(opts =>
        {
            opts.SendMessage<CreditAccount>("/accounts/credit");
            opts.SendMessage<DebitAccount>("/accounts/debit");
        });

        // JasperFx's command line: `dotnet run -- describe`, `codegen preview` and the rest
        return await app.RunJasperFxCommands(args);

    }

    public static void ConfigureWolverine(WebApplicationBuilder builder)
    {
        builder.Host.UseWolverine(opts =>
        {
            #region sample_registering_middleware_by_message_type
            // Inside of UseWolverine(opts => { ... })

            // This middleware should be applied to all handlers where the
            // command type implements the IAccountCommand interface that is the
            // "detected" message type of the middleware
            opts.Policies.ForMessagesOfType<IAccountCommand>().AddMiddleware(typeof(AccountLookupMiddleware));

            // Every handler that touches Marten runs in a Marten transaction,
            // with Wolverine's outbox, and without a [Transactional] attribute
            opts.Policies.AutoApplyTransactions();
            #endregion

            opts.UseFluentValidation();

            // Explicit routing for the AccountUpdated
            // message handling. This has precedence over conventional routing
            opts.PublishMessage<AccountUpdated>()
                .ToLocalQueue("signalr")

                // Throw the message away if it's not successfully
                // delivered within 10 seconds
                .DeliverWithin(10.Seconds())

                // Not durable
                .BufferedInMemory();
        });
    }
}
