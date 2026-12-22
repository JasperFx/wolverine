using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace PostgresqlTests.MultiTenancy;

/// <summary>
/// GH-6886. With a database per tenant, a handler's SQL transaction is opened on the tenant's own database: the work,
/// the "handled" mark of the tenant's inbox row and the outgoing messages all land there, and nowhere else
/// </summary>
public class sql_transactions_per_tenant_database_6886 : MultiTenancyContext
{
    internal const string Table = "sql_tx_tenant_items_6886";

    protected override void configureWolverine(WolverineOptions opts)
    {
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "sql_tx_tenants_6886")
            .RegisterStaticTenants(tenants =>
            {
                tenants.Register("red", tenant1ConnectionString);
                tenants.Register("blue", tenant2ConnectionString);
            });

        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Policies.UseDurableLocalQueues();
        opts.Policies.AutoApplySqlTransactions();

        opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqlTxTenantItemHandler));
        opts.Services.AddResourceSetupOnStartup();
    }

    protected override async Task onStartup()
    {
        await theHost.ResetResourceState();

        foreach (var connectionString in new[] { Servers.PostgresConnectionString, tenant1ConnectionString, tenant2ConnectionString })
        {
            await executeAsync(connectionString,
                $"create table if not exists {Table} (id uuid primary key, tenant text); delete from {Table};");
        }
    }

    [Fact]
    public async Task the_work_lands_in_the_tenants_own_database_with_its_handled_mark()
    {
        var red = Guid.NewGuid();
        var blue = Guid.NewGuid();

        var tracked = await theHost.TrackActivity().Timeout(30.Seconds()).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await theHost.MessageBus().PublishAsync(new SqlTxTenantItem(red), new DeliveryOptions { TenantId = "red" });
            await theHost.MessageBus().PublishAsync(new SqlTxTenantItem(blue), new DeliveryOptions { TenantId = "blue" });
        }));

        (await idsInAsync(tenant1ConnectionString)).ShouldBe([red]);
        (await idsInAsync(tenant2ConnectionString)).ShouldBe([blue]);
        (await idsInAsync(Servers.PostgresConnectionString)).ShouldBeEmpty();

        // Each tenant's inbox row was marked handled in its own database
        var stores = (MultiTenantedMessageStore)theHost.GetRuntime().Storage;
        foreach (var (tenantId, id) in new[] { ("red", red), ("blue", blue) })
        {
            var envelope = tracked.Executed.Envelopes().Single(x => x.Message is SqlTxTenantItem item && item.Id == id);
            var database = await stores.GetDatabaseAsync(tenantId);
            var incoming = await database.Admin.AllIncomingAsync();
            incoming.Single(x => x.Id == envelope.Id).Status.ShouldBe(EnvelopeStatus.Handled);
        }
    }

    private static async Task<Guid[]> idsInAsync(string connectionString)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"select id from {Table}", conn);
        await using var reader = await cmd.ExecuteReaderAsync();

        var ids = new List<Guid>();
        while (await reader.ReadAsync()) ids.Add(reader.GetGuid(0));
        return ids.ToArray();
    }

    private static async Task executeAsync(string connectionString, string sql)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }
}

/// <summary>
/// GH-6886. With one message database shared by every tenant, the handler's SQL transaction is on that database and
/// the handler reads the tenant from the message context
/// </summary>
public class sql_transactions_with_a_shared_tenant_database_6886 : IAsyncLifetime
{
    private const string Schema = "sql_tx_shared_tenants_6886";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(Schema);
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);
                opts.Policies.UseDurableLocalQueues();
                opts.Policies.AutoApplySqlTransactions();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqlTxTenantItemHandler));
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                $"create table if not exists {sql_transactions_per_tenant_database_6886.Table} (id uuid primary key, tenant text)",
                conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task every_tenant_writes_to_the_one_database_with_its_tenant_id()
    {
        var red = Guid.NewGuid();
        var blue = Guid.NewGuid();

        await _host.TrackActivity().Timeout(30.Seconds()).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await _host.MessageBus().PublishAsync(new SqlTxTenantItem(red), new DeliveryOptions { TenantId = "red" });
            await _host.MessageBus().PublishAsync(new SqlTxTenantItem(blue), new DeliveryOptions { TenantId = "blue" });
        }));

        var token = TestContext.Current.CancellationToken;
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(token);
        await using var cmd = new NpgsqlCommand(
            $"select tenant from {sql_transactions_per_tenant_database_6886.Table} where id = any($1)", conn);
        cmd.Parameters.AddWithValue(new[] { red, blue });
        await using var reader = await cmd.ExecuteReaderAsync(token);

        var tenants = new List<string>();
        while (await reader.ReadAsync(token)) tenants.Add(reader.GetString(0));
        tenants.OrderBy(x => x).ShouldBe(["blue", "red"]);
    }
}

public record SqlTxTenantItem(Guid Id);

public static class SqlTxTenantItemHandler
{
    // With a database per tenant, the connection is to the tenant's database
    public static async Task Handle(SqlTxTenantItem message, NpgsqlConnection connection,
        NpgsqlTransaction transaction, IMessageContext context)
    {
        await using var insert = new NpgsqlCommand(
            $"insert into {sql_transactions_per_tenant_database_6886.Table} (id, tenant) values ($1, $2)", connection,
            transaction);
        insert.Parameters.AddWithValue(message.Id);
        insert.Parameters.AddWithValue(context.TenantId ?? "none");
        await insert.ExecuteNonQueryAsync();
    }
}
