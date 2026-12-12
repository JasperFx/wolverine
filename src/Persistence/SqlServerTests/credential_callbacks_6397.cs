using System.Collections.Concurrent;
using System.Security;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Weasel.SqlServer;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Sagas;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Internals;
using Wolverine.SqlServer.Persistence;
using Wolverine.SqlServer.Transport;
using Wolverine.SqlServer.Util;
using Wolverine.Tracking;
using SqlServerTests.MultiTenancy;

namespace SqlServerTests;

/// <summary>
/// GH-6397. <c>ConfigureConnections()</c> runs on every <see cref="SqlConnection"/> Wolverine creates from a
/// connection string. These tests give Wolverine connection strings with no user or password, and the callback
/// supplies the login as a <see cref="SqlCredential"/>, the way an application sets
/// <see cref="SqlConnection.AccessTokenCallback"/>. A connection that skips the callback cannot log in, so the
/// host fails to start or the message never arrives.
/// </summary>
internal static class SqlServerCredentials6397
{
    public static string WithoutLogin(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        builder.Remove("User ID");
        builder.Remove("Password");
        return builder.ConnectionString;
    }

    public static SqlCredential Credential()
    {
        var builder = new SqlConnectionStringBuilder(Servers.SqlServerConnectionString);
        var password = new SecureString();
        foreach (var c in builder.Password) password.AppendChar(c);
        password.MakeReadOnly();

        return new SqlCredential(builder.UserID, password);
    }
}

public class credential_callbacks_6397 : IAsyncLifetime
{
    private const string SchemaName = "gh6397";
    private const string QueueName = "gh6397";

    private readonly SqlCredential _credential = SqlServerCredentials6397.Credential();
    private int _callbackCount;

    public async ValueTask InitializeAsync()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(SchemaName);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void configure(SqlConnection connection)
    {
        Interlocked.Increment(ref _callbackCount);
        connection.Credential = _credential;
    }

    [Fact]
    public async Task the_callback_runs_for_the_message_store_and_the_database_queues()
    {
        var connectionString = SqlServerCredentials6397.WithoutLogin(Servers.SqlServerConnectionString);

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6397Handler));

                opts.PersistMessagesWithSqlServer(connectionString, SchemaName)
                    .ConfigureConnections(configure)
                    .EnableMessageTransport(transport => transport.AutoProvision());

                opts.PublishMessage<Gh6397Message>().ToSqlServerQueue(QueueName);
                opts.ListenToSqlServerQueue(QueueName);
            }).StartAsync(TestContext.Current.CancellationToken);

        var message = new Gh6397Message(Guid.NewGuid());

        var tracked = await host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(30.Seconds())
            .ExecuteAndWaitAsync(_ => host.MessageBus().SendAsync(message));

        tracked.Received.SingleMessage<Gh6397Message>().ShouldBe(message);
        _callbackCount.ShouldBeGreaterThan(0);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task the_callback_runs_when_configured_through_UseSqlServerPersistenceAndTransport()
    {
        var connectionString = SqlServerCredentials6397.WithoutLogin(Servers.SqlServerConnectionString);

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6397Handler));

                opts.UseSqlServerPersistenceAndTransport(connectionString, SchemaName)
                    .ConfigureConnections(configure)
                    .AutoProvision();

                opts.PublishMessage<Gh6397Message>().ToSqlServerQueue(QueueName);
                opts.ListenToSqlServerQueue(QueueName);
            }).StartAsync(TestContext.Current.CancellationToken);

        var message = new Gh6397Message(Guid.NewGuid());

        var tracked = await host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(30.Seconds())
            .ExecuteAndWaitAsync(_ => host.MessageBus().SendAsync(message));

        tracked.Received.SingleMessage<Gh6397Message>().ShouldBe(message);
        _callbackCount.ShouldBeGreaterThan(0);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    // The queue fence and the saga storage open their own connections outside the paths the host tests reach
    private DatabaseSettings settingsWithCallback()
    {
        return new DatabaseSettings
        {
            ConnectionString = SqlServerCredentials6397.WithoutLogin(Servers.SqlServerConnectionString),
            SchemaName = SchemaName,
            ConfigureConnection = SqlServerConnections.Wrap(configure)
        };
    }

    [Fact]
    public async Task the_callback_runs_for_the_exclusive_queue_fence()
    {
        var settings = settingsWithCallback();
        var queue = new SqlServerTransport(settings).Queues["gh6397_fenced"];

        await using var fence = new SqlServerQueueFence(queue, settings, NullLogger.Instance, 5.Seconds());

        var connection = await fence.EnterAsync(TestContext.Current.CancellationToken);
        connection.ShouldNotBeNull();
        await fence.ExitAsync(null);

        _callbackCount.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task the_callback_runs_for_the_saga_storage()
    {
        var settings = settingsWithCallback();
        var schema = new DatabaseSagaSchema<Guid, Gh6397Saga>(
            new SagaTableDefinition(typeof(Gh6397Saga), "gh6397_sagas"), settings);

        // The load runs on the caller's transaction, but first creates the saga table on a connection of its own
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var tx = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);

        (await schema.LoadAsync(Guid.NewGuid(), tx, TestContext.Current.CancellationToken)).ShouldBeNull();
        await tx.RollbackAsync(TestContext.Current.CancellationToken);

        _callbackCount.ShouldBeGreaterThan(0);
    }
}

public class credential_callbacks_for_tenant_databases_6397 : MultiTenancyContext
{
    private const string SchemaName = "gh6397_tenants";

    private readonly SqlCredential _credential = SqlServerCredentials6397.Credential();
    private readonly ConcurrentDictionary<string, int> _databases = new();

    protected override void configureWolverine(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlServer(SqlServerCredentials6397.WithoutLogin(Servers.SqlServerConnectionString),
                SchemaName)
            .ConfigureConnections(connection =>
            {
                var database = new SqlConnectionStringBuilder(connection.ConnectionString).InitialCatalog;
                _databases.AddOrUpdate(database, 1, (_, count) => count + 1);
                connection.Credential = _credential;
            })
            .RegisterStaticTenants(tenants =>
            {
                tenants.Register("red", SqlServerCredentials6397.WithoutLogin(tenant1ConnectionString));
                tenants.Register("blue", SqlServerCredentials6397.WithoutLogin(tenant2ConnectionString));
            });

        opts.Services.AddResourceSetupOnStartup();
    }

    [Fact]
    public async Task the_callback_runs_for_every_tenant_database()
    {
        var store = theHost.Services.GetRequiredService<IMessageStore>()
            .ShouldBeOfType<MultiTenantedMessageStore>();

        foreach (var tenantId in new[] { "red", "blue" })
        {
            var tenantStore = (await store.Source.FindAsync(tenantId)).As<SqlServerMessageStore>();

            // Opens a connection through the tenant store, which cannot log in without the callback
            var tables = await tenantStore.SchemaTables(TestContext.Current.CancellationToken);
            tables.ShouldNotBeEmpty();
        }

        _databases.Keys.ShouldContain(new SqlConnectionStringBuilder(tenant1ConnectionString).InitialCatalog);
        _databases.Keys.ShouldContain(new SqlConnectionStringBuilder(tenant2ConnectionString).InitialCatalog);
        _databases.Keys.ShouldContain(Servers.SqlServerDatabaseName);
    }
}

public record Gh6397Message(Guid Id);

public class Gh6397Saga : Saga
{
    public Guid Id { get; set; }
}

public static class Gh6397Handler
{
    public static void Handle(Gh6397Message message)
    {
        // Nothing to do, the test only watches for the receipt
    }
}
