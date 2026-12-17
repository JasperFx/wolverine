using CoreTests.Acceptance.EventModel4832;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModel6649;

// GH-6649, from the review of the ShoppingCart rehearsal's generated code: one event is returned non-nullable unless the
// model's example says the command can record nothing, an event carrying nothing to fold is a discard in Apply, a GET of a
// single-stream view streams it with the store's StreamAggregate<T>, and the aggregates and views the scaffold declares
// itself are mutable classes or, asked for, immutable records
public class event_model_scaffold_jdm_review_6649
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Pantry").WithProvenance(EventModelProvenance.Declared);
    }

    private static Type? resolve(TypeDescriptor descriptor)
        => typeof(event_model_scaffold_jdm_review_6649).Assembly.GetTypes()
            .FirstOrDefault(x => x.Namespace == typeof(event_model_scaffold_jdm_review_6649).Namespace && x.Name == descriptor.Name);

    private static ScaffoldPlan plan(EventModelDescriptor model, Action<SliceScaffoldOptions>? configure = null)
    {
        var options = new SliceScaffoldOptions
        {
            RootNamespace = "Pantry",
            ResolveType = resolve,
            FindSourceFile = type => $"Domain/{type.Name}.cs"
        };
        configure?.Invoke(options);
        return SliceScaffolder.Plan(model, options);
    }

    private static string fileOf(ScaffoldPlan plan, params string[] path)
        => plan.Files.Single(x => x.RelativePath == Path.Combine(path)).Code.ReplaceLineEndings("\n");

    // ------------------------------------------------------------------ one event, nullable only when the model says so

    [Fact]
    public void the_one_event_is_nullable_when_the_models_example_records_nothing()
    {
        var code = plan(declared(m => m.Command<StockShelf>().TriggeredBy(TriggerKind.MessageHandler).Against<Shelf>().Emits<ShelfStocked>()
            .LinksToSpecification("StockShelf/a full shelf takes nothing", new SpecificationBody
            {
                GivenEvents = [new GivenEventDescriptor(nameof(ShelfStocked))],
                Outcomes = [SpecificationOutcomeDescriptor.NothingEmitted()]
            }))).Files.Single(x => x.AppendClass == "StockShelfHandler").Code;

        code.ShouldContain("public static ShelfStocked? Handle(StockShelf command, [WriteModel] Shelf shelf)");
        ScaffoldCompilation.Unwrapped(code).ShouldContain("TODO: StockShelf -- return new ShelfStocked(...); or null to record nothing");
    }

    [Fact]
    public void the_one_event_is_not_nullable_when_a_refusal_is_the_only_way_to_record_nothing()
    {
        var code = plan(declared(m => m.Command<StockShelf>().TriggeredBy(TriggerKind.MessageHandler).Against<Shelf>().Emits<ShelfStocked>()
            .Refuses("The shelf is full")
            .LinksToSpecification("StockShelf/a full shelf is refused", new SpecificationBody
            {
                GivenEvents = [new GivenEventDescriptor(nameof(ShelfStocked))],
                Outcomes = [SpecificationOutcomeDescriptor.Refusal("The shelf is full")]
            }))).Files.Single(x => x.AppendClass == "StockShelfHandler").Code;

        code.ShouldContain("public static ShelfStocked Handle(StockShelf command, [WriteModel] Shelf shelf)");
    }

    // ------------------------------------------------------------------ Apply parameters

    [Fact]
    public void an_event_carrying_nothing_but_its_stream_id_is_a_discard_in_apply()
    {
        var result = plan(declared(m =>
        {
            m.Command<StockShelf>().TriggeredBy(TriggerKind.MessageHandler).Against<Shelf>().Emits<ShelfStocked>();
            m.Command<EmptyShelf>().TriggeredBy(TriggerKind.MessageHandler).Against<Shelf>().Emits<ShelfEmptied>();
            m.Command<SealShelf>().TriggeredBy(TriggerKind.MessageHandler).Against<Shelf>().Emits<ShelfSealed>();
        }));

        var apply = result.Files.Single(x => x.InsertInto == nameof(Shelf)).Code;
        apply.ShouldContain("public void Apply(ShelfStocked e)");
        apply.ShouldContain("public void Apply(ShelfEmptied _)");
        apply.ShouldContain("public void Apply(ShelfSealed _)");
    }

    [Fact]
    public void a_multi_stream_view_keeps_every_event_parameter_it_may_group_by()
    {
        // GH-6720: on the projection, which folds the view, rather than on the view
        var result = plan(declared(m => m.View<ShelvesBySection>().From<ShelfEmptied>().AsMultiStream()));

        result.Files.ShouldNotContain(x => x.InsertInto == nameof(ShelvesBySection));
        result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.WriteMultiStreamProjection).Message
            .ShouldContain("public void Apply(ShelfEmptied e, ShelvesBySection shelvesBySection)");
    }

    // ------------------------------------------------------------------ EventsToAppend

    [Fact]
    public void events_to_append_is_built_with_plus_equals_one_line_per_event()
    {
        var code = ScaffoldCompilation.Unwrapped(plan(declared(m => m.Command<StockShelf>().TriggeredBy(TriggerKind.MessageHandler)
            .Against<Shelf>().Emits<ShelfStocked>().Emits<ShelfSealed>())).Files.Single(x => x.InsertInto is null).Code);

        code.ShouldContain("public static EventsToAppend Handle(StockShelf command, [WriteModel] Shelf shelf)");
        code.ShouldContain(
            "TODO: StockShelf -- var events = new EventsToAppend(); events += new ShelfStocked(...); events += new ShelfSealed(...); return events;");
        code.ShouldNotContain("new EventsToAppend {");
    }

    // ------------------------------------------------------------------ StreamAggregate<T>

    [Theory]
    [InlineData("marten", "Marten", "IDocumentSession")]
    [InlineData("polecat", "Polecat", "IQuerySession")]
    [InlineData("fisher", "Fisher", "IQuerySession")]
    public void a_get_of_a_single_stream_view_streams_it_with_the_stores_stream_aggregate(string store, string ns, string session)
    {
        var result = plan(declared(m =>
        {
            m.View<ShelfLevels>().From<ShelfStocked>();
            m.Query("GET /api/shelves/{shelfId}").TriggeredBy(TriggerKind.Http).Reads<ShelfLevels>();
        }), o =>
        {
            o.EventStore = store;
            o.StoreAspNetCoreReferenced = true;
        });

        var code = fileOf(result, "Features", "ShelfLevelsEndpoint.cs");
        code.ShouldContain($"using {ns};");
        code.ShouldContain($"using {ns}.AspNetCore;");
        code.ShouldContain("[WolverineGet(\"/api/shelves/{shelfId}\")]");
        code.ShouldContain($"public static StreamAggregate<ShelfLevels> Get(Guid shelfId, {session} session) => new(session, shelfId);");
        code.ShouldNotContain("[ReadModel");
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.ReferenceStoreAspNetCore);
    }

    [Fact]
    public void a_store_whose_aspnetcore_package_is_not_referenced_is_told_to_reference_it()
    {
        var result = plan(declared(m =>
        {
            m.View<ShelfLevels>().From<ShelfStocked>();
            m.Query("GET /api/shelves/{shelfId}").TriggeredBy(TriggerKind.Http).Reads<ShelfLevels>();
        }), o =>
        {
            o.EventStore = "polecat";
            o.StoreAspNetCoreReferenced = false;
        });

        var notice = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.ReferenceStoreAspNetCore);
        notice.Kind.ShouldBe(ScaffoldNoticeKind.Edit);
        notice.Message.ShouldContain("<PackageReference Include=\"Polecat.AspNetCore\" />");
    }

    [Fact]
    public void with_no_known_store_a_single_stream_view_is_still_a_read_model()
    {
        var code = fileOf(plan(declared(m =>
        {
            m.View<ShelfLevels>().From<ShelfStocked>();
            m.Query("GET /api/shelves/{shelfId}").TriggeredBy(TriggerKind.Http).Reads<ShelfLevels>();
        })), "Features", "ShelfLevelsEndpoint.cs");

        code.ShouldContain("public static ShelfLevels Get([ReadModel(\"shelfId\")] ShelfLevels shelfLevels) => shelfLevels;");
    }

    [Fact]
    public void a_multi_stream_view_keeps_entity()
    {
        var code = fileOf(plan(declared(m =>
        {
            m.View<ShelvesBySection>().From<ShelfEmptied>().AsMultiStream();
            m.Query("GET /api/sections/{shelvesBySectionId}").TriggeredBy(TriggerKind.Http).Reads<ShelvesBySection>();
        }), o => o.EventStore = "marten"), "Features", "ShelvesBySectionEndpoint.cs");

        code.ShouldContain("[Entity(\"shelvesBySectionId\")] ShelvesBySection shelvesBySection");
        code.ShouldNotContain("StreamAggregate");
    }

    // ------------------------------------------------------------------ immutable vs mutable documents

    [Fact]
    public void mutable_documents_are_classes_with_void_apply_methods_by_default()
    {
        var result = plan(declared(m => m.Command<StockShelf>().TriggeredBy(TriggerKind.MessageHandler)
            .Against("Pallet").Emits<ShelfStocked>().Emits<ShelfSealed>()));

        var pallet = fileOf(result, "Domain", "Pallet.cs");
        pallet.ShouldContain("public class Pallet");
        pallet.ShouldContain("public Guid Id { get; set; }");
        pallet.ShouldContain("public void Apply(ShelfStocked e)");
        pallet.ShouldContain("public void Apply(ShelfSealed _)");
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.DocumentKeepsItsShape);
    }

    [Fact]
    public void immutable_documents_are_records_built_by_create_and_folded_by_apply_returning_a_copy()
    {
        var result = plan(declared(m =>
        {
            // The stream start appends two events; only the first builds the record, the second is applied like any other
            m.Command<OpenPallet>().TriggeredBy(TriggerKind.MessageHandler).StartsStream("Pallet").Emits<PalletOpened>().Emits<ShelfStocked>();
            m.Command<StockShelf>().TriggeredBy(TriggerKind.MessageHandler).Against("Pallet").Emits<ShelfStocked>().Emits<ShelfSealed>();
            m.View("PalletSummary").From<PalletOpened>().From<ShelfStocked>();
        }), o => o.Documents = ScaffoldDocuments.Immutable);

        var pallet = ScaffoldCompilation.Unwrapped(fileOf(result, "Domain", "Pallet.cs"));
        pallet.ShouldContain("public record Pallet(Guid Id)");
        pallet.ShouldContain("public static Pallet Create(PalletOpened e)");
        pallet.ShouldContain("TODO: Pallet.Create(PalletOpened) -- return new Pallet(...);");
        pallet.ShouldContain("public Pallet Apply(ShelfStocked e)");
        pallet.ShouldContain("public Pallet Apply(ShelfSealed _)");
        pallet.ShouldContain("TODO: Pallet.Apply(ShelfStocked) -- return this with { ... };");
        pallet.ShouldNotContain("Create(ShelfStocked");
        pallet.ShouldNotContain("public void Apply");
        pallet.ShouldNotContain("{ get; set; }");

        // The stream's first event builds the view too
        var summary = ScaffoldCompilation.Unwrapped(fileOf(result, "Features", "PalletSummary.cs"));
        summary.ShouldContain("public record PalletSummary(Guid Id)");
        summary.ShouldContain("public static PalletSummary Create(PalletOpened e)");
        summary.ShouldContain("public PalletSummary Apply(ShelfStocked e)");

        ScaffoldCompilation.Errors(result.Files.Where(x => x.InsertInto is null && x.AppendClass is null)).ShouldBeEmpty();
    }

    [Fact]
    public void an_existing_class_keeps_its_shape_when_immutable_documents_are_asked_for_and_the_report_says_so()
    {
        var result = plan(declared(m => m.Command<StockShelf>().TriggeredBy(TriggerKind.MessageHandler).Against<Shelf>().Emits<ShelfStocked>()),
            o => o.Documents = ScaffoldDocuments.Immutable);

        result.Files.Single(x => x.InsertInto == nameof(Shelf)).Code.ShouldContain("public void Apply(ShelfStocked e)");

        var notice = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.DocumentKeepsItsShape);
        notice.Kind.ShouldBe(ScaffoldNoticeKind.Warning);
        notice.Message.ShouldContain("Shelf is a class, so its Apply methods change it in place");
        notice.Path.ShouldBe("Domain/Shelf.cs");
    }
}

public record StockShelf(Guid ShelfId, int Cans);

public record EmptyShelf(Guid ShelfId);

public record SealShelf(Guid ShelfId);

public record OpenPallet(string Label);

public record PalletOpened(Guid PalletId, string Label);

public record ShelfStocked(Guid ShelfId, int Cans);

public record ShelfEmptied(Guid ShelfId);

public record ShelfSealed;

public class Shelf
{
    public Guid Id { get; set; }
    public int Cans { get; set; }
}

public class ShelfLevels
{
    public Guid Id { get; set; }
    public int Cans { get; set; }
}

public class ShelvesBySection
{
    public Guid Id { get; set; }
}
