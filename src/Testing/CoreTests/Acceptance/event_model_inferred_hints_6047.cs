using System.Text.Json;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModel4832;

// GH-6047 (jasperfx#1307, jasperfx#1308, JasperFx 3.19): a hint a definition marks .Inferred() is a guess, so
// scaffold reports one notice per guess under the import's codes and still scaffolds, the skeleton's TODO names the
// guess, and describe-event-model prints the InferredHint hotspots (which are not in slice.Hotspots) and a slice's
// rules, the specifications claiming each and its questions.
public class event_model_inferred_hints_6047
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Clinic").WithProvenance(EventModelProvenance.Declared);
    }

    private static Type? resolve(TypeDescriptor descriptor)
        => typeof(event_model_scaffold_4832).Assembly.GetTypes()
            .FirstOrDefault(x => x.Namespace == typeof(event_model_scaffold_4832).Namespace && x.Name == descriptor.Name);

    private static ScaffoldPlan plan(EventModelDescriptor model)
        => SliceScaffolder.Plan(model, new SliceScaffoldOptions
        {
            RootNamespace = "Clinic",
            ResolveType = resolve,
            FileExists = _ => false,
            FindSourceFile = _ => null
        });

    private static ScaffoldNotice[] inferred(ScaffoldPlan plan)
        => plan.Notices.Where(x => x.Code is EventModelInferredHints.InferredAgainst or EventModelInferredHints.InferredStreamStart
            or EventModelInferredHints.StreamStartUnknown or EventModelInferredHints.SeveralStreams
            or EventModelInferredHints.InferredPattern or EventModelInferredHints.InferredTrigger).ToArray();

    // ---------------------------------------------------------------- scaffold

    [Fact]
    public void an_inferred_against_is_reported_and_still_scaffolded_with_the_guess_in_the_todo()
    {
        var result = plan(declared(m =>
        {
            m.Slice("BookAppointment").TriggeredBy(TriggerKind.MessageHandler)
                .Command<ProposeAppointment>().StartsStream<Appointment>().Emits<AppointmentReminderScheduled>();
            m.Slice("ConfirmAppointment").TriggeredBy(TriggerKind.MessageHandler)
                .Command<ConfirmAppointmentRequest>().Against<Appointment>().Inferred().Emits<AppointmentConfirmed>();
        }));

        var notice = inferred(result).Single();
        notice.Code.ShouldBe(ScaffoldNoticeCodes.InferredAgainst);
        notice.Kind.ShouldBe(ScaffoldNoticeKind.Warning);
        notice.Subject.ShouldBe("ConfirmAppointment");
        notice.Message.ShouldContain("'decides against Appointment' is marked .Inferred() on the model: a guess, not a decision.");
        notice.Message.ShouldContain("Decide it, then delete .Inferred().");

        // Generation still proceeds, and the guess is in the file too
        var code = result.Files.Single(x => x.Code.Contains("ConfirmAppointmentRequest command")).Code;
        code.ShouldContain("public static AppointmentConfirmed? Handle(ConfirmAppointmentRequest command, [WriteModel] Appointment appointment)");
        code.ShouldContain("// TODO: inferred: decides against Appointment -- a guess on the model. Decide it, then delete .Inferred()");
        code.IndexOf("TODO: inferred:", StringComparison.Ordinal)
            .ShouldBeLessThan(code.IndexOf("Fill this in and delete the throw", StringComparison.Ordinal));
    }

    [Fact]
    public void an_inferred_against_on_a_stream_no_slice_starts_is_stream_start_unknown()
    {
        var result = plan(declared(m => m.Slice("ConfirmAppointment").TriggeredBy(TriggerKind.MessageHandler)
            .Command<ConfirmAppointmentRequest>().Against<Appointment>().Inferred().Emits<AppointmentConfirmed>()));

        var notice = inferred(result).Single();
        notice.Code.ShouldBe(ScaffoldNoticeCodes.StreamStartUnknown);
        notice.Message.ShouldContain("No slice in the model starts the Appointment stream");
        notice.Message.ShouldContain("declare .StartsStream<Appointment>() instead");
        result.Files.ShouldNotBeEmpty();
    }

    [Fact]
    public void an_inferred_stream_start_is_reported()
    {
        var result = plan(declared(m => m.Slice("BookAppointment").TriggeredBy(TriggerKind.MessageHandler)
            .Command<ProposeAppointment>().StartsStream<Appointment>().Inferred().Emits<AppointmentReminderScheduled>()));

        var notice = inferred(result).Single();
        notice.Code.ShouldBe(ScaffoldNoticeCodes.InferredStreamStart);
        notice.Message.ShouldContain("'starts the Appointment stream' is marked .Inferred()");
        result.Files.Single(x => x.Code.Contains("ProposeAppointment command")).Code
            .ShouldContain("// TODO: inferred: starts the Appointment stream");
    }

    [Fact]
    public void two_inferred_streams_are_each_reported_and_once_more_as_several_streams()
    {
        var result = plan(declared(m => m.Slice("AcceptHomeCheckAssignment").TriggeredBy(TriggerKind.MessageHandler)
            .Command<AcceptHomeCheckAssignment>()
            .Against<HomeCheck>().Inferred()
            .Against<VolunteerApplication>().Inferred()
            .Emits<HomeCheckAssignmentAccepted>()));

        var notices = inferred(result);
        notices.Select(x => x.Code).ShouldBe([
            ScaffoldNoticeCodes.StreamStartUnknown, ScaffoldNoticeCodes.StreamStartUnknown, ScaffoldNoticeCodes.SeveralStreams
        ]);
        notices.Last().Message.ShouldContain("'decides against HomeCheck', 'decides against VolunteerApplication'");
    }

    [Fact]
    public void an_inferred_decider_is_several_streams()
    {
        var result = plan(declared(m => m.Slice("ReserveSeat").TriggeredBy(TriggerKind.MessageHandler)
            .Command<ReserveSeat>().DcbModel<SeatAvailability>().Inferred().Emits<SeatReserved>()));

        var notice = inferred(result).Single();
        notice.Code.ShouldBe(ScaffoldNoticeCodes.SeveralStreams);
        notice.Message.ShouldContain("'decides through the DCB model SeatAvailability'");
    }

    [Fact]
    public void an_inferred_pattern_and_trigger_are_reported()
    {
        var result = plan(declared(m => m.Command<ConfirmAppointmentRequest>().Inferred()
            .TriggeredBy(TriggerKind.MessageHandler).Inferred()
            .Against<Appointment>().Emits<AppointmentConfirmed>()));

        inferred(result).Select(x => x.Code).ShouldBe([ScaffoldNoticeCodes.InferredPattern, ScaffoldNoticeCodes.InferredTrigger]);
    }

    [Fact]
    public void an_inferred_chapter_default_names_the_marker_after_for_aggregate()
    {
        var result = plan(declared(m =>
        {
            m.ForAggregate<Appointment>().Inferred();
            m.Command<ConfirmAppointmentRequest>().TriggeredBy(TriggerKind.MessageHandler).Emits<AppointmentConfirmed>();
        }));

        var notice = inferred(result).Single();
        notice.Message.ShouldContain("then delete the .Inferred() after ForAggregate.");
        result.Files.Single(x => x.Code.Contains("ConfirmAppointmentRequest command")).Code
            .ShouldContain("// TODO: inferred: decides against Appointment -- a guess on the model. Decide it, then delete the .Inferred() after ForAggregate");
    }

    [Fact]
    public void deleting_the_marker_is_the_decision()
    {
        var result = plan(declared(m => m.Slice("ConfirmAppointment").TriggeredBy(TriggerKind.MessageHandler)
            .Command<ConfirmAppointmentRequest>().Against<Appointment>().Emits<AppointmentConfirmed>()));

        inferred(result).ShouldBeEmpty();
        result.Files.ShouldAllBe(x => !x.Code.Contains("TODO: inferred:"));
    }

    [Fact]
    public void the_json_carries_each_guess_under_its_code()
    {
        var result = plan(declared(m => m.Slice("ConfirmAppointment").TriggeredBy(TriggerKind.MessageHandler)
            .Command<ConfirmAppointmentRequest>().Against<Appointment>().Inferred().Emits<AppointmentConfirmed>()));

        using var json = JsonDocument.Parse(SliceScaffolder.ToJson(result, "Clinic", ".", dryRun: true));
        var notice = json.RootElement.GetProperty("notices").EnumerateArray()
            .Single(x => x.GetProperty("code").GetString() == "stream-start-unknown");
        notice.GetProperty("kind").GetString().ShouldBe("Warning");
        notice.GetProperty("subject").GetString().ShouldBe("ConfirmAppointment");
    }

    [Fact]
    public void code_that_agrees_with_the_guess_does_not_clear_it_but_says_so()
    {
        var declaredModel = declared(m => m.Slice("ConfirmAppointment").TriggeredBy(TriggerKind.MessageHandler)
            .Command<ConfirmAppointmentRequest>().Against<Appointment>().Inferred().Emits<AppointmentConfirmed>());

        var derivedBuilder = new EventModelBuilder();
        derivedBuilder.Slice("ConfirmAppointment").TriggeredBy(TriggerKind.MessageHandler)
            .Command<ConfirmAppointmentRequest>().Against<Appointment>().Emits<AppointmentConfirmed>();
        var derived = derivedBuilder.Build("Clinic").WithProvenance(EventModelProvenance.Derived);

        var merged = EventModelDescriptor.Merge("Clinic", [declaredModel, derived]);
        var slice = merged.Slices.Single(x => x.Name == "ConfirmAppointment");

        // jasperfx#1308: the hotspot clears only when the marker is deleted; agreeing code changes its text
        slice.InferredHintHotspots.Single().Text.ShouldContain("the Derived model agrees");
        var finding = EventModelInferredHints.For(merged, slice).Single();
        finding.Message.ShouldContain("The code already agrees, so deleting the marker confirms it.");
    }

    // ---------------------------------------------------------------- describe-event-model

    private static EventModelDescriptor exampleMapped(bool inferred = true) => declared(m =>
    {
        var slice = m.Slice("ConfirmAppointment").InChapter("Scheduling").TriggeredBy(TriggerKind.MessageHandler)
            .Command<ConfirmAppointmentRequest>();
        slice = inferred ? slice.Against<Appointment>().Inferred() : slice.Against<Appointment>();
        slice.Emits<AppointmentConfirmed>()
            .Rule("Only a proposed appointment can be confirmed")
            .Rule("A cancelled appointment stays cancelled")
            .Question("Can a volunteer confirm their own home check?")
            .LinksToSpecification("ConfirmAppointment/appointment confirmed",
                new SpecificationBody { Rule = "Only a proposed appointment can be confirmed" })
            .LinksToSpecification("ConfirmAppointment/twice");
    });

    [Fact]
    public void describe_prints_the_inferred_hint_hotspot_and_deleting_the_marker_removes_it()
    {
        var text = EventModelReport.Plain(exampleMapped()).ReplaceLineEndings("\n");
        text.ShouldContain("! InferredHint: Against Appointment is inferred: a guess, not a decision. Decide it, then delete .Inferred()");

        // --hotspots-only keeps a slice whose only open question is an inferred hint
        var report = EventModelReport.Slices(exampleMapped(), new EventModelReportFilter(HotspotsOnly: true)).Single();
        report.Hotspots.ShouldContain(x => x.StartsWith("InferredHint: "));

        EventModelReport.Plain(exampleMapped(inferred: false)).ShouldNotContain("InferredHint");
    }

    [Fact]
    public void describe_prints_the_rules_the_specifications_claiming_each_and_the_questions()
    {
        var text = EventModelReport.Plain(exampleMapped()).ReplaceLineEndings("\n");

        text.ShouldContain("""
                                 rule: Only a proposed appointment can be confirmed
                                   example: ConfirmAppointment/appointment confirmed
                                 rule: A cancelled appointment stays cancelled  (no examples)
                                 examples with no rule: ConfirmAppointment/twice
                                 question: Can a volunteer confirm their own home check?
                           """.ReplaceLineEndings("\n"));

        // The question is a Prose hotspot said as one; the rule nobody has an example for is a rule hotspot
        text.ShouldContain("! Question: Can a volunteer confirm their own home check?");
        text.ShouldContain("! UnclaimedRule: ");
    }

    [Fact]
    public void five_rules_say_the_slice_is_a_candidate_to_split()
    {
        var model = declared(m => m.Slice("ConfirmAppointment").TriggeredBy(TriggerKind.MessageHandler)
            .Command<ConfirmAppointmentRequest>().Against<Appointment>().Emits<AppointmentConfirmed>()
            .Rule("one").Rule("two").Rule("three").Rule("four").Rule("five"));

        EventModelReport.Plain(model).ShouldContain("split?: 5 rules, a candidate to split into more than one slice");
    }

    [Fact]
    public void the_exported_json_carries_the_inferred_hints_rules_and_questions()
    {
        var json = JsonSerializer.Serialize(exampleMapped(), WolverineEventModelExport.SerializerOptions);

        json.ShouldContain("\"inferredHints\"");
        json.ShouldContain("\"inferredHintHotspots\"");
        json.ShouldContain("\"exampleMap\"");
        json.ShouldContain("Only a proposed appointment can be confirmed");
        json.ShouldContain("\"isQuestion\": true");

        JsonSerializer.Serialize(exampleMapped(inferred: false), WolverineEventModelExport.SerializerOptions)
            .ShouldNotContain("Against Appointment is inferred");
    }
}
