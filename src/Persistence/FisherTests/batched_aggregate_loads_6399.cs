using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Fisher;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Fisher;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace FisherTests;

/// <summary>
///     GH-6399. An aggregate load, by stream id or by natural key, joins the handler's other batchable reads in one
///     Fisher batched query, as it does on Marten and Polecat. Asserts on the generated source as well as the
///     results, because the batched and the standalone forms return the same data.
/// </summary>
public class batched_aggregate_loads_6399 : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private FisherTestDatabase theDatabase = null!;
    private IHost _host = null!;
    private IDocumentStore _store = null!;

    public batched_aggregate_loads_6399(ITestOutputHelper output) => _output = output;

    public async ValueTask InitializeAsync()
    {
        // A fresh SQLite file per test class, so the hardcoded ticket codes below can be claimed every run
        theDatabase = Servers.CreateDatabase("batched_aggregates_6399");

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(FiBatchHandlers));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Auto;
                opts.Services.AddFisher(m =>
                    {
                        m.Connection(theDatabase.ConnectionString);
                        m.AutoCreateSchemaObjects = AutoCreate.All;
                        m.Projections.Snapshot<FiBatchTally>(SnapshotLifecycle.Inline);
                        m.Projections.Snapshot<FiBatchTicket>(SnapshotLifecycle.Inline);
                    })
                    .ApplyAllDatabaseChangesOnStartup()
                    .IntegrateWithWolverine();
            }).StartAsync(cancellationToken: TestContext.Current.CancellationToken);

        _store = _host.Services.GetRequiredService<IDocumentStore>();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        theDatabase.Dispose();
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
        session.Events.StartStream<FiBatchTally>(id, new FiBatchTallyStarted());
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return id;
    }

    private async Task<Guid> issueTicket(FiBatchTicketCode code)
    {
        var id = Guid.NewGuid();
        await using var session = _store.LightweightSession();
        session.Events.StartStream<FiBatchTicket>(id, new FiBatchTicketIssued(code));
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

        var code = sourceFor<BumpFiBatchTally>();
        shouldBeOneBatch(code);
        code.ShouldContain($"batchedQuery.Events.FetchForWriting<{typeof(FiBatchTally).FullNameInCode()}>(");

        await _host.InvokeMessageAndWaitAsync(new BumpFiBatchTally(id));

        (await load<FiBatchTally>(id)).Count.ShouldBe(1);
        FiBatchHandlers.LastTallyCount.ShouldBe(2);
    }

    [Fact]
    public async Task a_write_aggregate_load_by_natural_key_joins_the_batched_query()
    {
        var code = new FiBatchTicketCode("FI-BATCH-1");
        var id = await issueTicket(code);
        await issueTicket(new FiBatchTicketCode("FI-BATCH-OTHER"));

        var source = sourceFor<PunchFiBatchTicket>();
        shouldBeOneBatch(source);
        source.ShouldContain(
            $"batchedQuery.Events.FetchForWriting<{typeof(FiBatchTicket).FullNameInCode()}, {typeof(FiBatchTicketCode).FullNameInCode()}>(");

        await _host.InvokeMessageAndWaitAsync(new PunchFiBatchTicket(code));

        (await load<FiBatchTicket>(id)).Punches.ShouldBe(1);
        FiBatchHandlers.LastTicketCount.ShouldBe(2);
    }

    [Fact]
    public async Task read_aggregates_by_stream_id_and_by_natural_key_share_one_batched_query()
    {
        var tallyId = await startTally();
        var code = new FiBatchTicketCode("FI-BATCH-READ");
        await issueTicket(code);

        var source = sourceFor<CompareFiBatch>();
        shouldBeOneBatch(source);
        source.ShouldContain($"batchedQuery.Events.FetchLatest<{typeof(FiBatchTally).FullNameInCode()}>(");
        source.ShouldContain(
            $"batchedQuery.Events.FetchLatest<{typeof(FiBatchTicket).FullNameInCode()}, {typeof(FiBatchTicketCode).FullNameInCode()}>(");

        FiBatchHandlers.LastCompared = null;
        await _host.InvokeMessageAndWaitAsync(new CompareFiBatch(tallyId, code));

        FiBatchHandlers.LastCompared.ShouldNotBeNull();
        FiBatchHandlers.LastCompared.Value.Tally.Id.ShouldBe(tallyId);
        FiBatchHandlers.LastCompared.Value.Ticket.Code.ShouldBe(code);
    }

    [Fact]
    public async Task stream_state_and_stream_events_share_one_batched_query()
    {
        var id = await startTally();

        var code = sourceFor<FiBatchTimeline>();
        shouldBeOneBatch(code);
        code.ShouldContain("batchedQuery.Events.FetchStreamState(");
        code.ShouldContain("batchedQuery.Events.FetchStream(");

        FiBatchHandlers.LastTimeline = null;
        await _host.InvokeMessageAndWaitAsync(new FiBatchTimeline(id));

        FiBatchHandlers.LastTimeline.ShouldNotBeNull();
        FiBatchHandlers.LastTimeline.Value.Version.ShouldBe(1);
        FiBatchHandlers.LastTimeline.Value.Events.ShouldBe(1);
    }

    [Fact]
    public async Task a_lone_aggregate_load_is_left_standalone()
    {
        var id = await startTally();

        var code = sourceFor<BumpFiBatchTallyAlone>();
        code.ShouldNotContain("CreateBatchQuery()");
        code.ShouldContain($".Events.FetchForWriting<{typeof(FiBatchTally).FullNameInCode()}>(");

        await _host.InvokeMessageAndWaitAsync(new BumpFiBatchTallyAlone(id));
        (await load<FiBatchTally>(id)).Count.ShouldBe(1);
    }
}

public class FiBatchTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(FiBatchTallyStarted e)
    {
    }

    public void Apply(FiBatchTallyBumped e) => Count++;
}

public record FiBatchTallyStarted;
public record FiBatchTallyBumped;

public record FiBatchTicketCode(string Value);

public class FiBatchTicket
{
    public Guid Id { get; set; }

    [NaturalKey]
    public FiBatchTicketCode Code { get; set; } = null!;

    public int Punches { get; set; }

    [NaturalKeySource]
    public void Apply(FiBatchTicketIssued e) => Code = e.Code;

    public void Apply(FiBatchTicketPunched e) => Punches++;
}

public record FiBatchTicketIssued(FiBatchTicketCode Code);
public record FiBatchTicketPunched;

public record BumpFiBatchTally(Guid FiBatchTallyId);
public record BumpFiBatchTallyAlone(Guid FiBatchTallyId);
public record PunchFiBatchTicket(FiBatchTicketCode Code);
public record CompareFiBatch(Guid FiBatchTallyId, FiBatchTicketCode Code);
public record FiBatchTimeline(Guid Id);

[WolverineIgnore]
public static class FiBatchHandlers
{
    public static int LastTallyCount;
    public static int LastTicketCount;
    public static (FiBatchTally Tally, FiBatchTicket Ticket)? LastCompared;
    public static (long Version, int Events)? LastTimeline;

    public static FiBatchTallyBumped Handle(BumpFiBatchTally command, [WriteAggregate] FiBatchTally tally,
        [All] IReadOnlyList<FiBatchTally> all)
    {
        LastTallyCount = all.Count;
        return new FiBatchTallyBumped();
    }

    public static FiBatchTallyBumped Handle(BumpFiBatchTallyAlone command, [WriteAggregate] FiBatchTally tally)
        => new();

    public static FiBatchTicketPunched Handle(PunchFiBatchTicket command, [WriteAggregate] FiBatchTicket ticket,
        [All] IReadOnlyList<FiBatchTicket> all)
    {
        LastTicketCount = all.Count;
        return new FiBatchTicketPunched();
    }

    public static void Handle(CompareFiBatch query, [ReadAggregate] FiBatchTally tally,
        [ReadAggregate<FiBatchTicketCode>] FiBatchTicket ticket)
        => LastCompared = (tally, ticket);

    public static void Handle(FiBatchTimeline query, [StreamState] StreamState state,
        [StreamEvents] IReadOnlyList<IEvent> events)
        => LastTimeline = (state.Version, events.Count);
}
