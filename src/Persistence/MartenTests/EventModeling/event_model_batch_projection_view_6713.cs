using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.Events;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine.Marten;

namespace MartenTests.EventModeling.Hotel6713;

// GH-6713, against a Marten-backed host in the shape of the 7.2 HotelManagement rehearsal: batch IProjections that write
// their documents in their own code, registered the three ways an application does, and the views the model declares
// for them. The host is built and never started, as describe-event-model and scaffold build it, so no database is touched.
public class event_model_batch_projection_view_6713 : IAsyncLifetime
{
    private IHost _host = null!;
    private EventModelDescriptor _model = null!;

    public async ValueTask InitializeAsync()
    {
        _host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "hotel6713";
                opts.AutoRegisterEventModelDefinitions = false;

                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "event_model_6713";
                        m.DisableNpgsqlLogging = true;

                        // The rehearsal's registration: under the view's own name
                        m.Projections.Add(new CleaningScheduleProjection(), ProjectionLifecycle.Async, "CleaningSchedule");

                        // Under its class name, but naming the document it writes as a teardown target
                        m.Projections.Add(new RosterBuilder(), ProjectionLifecycle.Inline,
                            asyncConfiguration: x => x.DeleteViewTypeOnTeardown<GuestRoster>());

                        // Under another name, the view declaring it with Projects<T>()
                        m.Projections.Add(new HousekeepingProjection(), ProjectionLifecycle.Async, "Housekeeping");

                        // Under another name, naming nothing, and declared by nothing
                        m.Projections.Add(new LaundryProjection(), ProjectionLifecycle.Async, "Laundry");
                    })
                    .UseLightweightSessions()
                    .IntegrateWithWolverine();

                opts.Services.AddEventModel("hotel6713", model =>
                {
                    model.View<CleaningSchedule>().From<RoomBooked>().From<CheckedOut>();
                    model.View<GuestRoster>().From<RoomBooked>();
                    model.View<RoomTurnover>().From<CheckedOut>().Projects<HousekeepingProjection>();
                    model.View<LinenCount>().From<CheckedOut>();
                });

                opts.Discovery.DisableConventionalDiscovery();
            }).Build();

        _ = _host.Services.GetServices<ICodeFileCollection>().ToArray();

        _model = await WolverineEventModelExport.AssembleAsync(_host.Services, token: TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        _host.Dispose();
        return ValueTask.CompletedTask;
    }

    private EventModelSliceDescriptor slice(string name) => _model.Slices.Single(x => x.Name == name);

    [Theory]
    [InlineData(nameof(CleaningSchedule), nameof(CleaningScheduleProjection))]
    [InlineData(nameof(GuestRoster), nameof(RosterBuilder))]
    [InlineData(nameof(RoomTurnover), nameof(HousekeepingProjection))]
    public void a_view_built_by_a_registered_batch_projection_is_implemented(string view, string projection)
    {
        var described = slice(view);

        described.ProjectionTypes.Select(x => x.Name).ShouldBe([projection]);
        described.ProvenanceFor(EventModelRole.ProjectionTypes).ShouldBe(EventModelProvenance.Derived);
        SliceScaffolder.IsImplemented(described).ShouldBeTrue();
        SliceScaffolder.IsDeclaredOnly(described).ShouldBeFalse();
    }

    [Fact]
    public void a_view_no_registered_projection_names_stays_declared_only()
    {
        var linen = slice(nameof(LinenCount));

        linen.ProjectionTypes.ShouldBeEmpty();
        SliceScaffolder.IsDeclaredOnly(linen).ShouldBeTrue();
    }

    [Fact]
    public void describe_event_model_prints_the_batch_projections_as_derived()
    {
        var text = EventModelReport.Plain(_model).ReplaceLineEndings("\n");

        text.ShouldContain("CleaningSchedule  [View]  (derived)");
        text.ShouldContain("handled by: CleaningScheduleProjection (projection)");
        text.ShouldContain("handled by: RosterBuilder (projection)");
        text.ShouldContain("handled by: HousekeepingProjection (projection)");
    }

    [Fact]
    public async Task the_scaffold_advises_only_the_view_nothing_builds_and_names_the_bare_projection_for_it()
    {
        var naming = await ScaffoldCommand.ProjectionsNamingNoDocumentAsync(_host.Services, _model);

        // CleaningScheduleProjection and HousekeepingProjection name nothing either, but the model joins them to a view
        naming.Select(x => x.Name).ShouldBe([nameof(LaundryProjection)]);

        var plan = SliceScaffolder.Plan(_model, new SliceScaffoldOptions
        {
            RootNamespace = "Hotel",
            WolverineHttp = false,
            ProjectionsNamingNoDocument = naming
        });

        plan.Notices.ShouldNotContain(x => x.Subject.StartsWith(nameof(CleaningSchedule)));
        plan.Notices.ShouldNotContain(x => x.Subject.StartsWith(nameof(GuestRoster)));
        plan.Notices.ShouldNotContain(x => x.Subject.StartsWith(nameof(RoomTurnover)));

        plan.Notices.Single(x => x.Code == ScaffoldNoticeCodes.DeclareViewProjection).Message
            .ShouldContain("model.View<LinenCount>().Projects<LaundryProjection>()");
    }
}

#region sample types for GH-6713

public record RoomBooked(Guid BookingId, int RoomNumber);
public record CheckedOut(Guid BookingId);

public class CleaningSchedule
{
    public Guid Id { get; set; }
    public int RoomNumber { get; set; }
}

public class GuestRoster
{
    public Guid Id { get; set; }
}

public class RoomTurnover
{
    public Guid Id { get; set; }
}

public class LinenCount
{
    public Guid Id { get; set; }
}

public class CleaningScheduleProjection : IProjection
{
    public Task ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation)
    {
        foreach (var booked in events.Select(x => x.Data).OfType<RoomBooked>())
        {
            operations.Store(new CleaningSchedule { Id = booked.BookingId, RoomNumber = booked.RoomNumber });
        }

        return Task.CompletedTask;
    }
}

public class RosterBuilder : IProjection
{
    public Task ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation)
        => Task.CompletedTask;
}

public class HousekeepingProjection : IProjection
{
    public Task ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation)
        => Task.CompletedTask;
}

public class LaundryProjection : IProjection
{
    public Task ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation)
        => Task.CompletedTask;
}

#endregion
