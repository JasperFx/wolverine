using IntegrationTests;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Resources;
using Marten;
using MartenTests.AggregateHandlerWorkflow.StreamAppend6648;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Tracking;

namespace MartenTests.AggregateHandlerWorkflow.StreamAppend6668;

// GH-6668. Storage.AppendEvents<T>(id, events) does a plain Append carrying AggregateType = typeof(T). Marten 10.3.0
// refused that under UseMandatoryStreamTypeDeclaration when the stream did not exist yet (NonExistentStreamException
// on the first message for a new id). From Marten 10.3.1 (marten#6325) an append that declares its aggregate type
// starts the missing stream, in every append mode, and records the same stream type StartStream<T>() would.
// PolecatTests and FisherTests pin the same guarantee on their default settings (neither has the mandatory option).
public abstract class mandatory_stream_type_append_by_guid_6668 : IAsyncLifetime
{
    private readonly EventAppendMode _mode;
    private readonly string _schema;
    private IHost theHost = null!;
    private IDocumentStore theStore = null!;

    protected mandatory_stream_type_append_by_guid_6668(EventAppendMode mode, string schema)
    {
        _mode = mode;
        _schema = schema;
    }

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(SaProductHandler))
                    .IncludeType(typeof(MstUntypedAppendHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions();
                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = _schema;
                    m.Events.UseMandatoryStreamTypeDeclaration = true;
                    m.Events.AppendMode = _mode;
                    m.Projections.Snapshot<SaProduct>(SnapshotLifecycle.Inline);
                }).IntegrateWithWolverine().UseLightweightSessions();

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        theStore = theHost.DocumentStore();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private async Task<string?> recordedStreamTypeOf(Guid id)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = new NpgsqlCommand($"select type from {_schema}.mt_streams where id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        return (string?)await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task the_first_append_starts_the_stream_with_the_aggregate_type()
    {
        var id = Guid.NewGuid();

        await theHost.InvokeMessageAndWaitAsync(new SaRecordInventory(id, 5));

        await using var session = theStore.LightweightSession();
        var events = await session.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);
        events.Single().Data.ShouldBeOfType<SaInventoryChanged>().Delta.ShouldBe(5);

        var state = await session.Events.FetchStreamStateAsync(id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull().AggregateType.ShouldBe(typeof(SaProduct));
        state.Version.ShouldBe(1);

        (await session.LoadAsync<SaProduct>(id, TestContext.Current.CancellationToken))
            .ShouldNotBeNull().Quantity.ShouldBe(5);
    }

    [Fact]
    public async Task the_stream_type_is_the_one_StartStream_records()
    {
        var started = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream<SaProduct>(started, new SaInventoryChanged(1));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var appended = Guid.NewGuid();
        await theHost.InvokeMessageAndWaitAsync(new SaRecordInventory(appended, 1));

        var expected = await recordedStreamTypeOf(started);
        expected.ShouldNotBeNullOrEmpty();
        (await recordedStreamTypeOf(appended)).ShouldBe(expected);
    }

    [Fact]
    public async Task later_appends_go_onto_the_started_stream()
    {
        var id = Guid.NewGuid();

        await theHost.InvokeMessageAndWaitAsync(new SaRecordInventory(id, 5));
        await theHost.InvokeMessageAndWaitAsync(new SaRestock(id, 3));

        await using var session = theStore.LightweightSession();
        var events = await session.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);
        events.Select(x => x.Data.GetType())
            .ShouldBe([typeof(SaInventoryChanged), typeof(SaInventoryChanged), typeof(SaRestocked)]);

        var state = await session.Events.FetchStreamStateAsync(id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull().Version.ShouldBe(3);
        state.AggregateType.ShouldBe(typeof(SaProduct));

        (await session.LoadAsync<SaProduct>(id, TestContext.Current.CancellationToken))
            .ShouldNotBeNull().Quantity.ShouldBe(8);
    }

    [Fact]
    public async Task an_untyped_append_that_would_start_a_stream_is_still_refused()
    {
        var id = Guid.NewGuid();

        // Storage.AppendEvents(id, ...) declares no aggregate type, so the mandatory guard still refuses it.
        // Marten 10.3.1 throws MandatoryStreamTypeAppendException, a NonExistentStreamException.
        var ex = await Should.ThrowAsync<Exception>(() =>
            theHost.MessageBus().InvokeAsync(new MstRecordUntyped(id, 5), TestContext.Current.CancellationToken));
        ex.ShouldBeAssignableTo<NonExistentStreamException>();

        await using var session = theStore.LightweightSession();
        (await session.Events.FetchStreamStateAsync(id, TestContext.Current.CancellationToken)).ShouldBeNull();
    }
}

public class mandatory_stream_type_append_by_guid_rich_6668()
    : mandatory_stream_type_append_by_guid_6668(EventAppendMode.Rich, "stream_append_6668_rich");

public class mandatory_stream_type_append_by_guid_quick_6668()
    : mandatory_stream_type_append_by_guid_6668(EventAppendMode.Quick, "stream_append_6668_quick");

public class mandatory_stream_type_append_by_guid_quick_server_timestamps_6668()
    : mandatory_stream_type_append_by_guid_6668(EventAppendMode.QuickWithServerTimestamps,
        "stream_append_6668_quick_ts");

// GH-6668, string keyed streams
public abstract class mandatory_stream_type_append_by_string_key_6668 : IAsyncLifetime
{
    private readonly EventAppendMode _mode;
    private readonly string _schema;
    private IHost theHost = null!;
    private IDocumentStore theStore = null!;

    protected mandatory_stream_type_append_by_string_key_6668(EventAppendMode mode, string schema)
    {
        _mode = mode;
        _schema = schema;
    }

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SaKeyedProductHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions();
                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = _schema;
                    m.Events.StreamIdentity = StreamIdentity.AsString;
                    m.Events.UseMandatoryStreamTypeDeclaration = true;
                    m.Events.AppendMode = _mode;
                    m.Projections.Snapshot<SaKeyedProduct>(SnapshotLifecycle.Inline);
                }).IntegrateWithWolverine().UseLightweightSessions();

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        theStore = theHost.DocumentStore();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private async Task<string?> recordedStreamTypeOf(string key)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = new NpgsqlCommand($"select type from {_schema}.mt_streams where id = @id", conn);
        cmd.Parameters.AddWithValue("id", key);
        return (string?)await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task the_first_append_starts_the_keyed_stream_with_the_aggregate_type()
    {
        var sku = "sku-" + Guid.NewGuid().ToString("N");

        await theHost.InvokeMessageAndWaitAsync(new SaRecordKeyedInventory(sku, 3));

        await using var session = theStore.LightweightSession();
        (await session.Events.FetchStreamAsync(sku, token: TestContext.Current.CancellationToken))
            .Single().Data.ShouldBeOfType<SaInventoryChanged>().Delta.ShouldBe(3);

        var state = await session.Events.FetchStreamStateAsync(sku, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull().AggregateType.ShouldBe(typeof(SaKeyedProduct));
        state.Version.ShouldBe(1);
    }

    [Fact]
    public async Task the_keyed_stream_type_is_the_one_StartStream_records()
    {
        var started = "sku-" + Guid.NewGuid().ToString("N");
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream<SaKeyedProduct>(started, new SaInventoryChanged(1));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var appended = "sku-" + Guid.NewGuid().ToString("N");
        await theHost.InvokeMessageAndWaitAsync(new SaRecordKeyedInventory(appended, 1));

        var expected = await recordedStreamTypeOf(started);
        expected.ShouldNotBeNullOrEmpty();
        (await recordedStreamTypeOf(appended)).ShouldBe(expected);
    }

    [Fact]
    public async Task later_appends_go_onto_the_started_keyed_stream()
    {
        var sku = "sku-" + Guid.NewGuid().ToString("N");

        await theHost.InvokeMessageAndWaitAsync(new SaRecordKeyedInventory(sku, 3));
        await theHost.InvokeMessageAndWaitAsync(new SaRecordKeyedInventory(sku, 2));

        await using var session = theStore.LightweightSession();
        (await session.Events.FetchStreamAsync(sku, token: TestContext.Current.CancellationToken)).Count.ShouldBe(2);
        (await session.LoadAsync<SaKeyedProduct>(sku, TestContext.Current.CancellationToken))
            .ShouldNotBeNull().Quantity.ShouldBe(5);
    }
}

public class mandatory_stream_type_append_by_string_key_rich_6668()
    : mandatory_stream_type_append_by_string_key_6668(EventAppendMode.Rich, "stream_append_6668_keyed_rich");

public class mandatory_stream_type_append_by_string_key_quick_6668()
    : mandatory_stream_type_append_by_string_key_6668(EventAppendMode.Quick, "stream_append_6668_keyed_quick");

public record MstRecordUntyped(Guid StreamId, int Delta);

// [WolverineIgnore] for the same reason as SaProductHandler: it throws at bootstrap without an event store.
[WolverineIgnore]
public static class MstUntypedAppendHandler
{
    public static AppendEvents Handle(MstRecordUntyped command)
        => Storage.AppendEvents(command.StreamId, new SaInventoryChanged(command.Delta));
}
