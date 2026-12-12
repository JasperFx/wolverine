using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace MartenTests.MultiTenancy;

/// <summary>
///     GH-6397. With a database per tenant, Wolverine builds the master message database's data source from
///     MainDatabaseConnectionString. ConfigureDataSource runs on that builder. The connection string here has no
///     password, so the host can't start unless the callback supplies one.
/// </summary>
public class master_database_credential_callback_6397
{
    private static async Task<string> tenantDatabaseAsync(string databaseName)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        if (!await conn.DatabaseExists(databaseName))
        {
            await new DatabaseSpecification().BuildDatabase(conn, databaseName);
        }

        return new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Database = databaseName }
            .ConnectionString;
    }

    [Fact]
    public async Task the_callback_builds_the_master_data_source()
    {
        var tenant1 = await tenantDatabaseAsync("tenant1");
        var password = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString).Password!;
        var withoutPassword = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Password = null }
            .ConnectionString;

        var configured = 0;
        var passwordRequests = 0;

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddMarten(m =>
                    {
                        m.DatabaseSchemaName = "mt6397";
                        m.MultiTenantedDatabases(tenancy => tenancy.AddSingleTenantDatabase(tenant1, "tenant1"));
                    })
                    .IntegrateWithWolverine(m =>
                    {
                        m.MessageStorageSchemaName = "control6397";
                        m.MainDatabaseConnectionString = withoutPassword;

                        #region sample_marten_master_database_credential_callback
                        m.ConfigureDataSource = builder =>
                        {
                            Interlocked.Increment(ref configured);
                            builder.UsePeriodicPasswordProvider((_, _) =>
                            {
                                Interlocked.Increment(ref passwordRequests);
                                return ValueTask.FromResult(password);
                            }, 5.Minutes(), 1.Seconds());
                        };
                        #endregion
                    });

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        configured.ShouldBe(1);
        passwordRequests.ShouldBeGreaterThan(0);

        var main = host.GetRuntime().Stores.MultiTenanted.Single().Main.ShouldBeOfType<PostgresqlMessageStore>();
        await using var conn = await main.NpgsqlDataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        conn.State.ShouldBe(System.Data.ConnectionState.Open);
    }
}
