using IntegrationTests;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;
using Wolverine.Util;

namespace PostgresqlTests.Transactions;

/// <summary>
/// GH-6886. Middleware that uses the SQL transaction joins it however late it was added: by a policy registered after
/// AutoApplySqlTransactions(), or by the handler type's own Before/After methods. Its After methods run before the
/// commit
/// </summary>
public class sql_transactions_with_late_middleware_6886 : IAsyncLifetime
{
    internal const string Schema = "sql_tx_late_6886";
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

                // Registered after AutoApplySqlTransactions(), and the only thing on its chain that uses SQL
                opts.Policies.Add(new SqlTxAuditPolicy());

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(SqlTxAuditedHandler))
                    .IncludeType(typeof(SqlTxImpliedMiddlewareHandler));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await executeAsync($"""
            create table {Schema}.writes (what text not null, tx bigint not null);

            create function {Schema}.write_down() returns trigger language plpgsql as $$
            begin
                insert into {Schema}.writes values ('handled', txid_current());
                return null;
            end $$;

            create trigger handled after insert or update on {Schema}.wolverine_incoming_envelopes
                for each row when (new.status = 'Handled') execute function {Schema}.write_down();
            """);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task middleware_a_later_policy_added_joins_the_transaction()
    {
        await publishAndWaitAsync(new SqlTxAudited());

        var writes = await readWritesAsync();
        writes.Select(x => x.What).OrderBy(x => x).ShouldBe(["after", "before", "handled"]);
        writes.Select(x => x.Transaction).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task the_handler_types_own_after_method_runs_before_the_commit()
    {
        await publishAndWaitAsync(new SqlTxWithImpliedMiddleware());

        var writes = await readWritesAsync();
        writes.Select(x => x.What).OrderBy(x => x).ShouldBe(["after", "handled", "handler"]);
        writes.Select(x => x.Transaction).Distinct().Count().ShouldBe(1);
    }

    private Task<ITrackedSession> publishAndWaitAsync(object message)
    {
        return _host.TrackActivity()
            .Timeout(30.Seconds())
            .ExecuteAndWaitAsync(_ => _host.MessageBus().PublishAsync(message).AsTask());
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<List<(string What, long Transaction)>> readWritesAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"select what, tx from {Schema}.writes", conn);
        await using var reader = await cmd.ExecuteReaderAsync();

        var writes = new List<(string, long)>();
        while (await reader.ReadAsync())
        {
            writes.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        return writes;
    }

    internal static async Task WriteDownAsync(string what, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var insert = new NpgsqlCommand(
            $"insert into {Schema}.writes values ($1, txid_current())", connection, transaction);
        insert.Parameters.AddWithValue(what);
        await insert.ExecuteNonQueryAsync();
    }
}

public record SqlTxAudited;

public static class SqlTxAuditedHandler
{
    // Takes no connection or transaction itself
    public static void Handle(SqlTxAudited message)
    {
    }
}

public static class SqlTxAuditMiddleware
{
    public static Task BeforeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction) =>
        sql_transactions_with_late_middleware_6886.WriteDownAsync("before", connection, transaction);

    public static Task AfterAsync(NpgsqlConnection connection, NpgsqlTransaction transaction) =>
        sql_transactions_with_late_middleware_6886.WriteDownAsync("after", connection, transaction);
}

public class SqlTxAuditPolicy : IHandlerPolicy
{
    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains.Where(x => x.MessageType == typeof(SqlTxAudited)))
        {
            chain.Middleware.Add(new MethodCall(typeof(SqlTxAuditMiddleware), nameof(SqlTxAuditMiddleware.BeforeAsync)));
            chain.Postprocessors.Add(new MethodCall(typeof(SqlTxAuditMiddleware), nameof(SqlTxAuditMiddleware.AfterAsync)));
        }
    }
}

public record SqlTxWithImpliedMiddleware;

public class SqlTxImpliedMiddlewareHandler
{
    public Task Handle(SqlTxWithImpliedMiddleware message, NpgsqlConnection connection, NpgsqlTransaction transaction) =>
        sql_transactions_with_late_middleware_6886.WriteDownAsync("handler", connection, transaction);

    public Task AfterAsync(NpgsqlConnection connection, NpgsqlTransaction transaction) =>
        sql_transactions_with_late_middleware_6886.WriteDownAsync("after", connection, transaction);
}
