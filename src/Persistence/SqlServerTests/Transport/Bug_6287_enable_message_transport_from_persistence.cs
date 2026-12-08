using IntegrationTests;
using JasperFx.Core;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.Core;
using Weasel.SqlServer;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Transport;
using Wolverine.Tracking;

namespace SqlServerTests.Transport;

/// <summary>
/// https://github.com/JasperFx/wolverine/issues/6287. <c>PersistMessagesWithSqlServer(...).EnableMessageTransport(...)</c>,
/// the mirror of the PostgreSQL fluent chain, threw NotImplementedException, so the only way to turn on the
/// SQL Server queue transport was <c>UseSqlServerPersistenceAndTransport(...)</c>.
/// </summary>
public class Bug_6287_enable_message_transport_from_persistence : IAsyncLifetime
{
    private const string SchemaName = "gh6287";
    private const string TransportSchema = "gh6287_queues";
    private const string QueueName = "gh6287";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new SqlConnection(Servers.SqlServerConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(TransportSchema);
            await conn.DropSchemaAsync(SchemaName);
        }

        #region sample_enable_sql_server_transport_from_persistence

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6287Handler));
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, SchemaName)
                    .EnableMessageTransport(transport =>
                    {
                        // Put the queue tables in their own schema rather than the envelope storage schema
                        transport.TransportSchemaName(TransportSchema).AutoProvision();
                    });

                opts.PublishMessage<Gh6287Message>().ToSqlServerQueue(QueueName);
                opts.ListenToSqlServerQueue(QueueName);
            }).StartAsync();

        #endregion
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task sends_and_receives_through_a_sql_server_queue()
    {
        var message = new Gh6287Message(Guid.NewGuid());

        var tracked = await _host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(30.Seconds())
            .SendMessageAndWaitAsync(message);

        var envelope = tracked.Received.SingleEnvelope<Gh6287Message>();
        envelope.Message.ShouldBe(message);
        envelope.Destination.ShouldBe(new Uri($"sqlserver://{QueueName}"));
    }

    [Fact]
    public void the_configuration_callback_is_applied_to_the_one_transport()
    {
        var transport = _host.GetRuntime().Options.Transports.OfType<SqlServerTransport>().Single();

        transport.AutoProvision.ShouldBeTrue();
        transport.TransportSchemaName.ShouldBe(TransportSchema);
        transport.MessageStorageSchemaName.ShouldBe(SchemaName);
    }

    [Fact]
    public async Task the_queue_tables_are_built_in_the_configured_transport_schema()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        var tables = await conn.CreateCommand(
                "select TABLE_NAME from INFORMATION_SCHEMA.TABLES where TABLE_SCHEMA = @schema")
            .With("schema", TransportSchema)
            .FetchListAsync<string>(TestContext.Current.CancellationToken);

        tables.ShouldContain($"wolverine_queue_{QueueName}");
        tables.ShouldContain($"wolverine_queue_{QueueName}_scheduled");
    }
}

public class Bug_6287_enable_message_transport_configuration
{
    [Fact]
    public void without_a_callback_registers_the_transport_on_the_envelope_storage_schema()
    {
        var options = new WolverineOptions();
        options.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "gh6287_plain")
            .EnableMessageTransport();

        var transport = options.Transports.OfType<SqlServerTransport>().Single();
        transport.TransportSchemaName.ShouldBe("gh6287_plain");
        transport.MessageStorageSchemaName.ShouldBe("gh6287_plain");

        // This threw "The Sql Server transport is not registered in this system" before
        options.ListenToSqlServerQueue("gh6287_plain").ShouldNotBeNull();
    }

    [Fact]
    public void calling_it_more_than_once_configures_the_same_transport()
    {
        var options = new WolverineOptions();
        options.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "gh6287_twice")
            .EnableMessageTransport(x => x.AutoProvision())
            .EnableMessageTransport(x => x.AutoPurgeOnStartup());

        var transport = options.Transports.OfType<SqlServerTransport>().Single();
        transport.AutoProvision.ShouldBeTrue();
        transport.AutoPurgeAllQueues.ShouldBeTrue();
    }
}

public record Gh6287Message(Guid Id);

public static class Gh6287Handler
{
    public static void Handle(Gh6287Message message)
    {
        // Nothing to do, the test only watches for the receipt
    }
}
