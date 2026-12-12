using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Oracle.ManagedDataAccess.Client;
using Shouldly;
using Wolverine;
using Wolverine.Oracle;
using Wolverine.Oracle.Internals;
using Wolverine.Oracle.Transport;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Sagas;
using Wolverine.Tracking;

namespace OracleTests;

/// <summary>
/// GH-6397. <c>ConfigureDataSource()</c> runs on every <see cref="OracleDataSourceBuilder"/> Wolverine builds from a
/// connection string, the main store's and each tenant database's, and Wolverine opens its connections from the
/// ODP.NET data source that builder makes. The connection strings here carry no password, and the callback
/// supplies it with <see cref="OracleDataSourceBuilder.UsePassword(string)"/>. A connection opened without the
/// callback cannot log in, so the host fails to start or the message never arrives.
/// </summary>
[Collection("oracle")]
public class credential_callbacks_6397 : IAsyncLifetime
{
    private const string QueueName = "gh6397";

    private readonly ConcurrentBag<string> _builtFor = new();
    private IHost _host = null!;

    private static string withoutPassword(string connectionString)
    {
        var builder = new OracleConnectionStringBuilder(connectionString);
        builder.Remove("Password");
        return builder.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        var password = new OracleConnectionStringBuilder(Servers.OracleConnectionString).Password;
        var connectionString = withoutPassword(Servers.OracleConnectionString);

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // There is one Oracle database to test against, so the tenants share it
                opts.PersistMessagesWithOracle(connectionString, "WOLVERINE")
                    .ConfigureDataSource(builder =>
                    {
                        _builtFor.Add(builder.ConnectionString);
                        builder.UsePassword(password);
                    })
                    .RegisterStaticTenants(tenants =>
                    {
                        tenants.Register("red", connectionString);
                        tenants.Register("blue", connectionString);
                    })
                    .EnableMessageTransport(x => x.AutoProvision());

                opts.PublishMessage<Gh6397OracleMessage>().ToOracleQueue(QueueName);
                opts.ListenToOracleQueue(QueueName).PollingInterval(100.Milliseconds());

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6397OracleHandler));
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task the_callback_runs_for_the_message_store_and_the_database_queues()
    {
        var message = new Gh6397OracleMessage(Guid.NewGuid());

        var tracked = await _host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(30.Seconds())
            .ExecuteAndWaitAsync(_ => _host.MessageBus().SendAsync(message));

        tracked.Received.SingleMessage<Gh6397OracleMessage>().ShouldBe(message);
        _builtFor.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task the_callback_builds_the_data_source_of_every_tenant_database()
    {
        var stores = _host.GetRuntime().Stores.Main.As<MultiTenantedMessageStore>();

        foreach (var tenantId in new[] { "red", "blue" })
        {
            var tenantStore = (await stores.Source.FindAsync(tenantId)).As<OracleMessageStore>();

            // Logs in only with the password the callback supplies
            await using var conn = await tenantStore.OracleDataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "select 1 from dual";
            Convert.ToInt32(await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
        }

        // The main store plus one data source per tenant store
        _builtFor.Count.ShouldBeGreaterThanOrEqualTo(3);
    }
}

/// <summary>
/// GH-6397. The queue fence and the saga storage open their own connections, outside the paths the host tests reach
/// </summary>
[Collection("oracle")]
public class credential_callbacks_for_the_fence_and_sagas_6397
{
    private int _callbackCount;

    private OracleDataSource dataSourceWithCallback()
    {
        var password = new OracleConnectionStringBuilder(Servers.OracleConnectionString).Password;
        var builder = new OracleConnectionStringBuilder(Servers.OracleConnectionString);
        builder.Remove("Password");

        return new OracleDataSource(builder.ConnectionString, b =>
        {
            Interlocked.Increment(ref _callbackCount);
            b.UsePassword(password);
        });
    }

    [Fact]
    public async Task the_callback_applies_to_the_exclusive_queue_fence()
    {
        var queue = new OracleTransport().Queues["gh6397_fenced"];

        await using var fence = new OracleQueueFence(queue, dataSourceWithCallback(), NullLogger.Instance, 5.Seconds());

        var connection = await fence.EnterAsync(TestContext.Current.CancellationToken);
        connection.ShouldNotBeNull();
        await fence.ExitAsync(null);

        _callbackCount.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task the_callback_applies_to_the_saga_storage()
    {
        var builder = new OracleConnectionStringBuilder(Servers.OracleConnectionString);
        builder.Remove("Password");

        var settings = new DatabaseSettings
        {
            ConnectionString = builder.ConnectionString,
            SchemaName = "WOLVERINE",
            DataSource = dataSourceWithCallback()
        };

        var schema = new OracleSagaSchema<Gh6397OracleSaga, Guid>(
            new SagaTableDefinition(typeof(Gh6397OracleSaga), "gh6397_sagas"), settings);

        await schema.EnsureStorageExistsAsync(TestContext.Current.CancellationToken);

        _callbackCount.ShouldBeGreaterThan(0);
    }
}

public class Gh6397OracleSaga : Saga
{
    public Guid Id { get; set; }
}

public record Gh6397OracleMessage(Guid Id);

public static class Gh6397OracleHandler
{
    public static void Handle(Gh6397OracleMessage message)
    {
        // Nothing to do, the test only watches for the receipt
    }
}
