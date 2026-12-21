using CoreTests.Acceptance.EventModel4832;
using CoreTests.Acceptance.EventModel6714;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModel6808Scaffold;

// GH-6808. A DCB slice's Load is written from its declared reads. When they leave out a tag the command carries, the
// scaffold says which tags Load reads by with [ReadsBoundaryBy], so the derived model, which can't read Load, doesn't
// read the boundary by the tag left out and disagree with the declaration the code was written from.
public class event_model_scaffold_reads_boundary_by_6808
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Hotel").WithProvenance(EventModelProvenance.Declared);
    }

    private static Type? resolve(TypeDescriptor descriptor)
        => typeof(event_model_scaffold_dcb_gaps_6714).Assembly.GetTypes()
            .FirstOrDefault(x => x.Namespace == typeof(event_model_scaffold_dcb_gaps_6714).Namespace && x.Name == descriptor.Name);

    private static ScaffoldPlan plan(EventModelDescriptor model)
        => SliceScaffolder.Plan(model, new SliceScaffoldOptions { RootNamespace = "Hotel", ResolveType = resolve, WolverineHttp = false });

    private static string fileOf(ScaffoldPlan plan, string name)
        => plan.Files.Single(x => x.RelativePath == Path.Combine("Features", name + ".cs")).Code.ReplaceLineEndings("\n");

    [Fact]
    public void load_says_which_tags_it_reads_by_when_the_declaration_leaves_one_of_the_commands_out()
    {
        // BookRoom carries the room and the guest's email, and the slice reads the boundary by the room alone
        var result = plan(declared(m => m.Command<BookRoom>().TriggeredBy(TriggerKind.MessageHandler)
            .Decides("BookRoomDecision").ByTag<RoomNumber>(nameof(BookRoom.RoomNumber))
            .Emits<RoomBooked>().TaggedBy<RoomNumber>().TaggedBy<GuestEmail>()));

        var code = fileOf(result, nameof(BookRoom));
        code.ShouldContain("[ReadsBoundaryBy(typeof(RoomNumber))]\n    public static EventTagQuery Load(BookRoom command)");
        code.ShouldContain("using Wolverine.Persistence.EventSourcing;");

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void no_attribute_when_the_declaration_reads_every_tag_the_command_carries()
    {
        var result = plan(declared(m => m.Command<BookRoom>().TriggeredBy(TriggerKind.MessageHandler)
            .Decides("BookRoomDecision")
            .ByTag<RoomNumber>(nameof(BookRoom.RoomNumber))
            .ByTag<GuestEmail>(nameof(BookRoom.Email))
            .Emits<RoomBooked>().TaggedBy<RoomNumber>().TaggedBy<GuestEmail>()));

        fileOf(result, nameof(BookRoom)).ShouldNotContain("ReadsBoundaryBy");
    }
}
