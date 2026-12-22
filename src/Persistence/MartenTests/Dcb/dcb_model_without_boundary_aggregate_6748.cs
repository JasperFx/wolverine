using IntegrationTests;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ComplianceTests;
using Wolverine.Marten;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Tracking;

namespace MartenTests.Dcb;

// GH-6748 (jasperfx#1454). A [DcbModel] decider needs no [BoundaryAggregate]: the JasperFx.Events source generator
// infers it a boundary model from the [DcbModel] use in its own assembly and writes its evolver. A model declared in
// another assembly gets a clear error when the handler's code is generated. Mirrored in PolecatTests and FisherTests.
public class dcb_model_without_boundary_aggregate_6748 : IAsyncLifetime
{
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "dcb_without_boundary_aggregate";
                        m.DisableNpgsqlLogging = true;

                        m.Events.RegisterTagType<ParkingLotId>("parking_lot");
                        m.Events.AddEventType<ParkingLotOpened>();
                        m.Events.AddEventType<ParkingSpaceTaken>();
                    })
                    .UseLightweightSessions()
                    .IntegrateWithWolverine();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(TakeParkingSpaceHandler))
                    .IncludeType(typeof(TakeForeignLaneHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public void the_source_generator_infers_the_decider_a_boundary_aggregate()
    {
        typeof(ParkingLotSpaces).IsDefined(typeof(BoundaryAggregateAttribute), false).ShouldBeFalse();
        BoundaryAggregates.IsBoundaryAggregate(typeof(ParkingLotSpaces)).ShouldBeTrue();
    }

    [Fact]
    public async Task a_decider_with_no_boundary_aggregate_attribute_folds_its_boundary()
    {
        var lot = new ParkingLotId(Guid.NewGuid());
        var store = theHost.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Events.Append(Guid.NewGuid(), new ParkingLotOpened(lot, 1));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await theHost.InvokeMessageAndWaitAsync(new TakeParkingSpace(lot, "Alice"));

        // The second driver finds the one space taken: the decider folded both events
        var ex = await Should.ThrowAsync<Exception>(() => theHost.InvokeMessageAndWaitAsync(new TakeParkingSpace(lot, "Bob")));
        exceptionChainOf(ex).ShouldContain(x => x is InvalidOperationException && x.Message == "The parking lot is full");
    }

    [Fact]
    public async Task a_model_in_another_assembly_without_the_attribute_is_refused_with_a_clear_error()
    {
        var ex = await Should.ThrowAsync<Exception>(() =>
            theHost.InvokeMessageAndWaitAsync(new TakeForeignLane(new ParkingLotId(Guid.NewGuid()), "Carol")));

        var refused = exceptionChainOf(ex).OfType<InvalidBoundaryModelException>().ShouldHaveSingleItem();
        refused.ModelType.ShouldBe(typeof(ForeignLaneCount));
        refused.Message.ShouldContain("Mark ForeignLaneCount [BoundaryAggregate] (JasperFx.Events.Aggregation) in Wolverine.ComplianceTests");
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

public record ParkingLotId(Guid Value);

public record ParkingLotOpened([property: DcbTag] ParkingLotId Lot, int Spaces);

public record ParkingSpaceTaken([property: DcbTag] ParkingLotId Lot, string Driver);

// No [BoundaryAggregate] and no Id: the source generator infers it from TakeParkingSpaceHandler's [DcbModel]
public class ParkingLotSpaces
{
    public int Spaces { get; private set; }
    public int Taken { get; private set; }

    public void Apply(ParkingLotOpened e) => Spaces = e.Spaces;
    public void Apply(ParkingSpaceTaken e) => Taken++;
}

public record TakeParkingSpace(ParkingLotId Lot, string Driver);

#region sample_dcb_model_without_boundary_aggregate

public static class TakeParkingSpaceHandler
{
    public static EventTagQuery Load(TakeParkingSpace command)
        => EventTagQuery.For(command.Lot).AndEventsOfType<ParkingLotOpened, ParkingSpaceTaken>();

    // ParkingLotSpaces carries no [BoundaryAggregate]: this [DcbModel] use is what makes it a boundary model
    public static ParkingSpaceTaken Handle(TakeParkingSpace command, [DcbModel] ParkingLotSpaces? lot)
    {
        if (lot is null || lot.Taken >= lot.Spaces)
        {
            throw new InvalidOperationException("The parking lot is full");
        }

        return new ParkingSpaceTaken(command.Lot, command.Driver);
    }
}

#endregion

public record TakeForeignLane(ParkingLotId Pool, string Swimmer);

// [WolverineIgnore]: refused when its code is generated, so only the host built for it includes it. The source
// generator warns about the use (JFXEVT022), which is the point of the test
#pragma warning disable JFXEVT022
[WolverineIgnore]
public static class TakeForeignLaneHandler
{
    public static EventTagQuery Load(TakeForeignLane command) => EventTagQuery.For(command.Pool);

    public static ForeignLaneTaken Handle(TakeForeignLane command, [DcbModel] ForeignLaneCount? lanes)
        => new(command.Swimmer);
}
#pragma warning restore JFXEVT022
