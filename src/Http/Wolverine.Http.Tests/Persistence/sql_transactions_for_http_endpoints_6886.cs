using Alba;
using IntegrationTests;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Tracking;
using Wolverine.Util;

namespace Wolverine.Http.Tests.Persistence;

/// <summary>
/// GH-6886. With AutoApplySqlTransactions(), an HTTP endpoint that writes with plain ADO.NET -- through a side effect,
/// or by taking the connection and transaction itself -- commits its work and the messages it publishes in one
/// transaction on Wolverine's message database, and its OpenAPI description is unchanged
/// </summary>
public class sql_transactions_for_http_endpoints_6886 : IAsyncLifetime
{
    internal const string Schema = "sql_tx_http_6886";
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(Schema);
        }

        // Pinned, so a failing endpoint behaves the same here and on CI, which runs with ASPNETCORE_ENVIRONMENT set to
        // Development: there the developer exception page turns the exception into a 500, while without it the
        // TestServer hands the exception back to the scenario
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development"
        });

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.ApplicationAssembly = typeof(sql_transactions_for_http_endpoints_6886).Assembly;
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);
            opts.Policies.UseDurableLocalQueues();

            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqlTxWidgetCreated6886Handler));

            // Message handlers and HTTP endpoints alike
            opts.Policies.AutoApplySqlTransactions();
        });

        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddWolverineHttp();

        _host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not a GH-6886 endpoint", type => !isEndpoint(type));
                q.Includes.WithCondition("A GH-6886 endpoint", isEndpoint);
            });
        }));

        await executeAsync($"""
            create schema if not exists {Schema};
            create table {Schema}.widgets (id uuid primary key, name text not null);
            create table {Schema}.writes (what text not null, tx bigint not null);

            create function {Schema}.write_down() returns trigger language plpgsql as $$
            begin
                insert into {Schema}.writes values (tg_argv[0], txid_current());
                return null;
            end $$;

            create trigger widget after insert on {Schema}.widgets
                for each row execute function {Schema}.write_down('widget');
            create trigger sent after insert on {Schema}.wolverine_incoming_envelopes
                for each row when (new.message_type = '{typeof(SqlTxWidgetCreated6886).ToMessageTypeName()}')
                execute function {Schema}.write_down('sent');
            """);
    }

    private static bool isEndpoint(Type type)
    {
        return type == typeof(SqlTxCreateWidgetEndpoint) || type == typeof(SqlTxFailingWidgetEndpoint6886);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task the_side_effect_and_the_published_message_commit_in_one_transaction()
    {
        var id = Guid.NewGuid();

        var tracked = await _host.TrackActivity()
            .Timeout(30.Seconds())
            .ExecuteAndWaitAsync(_ => _host.Scenario(x =>
            {
                x.Post.Json(new SqlTxCreateWidget(id, "Sprocket")).ToUrl("/gh-6886/widgets");
                x.StatusCodeShouldBe(201);
            }));

        tracked.Executed.SingleMessage<SqlTxWidgetCreated6886>().Id.ShouldBe(id);

        var writes = await readWritesAsync();
        writes.Select(x => x.What).OrderBy(x => x).ShouldBe(["sent", "widget"]);
        writes.Select(x => x.Transaction).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task an_endpoint_that_fails_after_writing_leaves_nothing_behind()
    {
        var id = Guid.NewGuid();

        // The endpoint throws after its SQL ran; the developer exception page answers 500
        await _host.Scenario(x =>
        {
            x.Post.Url($"/gh-6886/widgets/{id}/fail");
            x.StatusCodeShouldBe(500);
        });

        (await readWritesAsync()).ShouldBeEmpty();
        (await countAsync("widgets")).ShouldBe(0);
    }

    [Fact]
    public void the_connection_and_transaction_are_not_described_in_openapi()
    {
        var create = describe("gh-6886/widgets");
        create.ParameterDescriptions.Select(x => x.Type).ShouldBe([typeof(SqlTxCreateWidget)]);
        create.SupportedRequestFormats.ShouldContain(x => x.MediaType == "application/json");
        create.SupportedResponseTypes.ShouldContain(x => x.StatusCode == 201);

        // A concrete NpgsqlConnection is not mistaken for the request body of an endpoint that has none
        var fail = describe("gh-6886/widgets/{id}/fail");
        fail.ParameterDescriptions.Select(x => x.Name).ShouldBe(["id"]);
        fail.SupportedRequestFormats.ShouldBeEmpty();
    }

    private ApiDescription describe(string route)
    {
        return _host.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(x => x.Items)
            .Single(x => x.RelativePath == route);
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> countAsync(string table)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"select count(*) from {Schema}.{table}", conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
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
}

public record SqlTxCreateWidget(Guid Id, string Name);

public record SqlTxWidgetCreated6886(Guid Id);

#region sample_http_endpoint_with_a_sql_transaction

public static class SqlTxCreateWidgetEndpoint
{
    // A pure function: the SQL is a side effect, and Wolverine commits it together with the
    // WidgetCreated message in one transaction before the response goes out
    [WolverinePost("/gh-6886/widgets")]
    public static (CreationResponse<Guid>, InsertWidget, SqlTxWidgetCreated6886) Post(SqlTxCreateWidget command)
    {
        return (
            new CreationResponse<Guid>($"/gh-6886/widgets/{command.Id}", command.Id),
            new InsertWidget(command.Id, command.Name),
            new SqlTxWidgetCreated6886(command.Id)
        );
    }
}

public record InsertWidget(Guid Id, string Name) : ISideEffect
{
    // Wolverine hands the side effect the connection and transaction it opened
    public async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var insert = new NpgsqlCommand(
            "insert into sql_tx_http_6886.widgets (id, name) values ($1, $2)", connection, transaction);
        insert.Parameters.AddWithValue(Id);
        insert.Parameters.AddWithValue(Name);
        await insert.ExecuteNonQueryAsync();
    }
}

#endregion

public static class SqlTxFailingWidgetEndpoint6886
{
    // The endpoint can take the connection and transaction itself too
    [WolverinePost("/gh-6886/widgets/{id}/fail")]
    public static async Task Post(Guid id, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await new InsertWidget(id, "Doomed").ExecuteAsync(connection, transaction);
        throw new InvalidOperationException("The endpoint fails after its insert");
    }
}

public static class SqlTxWidgetCreated6886Handler
{
    public static void Handle(SqlTxWidgetCreated6886 message)
    {
    }
}

/// <summary>
/// GH-6886. An IHttpPolicy runs after the SQL transaction was placed. An After method it adds that uses the
/// transaction still runs before the commit
/// </summary>
public class sql_transaction_with_an_after_method_from_an_http_policy_6886 : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.ApplicationAssembly = typeof(sql_transactions_for_http_endpoints_6886).Assembly;
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString,
                sql_transactions_for_http_endpoints_6886.Schema);
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();

        _host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the endpoint", type => type != typeof(SqlTxLateAfterEndpoint6886));
                q.Includes.WithCondition("The endpoint", type => type == typeof(SqlTxLateAfterEndpoint6886));
            });

            opts.AddPolicy<SqlTxLateAfterPolicy6886>();
        }));

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"create table if not exists {sql_transactions_for_http_endpoints_6886.Schema}.late_after (id uuid primary key)",
            conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task the_after_method_writes_in_the_transaction_before_the_commit()
    {
        var id = Guid.NewGuid();

        var result = await _host.Scenario(x =>
        {
            x.Post.Url($"/gh-6886/late-after/{id}");
            x.IgnoreStatusCode();
        });

        result.Context.Response.StatusCode.ShouldBeLessThan(300);

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = new NpgsqlCommand(
            $"select count(*) from {sql_transactions_for_http_endpoints_6886.Schema}.late_after where id = $1", conn);
        cmd.Parameters.AddWithValue(id);
        ((long)(await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken))!).ShouldBe(1);
    }
}

public static class SqlTxLateAfterEndpoint6886
{
    [SqlTransaction]
    [WolverinePost("/gh-6886/late-after/{id}")]
    public static void Post(Guid id, NpgsqlConnection connection)
    {
    }
}

public static class SqlTxLateAfter6886
{
    public static async Task AfterAsync(Guid id, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var insert = new NpgsqlCommand(
            $"insert into {sql_transactions_for_http_endpoints_6886.Schema}.late_after (id) values ($1)", connection,
            transaction);
        insert.Parameters.AddWithValue(id);
        await insert.ExecuteNonQueryAsync();
    }
}

public class SqlTxLateAfterPolicy6886 : IHttpPolicy
{
    public void Apply(IReadOnlyList<HttpChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains.Where(x => x.Method.HandlerType == typeof(SqlTxLateAfterEndpoint6886)))
        {
            chain.Postprocessors.Add(new MethodCall(typeof(SqlTxLateAfter6886), nameof(SqlTxLateAfter6886.AfterAsync)));
        }
    }
}
