using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;

namespace MultiTenantedTodoService;

// Creates each database named by these connection strings if it doesn't exist yet. Program.cs
// puts this hosted service first, so it runs before anything else touches a database.
//
// Two reasons it's needed:
//
// 1. Wolverine's main database (ConnectionStrings:postgres) isn't a Marten tenant, so Marten's
//    CreateDatabasesForTenants() never creates it.
// 2. CreateDatabasesForTenants() runs when Marten starts, but AddResourceSetupOnStartup() puts its
//    own hosted service first, and that one sets up Marten's and Wolverine's tables in the tenant
//    databases before Marten has created them: https://github.com/JasperFx/marten/issues/6229
//    Once that's fixed, CreateDatabasesForTenants() covers the tenant databases on its own.
public class CreateDatabases(string[] connectionStrings) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var connectionString in connectionStrings)
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            var databaseName = builder.Database!;
            builder.Database = "postgres";

            await using var conn = new NpgsqlConnection(builder.ConnectionString);
            await conn.OpenAsync(cancellationToken);

            if (!await conn.DatabaseExists(databaseName, cancellationToken))
            {
                await new DatabaseSpecification().BuildDatabase(conn, databaseName, cancellationToken);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
