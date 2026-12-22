using IntegrationTests;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Polecat;
using Wolverine.Tracking;

namespace PolecatTests.Dcb;

// GH-6748 (jasperfx#1454). A [DcbModel] decider needs no [BoundaryAggregate]: the JasperFx.Events source generator
// infers it a boundary model from the [DcbModel] use in its own assembly. The Polecat port of
// MartenTests.Dcb.dcb_model_without_boundary_aggregate_6748, which also covers a model in another assembly.
public class dcb_model_without_boundary_aggregate_6748 : IAsyncLifetime
{
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddPolecat(m =>
                    {
                        m.ConnectionString = Servers.SqlServerConnectionString;
                        m.DatabaseSchemaName = "dcb_without_boundary_aggregate";

                        m.Events.RegisterTagType<ParkingLotId>("parking_lot");
                        m.Events.AddEventType<ParkingLotOpened>();
                        m.Events.AddEventType<ParkingSpaceTaken>();
                    })
                    .UseLightweightSessions()
                    .IntegrateWithWolverine();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(TakeParkingSpaceHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
            }).StartAsync();

        await ((DocumentStore)theHost.Services.GetRequiredService<IDocumentStore>()).Database
            .ApplyAllConfiguredChangesToDatabaseAsync();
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

public static class TakeParkingSpaceHandler
{
    public static EventTagQuery Load(TakeParkingSpace command)
        => EventTagQuery.For(command.Lot).AndEventsOfType<ParkingLotOpened, ParkingSpaceTaken>();

    public static ParkingSpaceTaken Handle(TakeParkingSpace command, [DcbModel] ParkingLotSpaces? lot)
    {
        if (lot is null || lot.Taken >= lot.Spaces)
        {
            throw new InvalidOperationException("The parking lot is full");
        }

        return new ParkingSpaceTaken(command.Lot, command.Driver);
    }
}
