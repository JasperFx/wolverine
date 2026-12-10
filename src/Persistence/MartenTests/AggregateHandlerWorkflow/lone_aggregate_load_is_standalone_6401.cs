using IntegrationTests;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Core.Reflection;
using JasperFx.Events.Projections;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ComplianceTests;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace MartenTests.AggregateHandlerWorkflow;

/// <summary>
///     GH-6401. An aggregate load is both the creator of the <c>LoadEntityFrameBlock</c> that guards it and a frame of
///     its own, and Marten's batching policy used to count it twice, so a lone load was wrapped in a batched query of
///     one. A lone load is a plain fetch; a second batchable read still batches both.
/// </summary>
public class lone_aggregate_load_is_standalone_6401 : PostgresqlContext, IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private IHost _host = null!;
    private IDocumentStore _store = null!;

    public lone_aggregate_load_is_standalone_6401(ITestOutputHelper output)
    {
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        _host = await WolverineHost.ForAsync(opts =>
        {
            opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "lone_load_6401";
                    m.Projections.Snapshot<LoneTally>(SnapshotLifecycle.Inline);
                })
                .UseLightweightSessions()
                .IntegrateWithWolverine();

            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(LoneTallyHandler));
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Services.AddResourceSetupOnStartup();
            opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Auto;
        });

        _store = _host.Services.GetRequiredService<IDocumentStore>();
        await _store.Advanced.Clean.DeleteAllEventDataAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private string sourceFor<T>()
    {
        _host.GetRuntime().Handlers.HandlerFor<T>();
        var code = _host.GetRuntime().Handlers.ChainFor<T>()!.SourceCode!;
        _output.WriteLine(code);
        return code;
    }

    private async Task<Guid> startTally()
    {
        var id = Guid.NewGuid();
        await using var session = _store.LightweightSession();
        session.Events.StartStream<LoneTally>(id, new LoneTallyBumped());
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return id;
    }

    private async Task<int> count(Guid id)
    {
        await using var query = _store.QuerySession();
        return (await query.LoadAsync<LoneTally>(id, TestContext.Current.CancellationToken))!.Count;
    }

    [Fact]
    public async Task a_lone_aggregate_load_is_left_standalone()
    {
        var id = await startTally();

        var code = sourceFor<BumpLoneTally>();
        code.ShouldNotContain("CreateBatchQuery()");
        code.ShouldContain($"documentSession.Events.FetchForWriting<{typeof(LoneTally).FullNameInCode()}>(");

        await _host.InvokeMessageAndWaitAsync(new BumpLoneTally(id));
        (await count(id)).ShouldBe(2);
    }

    [Fact]
    public async Task a_lone_read_aggregate_is_left_standalone()
    {
        var id = await startTally();

        var code = sourceFor<ViewLoneTally>();
        code.ShouldNotContain("CreateBatchQuery()");

        LoneTallyHandler.LastTally = null;
        await _host.InvokeMessageAndWaitAsync(new ViewLoneTally(id));
        LoneTallyHandler.LastTally!.Count.ShouldBe(1);
    }

    [Fact]
    public async Task an_aggregate_load_beside_another_read_still_batches()
    {
        var id = await startTally();

        var code = sourceFor<BumpLoneTallyWithAll>();
        code.Split("CreateBatchQuery()").Length.ShouldBe(2);
        code.ShouldContain($"batchedQuery.Events.FetchForWriting<{typeof(LoneTally).FullNameInCode()}>(");

        await _host.InvokeMessageAndWaitAsync(new BumpLoneTallyWithAll(id));
        (await count(id)).ShouldBe(2);
    }
}

public record LoneTallyBumped;

public class LoneTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public static LoneTally Create(LoneTallyBumped e) => new() { Count = 1 };

    public void Apply(LoneTallyBumped e) => Count++;
}

public record BumpLoneTally(Guid LoneTallyId);
public record ViewLoneTally(Guid LoneTallyId);
public record BumpLoneTallyWithAll(Guid LoneTallyId);

[WolverineIgnore]
public static class LoneTallyHandler
{
    public static LoneTally? LastTally;

    public static LoneTallyBumped Handle(BumpLoneTally command, [WriteAggregate] LoneTally tally) => new();

    public static void Handle(ViewLoneTally query, [ReadAggregate] LoneTally tally) => LastTally = tally;

    public static LoneTallyBumped Handle(BumpLoneTallyWithAll command, [WriteAggregate] LoneTally tally,
        [All] IReadOnlyList<LoneTally> all) => new();
}
