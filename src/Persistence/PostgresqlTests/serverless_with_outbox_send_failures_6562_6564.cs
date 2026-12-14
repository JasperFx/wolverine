using System.Diagnostics;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;

namespace PostgresqlTests;

/// <summary>
/// GH-6564: the outbox recovery of DurabilityMode.ServerlessWithOutbox, end to end and in process. A stubbed endpoint
/// whose sends fail stands in for a broker that is down: the inline send fails, the outbox row is kept, and once the
/// broker is back a durability pass sends it.
/// GH-6562: a broker that never answers holds a request no longer than Durability.InlineSendTimeout, and the row the
/// request gave up on is left for the pass.
/// </summary>
public class serverless_with_outbox_send_failures_6562_6564 : IAsyncLifetime
{
    private const string SchemaName = "serverless_send_failures";
    private static readonly Uri Destination = TcpEndpoint.ToUri(2655);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SendFailureCascadingHandler));
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);

                opts.Durability.InlineSendTimeout = 500.Milliseconds();

                opts.PublishMessage<SendFailureMessage>().ToPort(2655);
                opts.StubAllExternalTransports();
            }).StartAsync(Token);

        await theHost.RebuildAllEnvelopeStorageAsync();
    }

    public async ValueTask DisposeAsync()
    {
        theHost.RestoreAllSends();
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private static async Task<Guid[]> outboxIdsAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();

        var ids = new List<Guid>();
        await using var reader = await conn
            .CreateCommand($"select id from {SchemaName}.{DatabaseConstants.OutgoingTable}")
            .ExecuteReaderAsync();

        while (await reader.ReadAsync()) ids.Add(await reader.GetFieldValueAsync<Guid>(0));

        return ids.ToArray();
    }

    // Past OutboxStaleTime, so the next pass takes the rows
    private static async Task makeOutboxStaleAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand(
                $"update {SchemaName}.{DatabaseConstants.OutgoingTable} set \"timestamp\" = :time")
            .With("time", DateTimeOffset.UtcNow.Subtract(2.Hours()))
            .ExecuteNonQueryAsync();
    }

    private async Task theNextPassSendsTheRowAsync()
    {
        await makeOutboxStaleAsync();

        var report = await theHost.RunDurabilityPassAsync(30.Seconds(), Token);

        report.FailedSteps.ShouldBe(0);
        report.OutgoingSent.ShouldBe(1);
        (await outboxIdsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_send_with_no_transaction_that_fails_is_sent_by_the_next_pass()
    {
        theHost.SimulateSendFailures(Destination);

        await theHost.MessageBus().PublishAsync(new SendFailureMessage("no transaction"));

        // Before GH-6564 the stubbed send always succeeded, so the row was deleted and nothing was left to recover
        (await outboxIdsAsync()).ShouldHaveSingleItem();

        // The broker is still down: the pass leaves the row
        await makeOutboxStaleAsync();
        var failed = await theHost.RunDurabilityPassAsync(30.Seconds(), Token);
        failed.OutgoingSent.ShouldBe(0);
        (await outboxIdsAsync()).ShouldHaveSingleItem();

        theHost.RestoreSends(Destination);

        await theNextPassSendsTheRowAsync();
    }

    [Fact]
    public async Task a_cascaded_send_that_fails_is_sent_by_the_next_pass()
    {
        theHost.SimulateSendFailures(Destination);

        await theHost.MessageBus().InvokeAsync(new CascadeSendFailure("cascaded"), Token);

        (await outboxIdsAsync()).ShouldHaveSingleItem();

        theHost.RestoreSends(Destination);

        await theNextPassSendsTheRowAsync();
    }

    [Fact]
    public async Task a_send_that_hangs_returns_at_the_timeout_and_the_next_pass_sends_it()
    {
        theHost.SimulateHungSends(Destination);

        var watch = Stopwatch.StartNew();
        await theHost.MessageBus().PublishAsync(new SendFailureMessage("hangs"))
            .AsTask().WaitAsync(10.Seconds(), Token);
        watch.Stop();

        // Before GH-6562 the publish waited on the hung send for good
        watch.Elapsed.ShouldBeLessThan(5.Seconds());
        (await outboxIdsAsync()).ShouldHaveSingleItem();

        theHost.RestoreSends(Destination);

        await theNextPassSendsTheRowAsync();
    }

    [Fact]
    public async Task a_cascaded_send_that_hangs_returns_at_the_timeout_and_the_next_pass_sends_it()
    {
        theHost.SimulateHungSends(Destination);

        var watch = Stopwatch.StartNew();
        await theHost.MessageBus().InvokeAsync(new CascadeSendFailure("hangs"), Token)
            .WaitAsync(10.Seconds(), Token);
        watch.Stop();

        watch.Elapsed.ShouldBeLessThan(5.Seconds());
        (await outboxIdsAsync()).ShouldHaveSingleItem();

        theHost.RestoreSends(Destination);

        await theNextPassSendsTheRowAsync();
    }
}

public record SendFailureMessage(string Name);

public record CascadeSendFailure(string Name);

public static class SendFailureCascadingHandler
{
    public static SendFailureMessage Handle(CascadeSendFailure command) => new(command.Name);
}
