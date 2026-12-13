using System.Security;
using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Polecat;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Polecat;
using Wolverine.SqlServer.Persistence;
using Wolverine.Tracking;

namespace PolecatTests;

/// <summary>
///     GH-6474. A Polecat store configured with <c>ConfigureConnections()</c> (Polecat 6.1, polecat#1206) applies that
///     callback to the connections Wolverine's message stores open, too, main store and tenant databases alike. Like the
///     GH-6397 tests for Wolverine.SqlServer, the connection strings carry no user or password, and the callback supplies
///     the login, the way an application sets <c>SqlConnection.AccessTokenCallback</c>. A message store connection that
///     skipped the callback could not log in, so the host would fail to start or the connectivity check would throw.
/// </summary>
public class credential_callbacks_6474
{
    private readonly SqlCredential _credential = credential();
    private int _callbackCount;

    private static SqlCredential credential()
    {
        var builder = new SqlConnectionStringBuilder(Servers.SqlServerConnectionString);
        var password = new SecureString();
        foreach (var c in builder.Password) password.AppendChar(c);
        password.MakeReadOnly();

        return new SqlCredential(builder.UserID, password);
    }

    private static string withoutLogin(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        builder.Remove("User ID");
        builder.Remove("Password");
        return builder.ConnectionString;
    }

    private void configure(SqlConnection connection)
    {
        Interlocked.Increment(ref _callbackCount);
        connection.Credential = _credential;
    }

    private static async Task checkEveryMessageStoreAsync(IHost host, int expectedStores)
    {
        var stores = await host.GetRuntime().Stores.FindAllAsync();
        stores.Count.ShouldBe(expectedStores);

        foreach (var store in stores)
        {
            store.ShouldBeOfType<SqlServerMessageStore>();
            await store.Admin.CheckConnectivityAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task the_callback_runs_on_the_main_message_store()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery();

                opts.Services.AddPolecat(m =>
                    {
                        m.ConnectionString = withoutLogin(Servers.SqlServerConnectionString);
                        m.DatabaseSchemaName = "gh6474";
                        m.ConfigureConnections(configure);
                    })
                    .IntegrateWithWolverine();

                // Builds the message store's tables at startup, through the message store's own connections
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        await checkEveryMessageStoreAsync(host, 1);
        _callbackCount.ShouldBeGreaterThan(0);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task the_callback_runs_on_the_master_and_every_tenant_message_store()
    {
        string tenant1;
        string tenant2;
        await using (var conn = new SqlConnection(Servers.SqlServerConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            tenant1 = withoutLogin(await createDatabaseIfNotExistsAsync(conn, "gh6474_t1"));
            tenant2 = withoutLogin(await createDatabaseIfNotExistsAsync(conn, "gh6474_t2"));
        }

        var main = withoutLogin(Servers.SqlServerConnectionString);

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery();

                opts.Services.AddPolecat(m =>
                    {
                        m.ConnectionString = main;
                        m.DatabaseSchemaName = "gh6474_mt";
                        m.ConfigureConnections(configure);
                        m.MultiTenantedDatabases(tenancy =>
                        {
                            tenancy.AddTenant("tenant1", tenant1);
                            tenancy.AddTenant("tenant2", tenant2);
                        });
                    })
                    .UseLightweightSessions()
                    .IntegrateWithWolverine(x => x.MainDatabaseConnectionString = main);

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        // The master store and one store per tenant database, every one of them logging in through the callback
        await checkEveryMessageStoreAsync(host, 3);
        _callbackCount.ShouldBeGreaterThan(0);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<string> createDatabaseIfNotExistsAsync(SqlConnection conn, string databaseName)
    {
        await using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT DB_ID(@name)";
            check.Parameters.AddWithValue("@name", databaseName);
            var exists = await check.ExecuteScalarAsync();
            if (exists is null || exists == DBNull.Value)
            {
                await using var create = conn.CreateCommand();
                create.CommandText = $"CREATE DATABASE [{databaseName}]";
                await create.ExecuteNonQueryAsync();
            }
        }

        var builder = new SqlConnectionStringBuilder(Servers.SqlServerConnectionString) { InitialCatalog = databaseName };
        return builder.ConnectionString;
    }
}
