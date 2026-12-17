using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;

namespace MartenTests.EventModeling.Hotel6720;

// GH-6720 (item 1), against Marten's own projection types, in the shapes the 7.2 HotelManagement rehearsal folded its views
// with: an EventProjection, a batch IProjection, a SingleTagProjection with its own Apply, and a MultiStreamProjection with
// its own Apply or an Evolve. Written but not registered yet, each is the class that builds its view, so the scaffold puts no
// Apply stubs on the view -- before, every one of these views got throwing stubs that nothing ever called.
public class event_model_view_stubs_6720
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Hotel").WithProvenance(EventModelProvenance.Declared);
    }

    private static Type? resolve(TypeDescriptor descriptor)
        => typeof(event_model_view_stubs_6720).Assembly.GetTypes()
            .FirstOrDefault(x => x.Namespace == typeof(event_model_view_stubs_6720).Namespace && x.Name == descriptor.Name);

    private static ScaffoldPlan plan(Action<EventModelBuilder> configure) => SliceScaffolder.Plan(declared(configure), new SliceScaffoldOptions
    {
        RootNamespace = "Hotel",
        ResolveType = resolve,
        WolverineHttp = false,
        EventStore = "marten",
        MultiStreamProjectionBase = "Marten.Events.Projections.MultiStreamProjection"
    });

    [Theory]
    [InlineData(nameof(CleaningSchedule), nameof(CleaningScheduleProjection))]
    [InlineData(nameof(GuestRoster), nameof(GuestRosterProjection))]
    [InlineData(nameof(RoomInventory), nameof(RoomInventoryProjection))]
    [InlineData(nameof(SalesReport), nameof(SalesReportProjection))]
    [InlineData(nameof(BookingWindow), nameof(BookingWindowProjection))]
    public void a_view_a_marten_projection_class_folds_gets_no_apply_stubs(string view, string projection)
    {
        var result = plan(m => m.View(view).From<RoomAdded>().From<RoomBooked>());

        result.Files.ShouldNotContain(x => x.InsertInto == view);
        result.Files.ShouldNotContain(x => x.RelativePath.EndsWith(view + ".cs") || x.RelativePath.EndsWith(projection + ".cs"));

        var register = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterExistingProjection);
        register.Subject.ShouldBe($"{view} (view)");
        register.Message.ShouldContain($"{projection} builds {view}, so the view gets no Apply methods");
        register.Message.ShouldNotContain("folds none of");

        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection);
    }

    [Fact]
    public void a_view_with_no_projection_class_is_folded_by_the_one_the_scaffold_writes()
    {
        var result = plan(m => m.View<LinenCount>().From<RoomAdded>().From<RoomBooked>().AsMultiStream());

        result.Files.ShouldNotContain(x => x.InsertInto == nameof(LinenCount));

        var projection = result.Files.Single(x => x.RelativePath.EndsWith("LinenCountProjection.cs")).Code;
        projection.ShouldContain("public class LinenCountProjection : Marten.Events.Projections.MultiStreamProjection<LinenCount, Guid>");
        projection.ShouldContain("public void Apply(RoomAdded e, LinenCount linenCount)");
        projection.ShouldContain("public void Apply(RoomBooked e, LinenCount linenCount)");
    }
}

#region sample types for GH-6720

public record struct RoomNumber(int Value);

public record RoomAdded(Guid RoomId, int Number);
public record RoomBooked(Guid BookingId, Guid RoomId);

public class CleaningSchedule
{
    public Guid Id { get; set; }
}

public partial class CleaningScheduleProjection : EventProjection
{
    public CleaningSchedule Create(RoomBooked e) => new() { Id = e.BookingId };

    public void Project(RoomAdded e, IDocumentOperations operations) => operations.Store(new CleaningSchedule { Id = e.RoomId });
}

public class GuestRoster
{
    public Guid Id { get; set; }
}

public class GuestRosterProjection(string hotel) : IProjection
{
    public string Hotel { get; } = hotel;

    public Task ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation)
        => Task.CompletedTask;
}

public class RoomInventory
{
    public RoomNumber Id { get; set; }
    public int Bookings { get; set; }
}

public class RoomInventoryProjection : SingleTagProjection<RoomInventory, RoomNumber>
{
    public void Apply(RoomAdded e, RoomInventory inventory)
    {
    }

    public void Apply(RoomBooked e, RoomInventory inventory) => inventory.Bookings++;
}

public class SalesReport
{
    public string Id { get; set; } = "";
    public int Bookings { get; set; }
}

public class SalesReportProjection : MultiStreamProjection<SalesReport, string>
{
    public SalesReportProjection()
    {
        Identity<RoomAdded>(_ => "all");
        Identity<RoomBooked>(_ => "all");
    }

    public void Apply(RoomAdded e, SalesReport report)
    {
    }

    public void Apply(RoomBooked e, SalesReport report) => report.Bookings++;
}

public class BookingWindow
{
    public string Id { get; set; } = "";
}

public class BookingWindowProjection : MultiStreamProjection<BookingWindow, string>
{
    public BookingWindowProjection()
    {
        Identity<RoomAdded>(_ => "window");
        Identity<RoomBooked>(_ => "window");
    }

    public override BookingWindow? Evolve(BookingWindow? snapshot, string id, IEvent e) => snapshot ?? new BookingWindow { Id = id };
}

public class LinenCount
{
    public Guid Id { get; set; }
}

#endregion
