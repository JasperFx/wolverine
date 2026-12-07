using System.Linq.Expressions;
using Bobcat.EventModel.Emlang;
using JasperFx;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime.Handlers;
using Xunit;

namespace CoreTests.Acceptance.EventModelLabels
{
    // Event Model labels ([EventModelLabel] in JasperFx): the code in English, the canvas in the domain's own language.
    // A type's label comes with TypeDescriptor.For; the fields of a derived shape read theirs from the member, else from
    // the positional record parameter, as the source generator does for the manifest. A label is display only: names,
    // ids and keys stay the code's.
    public class event_model_labels_on_derived_shapes
    {
        private static TypeShapeDescriptor shapeOf<T>() => EventModelShapes.Reflect(typeof(T), EventModelDerivation.Default);

        [Fact]
        public void a_positional_record_parameter_labels_its_field()
        {
            shapeOf<ReportClaim>().Find(nameof(ReportClaim.ClaimId))!.Label.ShouldBe("Schadennummer");
        }

        [Fact]
        public void a_label_on_the_property_of_a_positional_parameter_labels_its_field()
        {
            shapeOf<ReportClaim>().Find(nameof(ReportClaim.PolicyNumber))!.Label.ShouldBe("Versicherungsscheinnummer");
        }

        [Fact]
        public void a_property_and_a_public_field_of_a_class_carry_their_labels_trimmed()
        {
            var shape = shapeOf<ClaimFile>();

            shape.Find(nameof(ClaimFile.Id))!.Label.ShouldBe("Akte");
            shape.Find(nameof(ClaimFile.Adjuster))!.Label.ShouldBe("Sachbearbeitung");
            shape.Find(nameof(ClaimFile.Notes))!.Label.ShouldBeNull();
        }

        [Fact]
        public void the_members_own_label_wins_over_its_parameters()
        {
            shapeOf<ClaimSettled>().Find(nameof(ClaimSettled.Amount))!.Label.ShouldBe("Betrag");
        }

        [Fact]
        public void an_attribute_the_domain_declares_itself_counts_by_its_name()
        {
            var shape = shapeOf<PolicyRenewed>();

            shape.Type.Label.ShouldBe("Police verlängert");
            shape.Find(nameof(PolicyRenewed.PolicyNumber))!.Label.ShouldBe("Policennummer");
            shape.Find(nameof(PolicyRenewed.RenewedOn))!.Label.ShouldBe("Verlängert am");

            // Blank text is no label
            shape.Find(nameof(PolicyRenewed.Premium))!.Label.ShouldBeNull();
        }

        [Fact]
        public void the_shape_carries_its_types_label_and_an_unlabelled_field_has_none()
        {
            var shape = shapeOf<ReportClaim>();

            shape.Type.Label.ShouldBe("Schaden melden");
            shape.Find(nameof(ReportClaim.OccurredOn))!.Label.ShouldBeNull();
        }

        [Fact]
        public void a_label_changes_nothing_else_about_a_field()
        {
            // Names, order, types and flags are those of the same record written without labels
            shapeOf<ReportClaim>().Fields.Select(x => x with { Label = null })
                .ShouldBe(shapeOf<ReportClaimInPlainCode>().Fields);
        }
    }

    public class event_model_labels_on_derived_slices
    {
        private static HandlerChain chainFor<THandler>(Expression<Action<THandler>> expression)
            => HandlerChain.For(expression, new HandlerGraph());

        [Fact]
        public void a_derived_slice_shows_its_types_by_their_labels_and_keeps_its_names()
        {
            var slice = EventModelRoles.ForHandlerChain(chainFor<ReportClaimHandler>(x => ReportClaimHandler.Handle(null!, null!)));

            slice.Name.ShouldBe(nameof(ReportClaim));
            slice.Label.ShouldBe("Schaden melden");
            slice.CommandType!.Label.ShouldBe("Schaden melden");
            slice.EmittedEvents.ShouldHaveSingleItem().Label.ShouldBe("Schaden gemeldet");

            slice.Elements.Single(x => x.Kind == EventModelElementKind.Command).Label.ShouldBe("Schaden melden");
            slice.Elements.Single(x => x.Kind == EventModelElementKind.Event).Label.ShouldBe("Schaden gemeldet");

            // Ids are the code's
            slice.Elements.ShouldAllBe(x => !x.Id.Contains("Schaden"));
        }
    }

    // What the event-model export writes: the wire descriptor, labels and all
    public class event_model_labels_on_a_host : IAsyncLifetime
    {
        private IHost _host = null!;

        public async ValueTask InitializeAsync()
        {
            _host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.ServiceName = "labels";
                    opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ReportClaimHandler));
                }).StartAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        [Fact]
        public void the_event_model_export_carries_the_labels_of_slices_cards_and_fields()
        {
            var model = WolverineEventModelSource.Describe(_host.Services.GetRequiredService<WolverineOptions>(), null,
                Array.Empty<DomainAssignmentDescriptor>(), EventModelDerivation.Default);

            var exported = WolverineEventModelExport.FromJson(WolverineEventModelExport.ToJson(model)).ShouldNotBeNull();

            var slice = exported.Slices.Single(x => x.Name == nameof(ReportClaim));
            slice.Label.ShouldBe("Schaden melden");
            slice.Elements.Single(x => x.Kind == EventModelElementKind.Event).Label.ShouldBe("Schaden gemeldet");

            var command = exported.ShapeOf(slice.CommandType!).ShouldNotBeNull();
            command.Type.Label.ShouldBe("Schaden melden");
            command.Fields.Select(x => (x.Name, x.Label)).ShouldBe([
                ("ClaimId", "Schadennummer"), ("PolicyNumber", "Versicherungsscheinnummer"), ("OccurredOn", null)
            ]);

            exported.ShapeOf(slice.EmittedEvents.Single())!.Find(nameof(ClaimReported.OccurredOn))!.Label.ShouldBe("Schadentag");
            exported.Shapes.Single(x => x.Type.Name == nameof(ClaimFile)).Find(nameof(ClaimFile.Adjuster))!.Label.ShouldBe("Sachbearbeitung");
        }
    }

    // The other outputs stay in code names for now. The EM Spec export above all: a board reads an element's title back as
    // a type name (bobcat import-event-model), so a label there would come back as a type named in the domain's language.
    public class event_model_labels_in_the_other_exports
    {
        private static readonly string[] Labels =
        [
            "Schaden melden", "Schadennummer", "Versicherungsscheinnummer", "Schaden gemeldet", "Schadentag", "Schadenakte",
            "Akte", "Sachbearbeitung"
        ];

        private static EventModelDescriptor labelledModel()
        {
            var builder = new EventModelBuilder();
            builder.InChapter("Claims");
            builder.Command<ReportClaim>().TriggeredBy(TriggerKind.Http).Emits<ClaimReported>();
            builder.View<ClaimFile>().From<ClaimReported>();

            return builder.Build("claims") with
            {
                Shapes = EventModelShapes.For([typeof(ReportClaim), typeof(ClaimReported), typeof(ClaimFile)], EventModelDerivation.Default)
            };
        }

        [Fact]
        public void the_model_itself_is_labelled()
        {
            var model = labelledModel();

            model.Slices.Single(x => x.Name == nameof(ReportClaim)).Elements
                .Single(x => x.Kind == EventModelElementKind.Command).Label.ShouldBe("Schaden melden");
            model.ShapeOf(JasperFx.Descriptors.TypeDescriptor.For(typeof(ReportClaim)))!.Find(nameof(ReportClaim.ClaimId))!.Label
                .ShouldBe("Schadennummer");
        }

        [Fact]
        public void the_emspec_export_titles_every_element_by_its_code_name()
        {
            var json = EventModelEmSpec.Render(labelledModel());

            foreach (var label in Labels) json.ShouldNotContain(label);
        }

        [Fact]
        public void bobcat_reads_the_emspec_export_back_with_the_code_names()
        {
            var board = EventModelersJsonReader.Read(EventModelEmSpec.Render(labelledModel()));

            board.Chapters.SelectMany(x => x.Steps)
                .Where(x => x.Kind is EmlangElementKind.Command or EmlangElementKind.Event or EmlangElementKind.View)
                .Select(x => $"{x.Kind} {x.Label}").Distinct()
                .ShouldBe(["Command ReportClaim", "Event ClaimReported", "View ClaimFile"]);

            board.Chapters[0].Steps.Single(x => x.Kind == EmlangElementKind.Command).Fields.Select(x => x.Name)
                .ShouldBe(["ClaimId", "PolicyNumber", "OccurredOn"]);
        }

        [Fact]
        public void the_mermaid_diagram_and_the_text_report_stay_in_code_names()
        {
            var model = labelledModel();
            var mermaid = EventModelMermaid.Render(model);
            var report = EventModelReport.Plain(model);

            mermaid.ShouldContain("cmd ReportClaim");
            report.ShouldContain("fields of ReportClaim: ClaimId: Guid");

            foreach (var label in Labels)
            {
                mermaid.ShouldNotContain(label);
                report.ShouldNotContain(label);
            }
        }
    }

    [EventModelLabel("Schaden melden")]
    public record ReportClaim(
        [EventModelLabel("Schadennummer")] Guid ClaimId,
        [property: EventModelLabel("Versicherungsscheinnummer")] string PolicyNumber,
        DateOnly OccurredOn);

    public record ReportClaimInPlainCode(Guid ClaimId, string PolicyNumber, DateOnly OccurredOn);

    [EventModelLabel("Schaden gemeldet")]
    public record ClaimReported([EventModelLabel("Schadennummer")] Guid ClaimId, [EventModelLabel("Schadentag")] DateOnly OccurredOn);

    [EventModelLabel("Schadenakte")]
    public class ClaimFile
    {
        [EventModelLabel("Akte")] public Guid Id { get; set; }

        [EventModelLabel("  Sachbearbeitung  ")] public string Adjuster = "";

        public string? Notes { get; set; }
    }

    public record ClaimSettled([EventModelLabel("Zahlbetrag")] [property: EventModelLabel("Betrag")] decimal Amount);

    [Kernel.EventModelLabel("Police verlängert")]
    public record PolicyRenewed(
        [Kernel.EventModelLabel("Policennummer")] string PolicyNumber,
        [Kernel.EventModelLabel(Label = "Verlängert am")] DateOnly RenewedOn,
        [Kernel.EventModelLabel("   ")] decimal Premium);

    public class ReportClaimHandler
    {
        public static ClaimReported Handle(ReportClaim command, [WriteModel] ClaimFile file) => new(command.ClaimId, command.OccurredOn);
    }
}

namespace CoreTests.Acceptance.EventModelLabels.Kernel
{
    /// <summary>
    ///     The label attribute a domain project declares itself, so that it references no framework. JasperFx matches it
    ///     by its name, with the label as the constructor's argument or as <see cref="Label" />.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Property | AttributeTargets.Field |
                    AttributeTargets.Parameter)]
    public sealed class EventModelLabelAttribute : Attribute
    {
        public EventModelLabelAttribute()
        {
        }

        public EventModelLabelAttribute(string label) => Label = label;

        public string? Label { get; set; }
    }
}
