using System.Reflection;
using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.Events.Tags;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Tracking;
using WolverineMartenAggregateFSharpSample;
using Xunit;

namespace Wolverine.MartenAggregate.FSharpTests;

// The code generation sets DynamicCodeBuilder.WithinCodegenCommand, a static, so nothing else may run beside it
[CollectionDefinition("MartenAggregateFSharp", DisableParallelization = true)]
public class MartenAggregateFSharpCollection;

/// <summary>
///     GH-6887. The F# Marten aggregate sample run against PostgreSQL on its pre-generated F# (the fixture's committed
///     Generated.fs) under <see cref="TypeLoadMode.Static" />, not on C# compiled at runtime
/// </summary>
[Collection("MartenAggregateFSharp")]
public class fsharp_sample_runs_on_pre_generated_code
{
    private static async Task<IHost> staticHost()
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                MartenAggregateFSharpCodegenSample.Configure(opts, Servers.PostgresConnectionString,
                    "fsharp_aggregate_static");

                // The F# the compile gate generates, compiled into the fixture assembly
                opts.ApplicationAssembly = Assembly.Load("Wolverine.MartenAggregate.FSharpFixture");
                opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;

                opts.Services.AddResourceSetupOnStartup();
            })
            .StartAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task an_aggregate_handler_returning_an_async_enumerable_of_events()
    {
        using var host = await staticHost();
        var store = host.Services.GetRequiredService<IDocumentStore>();

        var counterId = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<Counter>(counterId, new CounterStarted(counterId));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await host.InvokeMessageAndWaitAsync(new IncrementInSteps(counterId, 3));

        await using var query = store.LightweightSession();
        var counter = await query.Events.FetchLatest<Counter>(counterId, TestContext.Current.CancellationToken);
        counter!.Count.ShouldBe(3);
    }

    [Fact]
    public async Task an_fsharp_projection_raising_side_effects_publishes_through_wolverine()
    {
        using var host = await staticHost();
        var store = host.Services.GetRequiredService<IDocumentStore>();

        var tallyId = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<Tally>(tallyId, new TallyStarted(tallyId));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // Under the line: nothing published
        var first = await host.InvokeMessageAndWaitAsync(new AddToTally(tallyId, 6));
        first.Sent.MessagesOf<TallyReachedTen>().ShouldBeEmpty();

        // Over it: the inline projection's RaiseSideEffects publishes with the commit, and Wolverine handles it
        var second = await host.InvokeMessageAndWaitAsync(new AddToTally(tallyId, 6));

        var reached = second.Executed.SingleMessage<TallyReachedTen>();
        reached.TallyId.ShouldBe(tallyId);
        reached.Total.ShouldBe(12);
    }

    // GH-6893: F# DCB handlers deciding on a boundary model that an F# projection folds: IEventBoundary<T> taken
    // directly, one event returned, a seq<obj> and an IAsyncEnumerable<obj> (ApplyBoundaryEventsFromAsyncEnumerableFrame)
    [Fact]
    public async Task dcb_handlers_decide_on_a_boundary_model()
    {
        using var host = await staticHost();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var garage = new GarageId(Guid.NewGuid());

        await host.InvokeMessageAndWaitAsync(new OpenGarage(garage, 4));
        await host.InvokeMessageAndWaitAsync(new TakeSpace(garage, "Alice"));
        await host.InvokeMessageAndWaitAsync(new TakeSpaces(garage, ["Bob", "Carol"]));
        await host.InvokeMessageAndWaitAsync(new TakeSpacesInTurn(garage, ["Dave"]));

        // Every space is taken: the boundary folded all four
        var full = await Should.ThrowAsync<Exception>(() => host.InvokeMessageAndWaitAsync(new TakeSpace(garage, "Eve")));
        exceptionChainOf(full).ShouldContain(x => x is InvalidOperationException && x.Message == "The garage is full");

        await using var query = store.LightweightSession();
        var events = await query.Events.QueryByTagsAsync(
            EventTagQuery.For(garage).AndEventsOfType<GarageOpened, SpaceTaken>(), TestContext.Current.CancellationToken);

        events.Select(x => x.Data).OfType<GarageOpened>().Single().Spaces.ShouldBe(4);
        events.Select(x => x.Data).OfType<SpaceTaken>().Select(x => x.Driver).ShouldBe(["Alice", "Bob", "Carol", "Dave"]);
    }

    private static IEnumerable<Exception> exceptionChainOf(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            yield return e;
            if (e is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions.SelectMany(exceptionChainOf)) yield return inner;
            }
        }
    }
}
