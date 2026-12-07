using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModel6124;

// GH-6124: a single-stream view is only implemented, as far as the model can tell, once a projection of it is
// registered with the event store. The scaffold gives the view its Create and Apply methods, so on the next run
// there is nothing left for it to write -- and the report has to say what is left instead of counting the
// slice as one with no code at all.
public class event_model_scaffold_view_registration_6124
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Roster").WithProvenance(EventModelProvenance.Declared);
    }

    private static Type? resolve(TypeDescriptor descriptor)
        => typeof(event_model_scaffold_view_registration_6124).Assembly.GetTypes()
            .FirstOrDefault(x => x.Namespace == typeof(event_model_scaffold_view_registration_6124).Namespace && x.Name == descriptor.Name);

    private static ScaffoldPlan plan(EventModelDescriptor model, string? multiStreamProjectionBase = null)
        => SliceScaffolder.Plan(model, new SliceScaffoldOptions
        {
            RootNamespace = "Roster",
            ResolveType = resolve,
            FindSourceFile = type => $"Features/{type.Name}.cs",
            MultiStreamProjectionBase = multiStreamProjectionBase
        });

    [Fact]
    public void a_view_that_already_has_every_method_plans_no_file_but_says_to_register_it()
    {
        // What a second scaffold run sees: the first one gave the view its Create
        var result = plan(declared(m => m.View<ScaffoldedShiftBoard>().From<ShiftOpened>()));

        result.Files.ShouldBeEmpty();

        var register = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection);
        register.Kind.ShouldBe(ScaffoldNoticeKind.Edit);
        register.Subject.ShouldBe("ScaffoldedShiftBoard (view)");
        register.Path.ShouldBe("Features/ScaffoldedShiftBoard.cs");
        register.Message.ShouldContain("opts.Projections.Snapshot<ScaffoldedShiftBoard>(SnapshotLifecycle.Async)");
    }

    [Fact]
    public void a_view_the_scaffold_adds_methods_to_is_told_to_register_in_the_same_run()
    {
        var result = plan(declared(m => m.View<BareShiftBoard>().From<ShiftOpened>()));

        result.Files.Single(x => x.InsertInto == nameof(BareShiftBoard)).Code.ShouldContain("Create(ShiftOpened e)");

        var register = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection);
        register.Path.ShouldBe("Features/BareShiftBoard.cs");
        register.Message.ShouldContain("opts.Projections.Snapshot<BareShiftBoard>(SnapshotLifecycle.Async)");
    }

    [Fact]
    public void a_view_declared_by_name_is_written_and_told_to_register()
    {
        var result = plan(declared(m => m.View("ShiftQueue").From<ShiftOpened>()));

        var written = result.Files.Single();
        var register = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection);
        register.Path.ShouldBe(written.RelativePath);
        register.Message.ShouldContain("opts.Projections.Snapshot<ShiftQueue>(SnapshotLifecycle.Async)");
    }

    [Fact]
    public void a_multi_stream_view_keeps_its_own_registration_and_is_not_a_snapshot()
    {
        var result = plan(declared(m => m.View<ScaffoldedShiftBoard>().From<ShiftOpened>().AsMultiStream()),
            "Marten.Events.Projections.MultiStreamProjection");

        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection);
        result.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.RegisterMultiStreamProjection);
    }

    [Fact]
    public void the_headline_says_when_there_is_nothing_left_to_write()
    {
        var model = declared(m => m.View<ScaffoldedShiftBoard>().From<ShiftOpened>());
        var headline = ScaffoldCommand.Headline(model, plan(model), "/app", dryRun: true);

        headline.ShouldNotContain("with no code yet");
        headline.ShouldContain("1 declared slice(s)");
        headline.ShouldContain("nothing left to write");
        headline.ShouldEndWith("(dry run, nothing written)");
    }

    [Fact]
    public void the_headline_counts_the_files_the_scaffold_would_write()
    {
        var model = declared(m =>
        {
            m.View<BareShiftBoard>().From<ShiftOpened>();
            m.View("ShiftQueue").From<ShiftOpened>();
        });

        var headline = ScaffoldCommand.Headline(model, plan(model), "/app", dryRun: true);

        headline.ShouldContain("2 declared slice(s)");
        headline.ShouldContain("2 file(s) to write");
    }

    [Fact]
    public void the_headline_for_a_model_with_nothing_declared_only_is_unchanged()
    {
        var model = new EventModelBuilder();
        model.View<ScaffoldedShiftBoard>().From<ShiftOpened>();
        var derived = model.Build("Roster").WithProvenance(EventModelProvenance.Derived);

        ScaffoldCommand.Headline(derived, plan(derived), "/app", dryRun: false)
            .ShouldBe("Every slice of the Event Model 'Roster' already has code behind it; nothing to scaffold.");
    }
}

public record ShiftOpened(Guid ShiftId);

public record ScaffoldedShiftBoard(Guid Id)
{
    public static ScaffoldedShiftBoard Create(ShiftOpened e) => new(e.ShiftId);
}

public record BareShiftBoard(Guid Id);
