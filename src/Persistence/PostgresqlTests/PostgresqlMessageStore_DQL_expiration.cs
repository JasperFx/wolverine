using IntegrationTests;
using Marten;
using Microsoft.Extensions.Hosting;
using Npgsql;
using JasperFx.Resources;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Postgresql.Schema;
using Wolverine.RDBMS;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;

namespace PostgresqlTests;

[Collection("marten")]
public class PostgresqlMessageStore_DQL_expiration
{
    private const string SchemaName = "dlq_expiration";

    // GH-6157. Each test starts from no schema at all. The schema outlives the run, so on a reused container the
    // expires column the other test added (in this run or an earlier one) was still there, and
    // no_expiration_column_normally failed: it was asserting what an earlier run left behind
    private static async Task dropSchemaAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await conn.DropSchemaAsync(SchemaName, TestContext.Current.CancellationToken);
        await conn.CloseAsync();
    }

    [Fact]
    public async Task no_expiration_column_normally()
    {
        await dropSchemaAsync();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddMarten(x =>
                {
                    x.Connection(Servers.PostgresConnectionString);
                    x.DatabaseSchemaName = SchemaName;
                }).IntegrateWithWolverine();

                opts.ListenAtPort(2345).UseDurableInbox();
                opts.Durability.DeadLetterQueueExpirationEnabled = false;
            }).StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        
        using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        var runtime = host.GetRuntime();
        
        var dlq = await new DeadLettersTable(runtime.Options.Durability, SchemaName).FetchExistingAsync(conn, TestContext.Current.CancellationToken);
        dlq!.ColumnFor(DatabaseConstants.Expires).ShouldBeNull();
    }

    [Fact]
    public async Task add_expiration_time_column_if_DLQ_expiration_is_enabled()
    {
        await dropSchemaAsync();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddMarten(x =>
                {
                    x.Connection(Servers.PostgresConnectionString);
                    x.DatabaseSchemaName = SchemaName;
                }).IntegrateWithWolverine();

                opts.ListenAtPort(2345).UseDurableInbox();
                opts.Durability.DeadLetterQueueExpirationEnabled = true;

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        
        using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        var runtime = host.GetRuntime();
        
        var dlq = await new DeadLettersTable(runtime.Options.Durability, SchemaName).FetchExistingAsync(conn, TestContext.Current.CancellationToken);
        var column = dlq!.ColumnFor(DatabaseConstants.Expires);
        column.ShouldNotBeNull();
        column.AllowNulls.ShouldBeTrue();
    }
}