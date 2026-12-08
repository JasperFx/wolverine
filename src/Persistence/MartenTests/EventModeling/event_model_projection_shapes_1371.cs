using IntegrationTests;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Wolverine.Marten;

namespace MartenTests.EventModeling;

// jasperfx#1371: against a Marten-backed host, the documents the store's projections build and the events their
// streams hold carry field shapes, and the labels on them, though no handler names them. The host is built and never
// started, as describe-event-model and event-model build it, so no database is touched.
public class event_model_projection_shapes_1371 : IAsyncLifetime
{
    private IHost _host = null!;
    private EventModelDescriptor _model = null!;

    public async ValueTask InitializeAsync()
    {
        _host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "tills-1371";
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "event_model_shapes_1371";
                        m.Projections.Add<TillTotalsProjection>(ProjectionLifecycle.Inline);
                        m.DisableNpgsqlLogging = true;
                    })
                    .UseLightweightSessions()
                    .IntegrateWithWolverine();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(OpenTillHandler));
            }).Build();

        _ = _host.Services.GetServices<ICodeFileCollection>().ToArray();

        _model = await WolverineEventModelExport.AssembleAsync(_host.Services, token: TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        _host.Dispose();
        return ValueTask.CompletedTask;
    }

    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    [Fact]
    public void the_projection_document_has_a_shape_with_its_labels()
    {
        var totals = _model.ShapeOf(T<TillTotals>()).ShouldNotBeNull();

        totals.Type.Label.ShouldBe("Kassenstand");
        totals.Fields.Select(x => x.Name).ShouldBe([nameof(TillTotals.Id), nameof(TillTotals.Takings), nameof(TillTotals.Sales)]);
        totals.Find(nameof(TillTotals.Takings))!.Label.ShouldBe("Einnahmen");
        totals.Provenance.ShouldBe(EventModelProvenance.Derived);
    }

    [Fact]
    public void the_events_the_projection_applies_have_shapes()
    {
        // The handler starts the stream through a side effect, so only the store's view slice and aggregate name these
        var sale = _model.ShapeOf(T<SaleRung>()).ShouldNotBeNull();
        sale.Find(nameof(SaleRung.Amount))!.Label.ShouldBe("Betrag");

        _model.ShapeOf(T<TillOpened>()).ShouldNotBeNull();
    }

    [Fact]
    public void the_stream_lifecycle_events_have_none()
    {
        _model.Shapes.ShouldNotContain(x => x.Type.Name == nameof(Archived));
    }
}

public record OpenTill(Guid TillId);

public record TillOpened(Guid TillId);

public record SaleRung(Guid TillId, [EventModelLabel("Betrag")] decimal Amount);

[EventModelLabel("Kassenstand")]
public class TillTotals
{
    public Guid Id { get; set; }

    [EventModelLabel("Einnahmen")]
    public decimal Takings { get; set; }

    public int Sales { get; set; }
}

public partial class TillTotalsProjection : SingleStreamProjection<TillTotals, Guid>
{
    public TillTotals Create(TillOpened opened) => new() { Id = opened.TillId };

    public void Apply(TillTotals totals, SaleRung sale)
    {
        totals.Takings += sale.Amount;
        totals.Sales++;
    }
}

public static class OpenTillHandler
{
    public static IStartStream Handle(OpenTill command) => MartenOps.StartStream<TillTotals>(command.TillId, new TillOpened(command.TillId));
}
