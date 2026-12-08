using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Configuration.EventModeling;
using Wolverine.Persistence.EventSourcing;
using Xunit;

namespace CoreTests.Acceptance.EventModel1371;

// jasperfx#1371: the events a stream holds and the documents a projection builds carry field shapes, and so their
// labels, like the commands and events a handler names. Wolverine shapes the events its aggregates apply, and fills in
// a shape for every event and read model another source -- the store's -- named without describing.
public class event_model_stream_and_projection_shapes_1371 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "ledgers-1371";
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(PostToLedgerHandler));
            })
            .ConfigureServices(services => services.AddEventModelSource(new StoreLikeSource()))
            .StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private EventModelDescriptor describe(EventModelDerivation? derivation = null)
        => WolverineEventModelSource.Describe(_host.Services.GetRequiredService<WolverineOptions>(), null,
            Array.Empty<DomainAssignmentDescriptor>(), derivation ?? EventModelDerivation.Default);

    [Fact]
    public void the_events_an_aggregate_applies_are_shaped_though_no_signature_names_them()
    {
        var model = describe();

        // The handler appends through the stream, so its signature names none of these
        var opened = model.ShapeOf(T<LedgerOpened>()).ShouldNotBeNull();
        opened.Fields.Select(x => x.Name).ShouldBe([nameof(LedgerOpened.LedgerId), nameof(LedgerOpened.Owner)]);
        opened.Provenance.ShouldBe(EventModelProvenance.Derived);
        opened.Type.Label.ShouldBe("Kontobuch eröffnet");

        model.ShapeOf(T<LedgerCredited>()).ShouldNotBeNull();
        model.ShapeOf(T<Ledger>()).ShouldNotBeNull();
    }

    [Fact]
    public async Task the_assembled_model_shapes_a_read_model_and_events_another_source_named()
    {
        var model = (await WolverineEventModelExport.AssembleSetAsync(_host.Services, token: TestContext.Current.CancellationToken))
            .Models.Single(x => x.Name == "ledgers-1371");

        var summary = model.ShapeOf(T<LedgerSummary>()).ShouldNotBeNull();
        summary.Type.Label.ShouldBe("Kontoübersicht");
        summary.Fields.Select(x => x.Name).ShouldBe([nameof(LedgerSummary.Id), nameof(LedgerSummary.Balance), nameof(LedgerSummary.Owner)]);
        summary.Find(nameof(LedgerSummary.Id))!.Identity.ShouldBeTrue();
        summary.Find(nameof(LedgerSummary.Owner))!.Optional.ShouldBeTrue();

        // An event only the store's view slice consumes
        model.ShapeOf(T<LedgerClosed>()).ShouldNotBeNull();

        // A command keeps the shape its handler gave it, and gets no second one
        model.Shapes.Count(x => x.Type == T<PostToLedger>()).ShouldBe(1);
    }

    [Fact]
    public void a_shape_another_source_supplied_is_kept()
    {
        var declared = new TypeShapeDescriptor(T<LedgerSummary>(), [new FieldDescriptor("Balance", T<decimal>())])
        {
            Provenance = EventModelProvenance.Declared
        };

        var model = EventModelShapes.WithStreamAndProjectionShapes(StoreLikeSource.Model() with { Shapes = [declared] },
            EventModelDerivation.Default);

        model.ShapeOf(T<LedgerSummary>()).ShouldBeSameAs(declared);
        model.ShapeOf(T<LedgerClosed>()).ShouldNotBeNull();
    }

    [Fact]
    public void without_reflection_only_the_generated_shapes_are_used()
    {
        // LedgerSummary is a plain document no projection in this assembly builds, so no manifest has its shape
        var model = EventModelShapes.WithStreamAndProjectionShapes(StoreLikeSource.Model(),
            new EventModelDerivation { ReflectShapes = false });

        model.ShapeOf(T<LedgerSummary>()).ShouldBeNull();

        // Ledger applies its events with Apply methods, so the source generator wrote their shapes into this
        // assembly's manifest, which is what a Native AOT host has
        model.ShapeOf(T<LedgerClosed>()).ShouldNotBeNull();
        model.ShapeOf(T<Ledger>()).ShouldNotBeNull();
    }

    /// <summary>
    /// Stands in for the store-derived source: a View slice and an aggregate, named and never described.
    /// </summary>
    private sealed class StoreLikeSource : IEventModelDefinitionSource
    {
        public Uri Subject { get; } = new("event-model://projections/ledgers");

        public static EventModelDescriptor Model() => new("ledgers-1371",
        [
            EventModelSliceDescriptor.Named(nameof(LedgerSummary)) with
            {
                Pattern = SlicePattern.View,
                ReadModelTypes = [T<LedgerSummary>()],
                ConsumedEvents = [T<LedgerOpened>(), T<LedgerCredited>(), T<LedgerClosed>()]
            }
        ])
        {
            Aggregates =
            [
                new AggregateDescriptor(T<Ledger>(), AggregateKind.WriteAggregate,
                    [T<LedgerOpened>(), T<LedgerCredited>(), T<LedgerClosed>()])
            ]
        };

        public Task<EventModelDescriptor?> TryCreateAsync(IServiceProvider services, CancellationToken token)
            => Task.FromResult<EventModelDescriptor?>(Model());
    }
}

public record PostToLedger(Guid LedgerId, decimal Amount);

[EventModelLabel("Kontobuch eröffnet")]
public record LedgerOpened(Guid LedgerId, string Owner);

public record LedgerCredited(Guid LedgerId, decimal Amount);

public record LedgerClosed(Guid LedgerId, string Reason);

public class Ledger
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }
    public bool Closed { get; set; }

    public static Ledger Create(LedgerOpened opened) => new() { Id = opened.LedgerId };
    public void Apply(LedgerCredited credited) => Balance += credited.Amount;
    public void Apply(LedgerClosed closed) => Closed = true;
}

[EventModelLabel("Kontoübersicht")]
public class LedgerSummary
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }
    public string? Owner { get; set; }
}

public static class PostToLedgerHandler
{
    public static void Handle(PostToLedger command, IEventStream<Ledger> stream)
        => stream.AppendMany(credits(command));

    // Built in a helper, so nothing reads the event types off the handler
    private static IEnumerable<object> credits(PostToLedger command)
    {
        yield return new LedgerCredited(command.LedgerId, command.Amount);
    }
}
