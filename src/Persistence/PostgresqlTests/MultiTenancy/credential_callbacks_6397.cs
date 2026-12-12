using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport.NServiceBus;
using Wolverine.Tracking;

namespace PostgresqlTests.MultiTenancy;

/// <summary>
/// GH-6397. <c>ConfigureDataSource()</c> runs on every <see cref="NpgsqlDataSourceBuilder"/> Wolverine builds from a
/// connection string, the main store's and each tenant database's. The connection strings here carry no password,
/// and the callback supplies it with <see cref="NpgsqlDataSourceBuilder.UsePeriodicPasswordProvider"/>, so a data
/// source built without the callback cannot log in and the host fails to start.
/// </summary>
public class credential_callbacks_6397 : MultiTenancyContext
{
    private readonly ConcurrentDictionary<string, int> _builtFor = new();
    private int _passwordRequests;

    private static string withoutPassword(string connectionString)
    {
        return new NpgsqlConnectionStringBuilder(connectionString) { Password = null }.ConnectionString;
    }

    protected override void configureWolverine(WolverineOptions opts)
    {
        var password = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString).Password!;

        opts.PersistMessagesWithPostgresql(withoutPassword(Servers.PostgresConnectionString), "gh6397")
            .ConfigureDataSource(builder =>
            {
                _builtFor.AddOrUpdate(builder.ConnectionStringBuilder.Database!, 1, (_, count) => count + 1);

                builder.UsePeriodicPasswordProvider((_, _) =>
                {
                    Interlocked.Increment(ref _passwordRequests);
                    return ValueTask.FromResult(password);
                }, 5.Minutes(), 1.Seconds());
            })
            .RegisterStaticTenants(tenants =>
            {
                tenants.Register("red", withoutPassword(tenant1ConnectionString));
                tenants.Register("blue", withoutPassword(tenant2ConnectionString));
            });

        opts.Services.AddResourceSetupOnStartup();
    }

    [Fact]
    public async Task the_callback_builds_the_data_source_of_every_tenant_database()
    {
        var store = theHost.Services.GetRequiredService<IMessageStore>()
            .ShouldBeOfType<MultiTenantedMessageStore>();

        foreach (var tenantId in new[] { "red", "blue" })
        {
            var tenantStore = (await store.Source.FindAsync(tenantId)).As<PostgresqlMessageStore>();

            // Logs in only with the password the callback's provider supplies
            await using var conn = await tenantStore.NpgsqlDataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "select current_database()";
            (await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken))
                .ShouldBe(tenantStore.Describe().DatabaseName);
        }

        _builtFor.Keys.ShouldContain("db1");
        _builtFor.Keys.ShouldContain("db2");
        _builtFor.Keys.ShouldContain(Servers.PostgresDatabaseName);
        _passwordRequests.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task the_callback_builds_the_main_data_source()
    {
        var store = theHost.Services.GetRequiredService<IMessageStore>()
            .ShouldBeOfType<MultiTenantedMessageStore>();

        var main = store.Main.As<PostgresqlMessageStore>();

        // The saga storage opens its connections from the settings' data source, and from the bare connection
        // string, which has no password, when there is none
        main.Settings.DataSource.ShouldBeSameAs(main.NpgsqlDataSource);
        await using var conn = await main.NpgsqlDataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select current_database()";
        (await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken)).ShouldBe(Servers.PostgresDatabaseName);
    }
}

/// <summary>
/// GH-6397. The NServiceBus interop transport's resource database used to open a bare
/// <see cref="NpgsqlConnection"/> from the message store's connection string, which skipped the data source and so
/// the password provider. It now opens connections from the message store's data source.
/// </summary>
public class credential_callbacks_for_nservicebus_interop_6397
{
    [Fact]
    public async Task the_interop_resource_database_connects_through_the_message_store_data_source()
    {
        var password = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString).Password!;
        var connectionString =
            new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Password = null }.ConnectionString;

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithPostgresql(connectionString, "gh6397_nsb")
                    .ConfigureDataSource(builder =>
                        builder.UsePeriodicPasswordProvider((_, _) => ValueTask.FromResult(password), 5.Minutes(),
                            1.Seconds()));

                opts.UseNServiceBusPostgresqlInterop(autoProvision: true);
                opts.Discovery.DisableConventionalDiscovery();
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        await using var conn = NServiceBusPostgresqlTransportDatabase.BuildConnection(host.GetRuntime());
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        conn.State.ShouldBe(System.Data.ConnectionState.Open);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
