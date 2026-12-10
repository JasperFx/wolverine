using IntegrationTests;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Polecat;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace PolecatTests;

/// <summary>
///     GH-6399. An aggregate load, by stream id or by natural key, joins the handler's other batchable reads in one
///     Polecat batched query, as it does on Marten. Asserts on the generated source as well as the results, because
///     the batched and the standalone forms return the same data.
/// </summary>
public class batched_aggregate_loads_6399 : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private IHost _host = null!;
    private IDocumentStore _store = null!;

    public batched_aggregate_loads_6399(ITestOutputHelper output) => _output = output;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(PcBatchHandlers));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Auto;
                opts.Services.AddPolecat(m =>
                    {
                        m.ConnectionString = Servers.SqlServerConnectionString;
                        m.DatabaseSchemaName = "pc_batched_aggregates";
                        m.Projections.Snapshot<PcBatchTally>(SnapshotLifecycle.Inline);
                        m.Projections.Snapshot<PcBatchTicket>(SnapshotLifecycle.Inline);
                    })
                    .UseLightweightSessions()
                    .IntegrateWithWolverine();
            }).StartAsync(cancellationToken: TestContext.Current.CancellationToken);

        _store = _host.Services.GetRequiredService<IDocumentStore>();
        var store = (DocumentStore)_store;
        await store.Database.ApplyAllConfiguredChangesToDatabaseAsync();

        // Clears the natural key lookup tables too, so the hardcoded ticket codes below can be claimed again
        await store.Advanced.CleanAllEventDataAsync();
        await store.Advanced.Clean.DeleteAllDocumentsAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private string sourceFor<T>()
    {
        _host.GetRuntime().Handlers.HandlerFor<T>();
        var chain = _host.GetRuntime().Handlers.ChainFor<T>();
        chain.ShouldNotBeNull();
        chain.SourceCode.ShouldNotBeNull();
        _output.WriteLine(chain.SourceCode);
        return chain.SourceCode;
    }

    private async Task<Guid> startTally()
    {
        var id = Guid.NewGuid();
        await using var session = _store.LightweightSession();
        session.Events.StartStream<PcBatchTally>(id, new PcBatchTallyStarted());
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return id;
    }

    private async Task<Guid> issueTicket(PcBatchTicketCode code)
    {
        var id = Guid.NewGuid();
        await using var session = _store.LightweightSession();
        session.Events.StartStream<PcBatchTicket>(id, new PcBatchTicketIssued(code));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return id;
    }

    private async Task<T> load<T>(Guid id) where T : class
    {
        await using var session = _store.LightweightSession();
        return (await session.LoadAsync<T>(id, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }

    private static void shouldBeOneBatch(string code)
    {
        code.Split("CreateBatchQuery()").Length.ShouldBe(2);
        code.ShouldContain("await batchedQuery.Execute(");
    }

    [Fact]
    public async Task a_write_aggregate_load_by_stream_id_joins_the_batched_query()
    {
        var id = await startTally();
        await startTally();

        var code = sourceFor<BumpPcBatchTally>();
        shouldBeOneBatch(code);
        code.ShouldContain($"batchedQuery.Events.FetchForWriting<{typeof(PcBatchTally).FullNameInCode()}>(");

        await _host.InvokeMessageAndWaitAsync(new BumpPcBatchTally(id));

        (await load<PcBatchTally>(id)).Count.ShouldBe(1);
        PcBatchHandlers.LastTallyCount.ShouldBe(2);
    }

    [Fact]
    public async Task a_write_aggregate_load_by_natural_key_joins_the_batched_query()
    {
        var code = new PcBatchTicketCode("PC-BATCH-1");
        var id = await issueTicket(code);
        await issueTicket(new PcBatchTicketCode("PC-BATCH-OTHER"));

        var source = sourceFor<PunchPcBatchTicket>();
        shouldBeOneBatch(source);
        source.ShouldContain(
            $"batchedQuery.Events.FetchForWriting<{typeof(PcBatchTicket).FullNameInCode()}, {typeof(PcBatchTicketCode).FullNameInCode()}>(");

        await _host.InvokeMessageAndWaitAsync(new PunchPcBatchTicket(code));

        (await load<PcBatchTicket>(id)).Punches.ShouldBe(1);
        PcBatchHandlers.LastTicketCount.ShouldBe(2);
    }

    [Fact]
    public async Task read_aggregates_by_stream_id_and_by_natural_key_share_one_batched_query()
    {
        var tallyId = await startTally();
        var code = new PcBatchTicketCode("PC-BATCH-READ");
        await issueTicket(code);

        var source = sourceFor<ComparePcBatch>();
        shouldBeOneBatch(source);
        source.ShouldContain($"batchedQuery.Events.FetchLatest<{typeof(PcBatchTally).FullNameInCode()}>(");
        source.ShouldContain(
            $"batchedQuery.Events.FetchLatest<{typeof(PcBatchTicket).FullNameInCode()}, {typeof(PcBatchTicketCode).FullNameInCode()}>(");

        PcBatchHandlers.LastCompared = null;
        await _host.InvokeMessageAndWaitAsync(new ComparePcBatch(tallyId, code));

        PcBatchHandlers.LastCompared.ShouldNotBeNull();
        PcBatchHandlers.LastCompared.Value.Tally.Id.ShouldBe(tallyId);
        PcBatchHandlers.LastCompared.Value.Ticket.Code.ShouldBe(code);
    }

    [Fact]
    public async Task stream_state_and_stream_events_share_one_batched_query()
    {
        var id = await startTally();

        var code = sourceFor<PcBatchTimeline>();
        shouldBeOneBatch(code);
        code.ShouldContain("batchedQuery.Events.FetchStreamState(");
        code.ShouldContain("batchedQuery.Events.FetchStream(");

        PcBatchHandlers.LastTimeline = null;
        await _host.InvokeMessageAndWaitAsync(new PcBatchTimeline(id));

        PcBatchHandlers.LastTimeline.ShouldNotBeNull();
        PcBatchHandlers.LastTimeline.Value.Version.ShouldBe(1);
        PcBatchHandlers.LastTimeline.Value.Events.ShouldBe(1);
    }

    [Fact]
    public async Task a_lone_aggregate_load_is_left_standalone()
    {
        var id = await startTally();

        var code = sourceFor<BumpPcBatchTallyAlone>();
        code.ShouldNotContain("CreateBatchQuery()");
        code.ShouldContain($".Events.FetchForWriting<{typeof(PcBatchTally).FullNameInCode()}>(");

        await _host.InvokeMessageAndWaitAsync(new BumpPcBatchTallyAlone(id));
        (await load<PcBatchTally>(id)).Count.ShouldBe(1);
    }
}

public class PcBatchTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(PcBatchTallyStarted e)
    {
    }

    public void Apply(PcBatchTallyBumped e) => Count++;
}

public record PcBatchTallyStarted;
public record PcBatchTallyBumped;

public record PcBatchTicketCode(string Value);

public class PcBatchTicket
{
    public Guid Id { get; set; }

    [NaturalKey]
    public PcBatchTicketCode Code { get; set; } = null!;

    public int Punches { get; set; }

    [NaturalKeySource]
    public void Apply(PcBatchTicketIssued e) => Code = e.Code;

    public void Apply(PcBatchTicketPunched e) => Punches++;
}

public record PcBatchTicketIssued(PcBatchTicketCode Code);
public record PcBatchTicketPunched;

public record BumpPcBatchTally(Guid PcBatchTallyId);
public record BumpPcBatchTallyAlone(Guid PcBatchTallyId);
public record PunchPcBatchTicket(PcBatchTicketCode Code);
public record ComparePcBatch(Guid PcBatchTallyId, PcBatchTicketCode Code);
public record PcBatchTimeline(Guid Id);

[WolverineIgnore]
public static class PcBatchHandlers
{
    public static int LastTallyCount;
    public static int LastTicketCount;
    public static (PcBatchTally Tally, PcBatchTicket Ticket)? LastCompared;
    public static (long Version, int Events)? LastTimeline;

    public static PcBatchTallyBumped Handle(BumpPcBatchTally command, [WriteAggregate] PcBatchTally tally,
        [All] IReadOnlyList<PcBatchTally> all)
    {
        LastTallyCount = all.Count;
        return new PcBatchTallyBumped();
    }

    public static PcBatchTallyBumped Handle(BumpPcBatchTallyAlone command, [WriteAggregate] PcBatchTally tally)
        => new();

    public static PcBatchTicketPunched Handle(PunchPcBatchTicket command, [WriteAggregate] PcBatchTicket ticket,
        [All] IReadOnlyList<PcBatchTicket> all)
    {
        LastTicketCount = all.Count;
        return new PcBatchTicketPunched();
    }

    public static void Handle(ComparePcBatch query, [ReadAggregate] PcBatchTally tally,
        [ReadAggregate<PcBatchTicketCode>] PcBatchTicket ticket)
        => LastCompared = (tally, ticket);

    public static void Handle(PcBatchTimeline query, [StreamState] StreamState state,
        [StreamEvents] IReadOnlyList<IEvent> events)
        => LastTimeline = (state.Version, events.Count);
}
