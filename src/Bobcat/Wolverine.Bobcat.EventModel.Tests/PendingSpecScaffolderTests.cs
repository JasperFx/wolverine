using System.Xml.Linq;
using Bobcat.EventModel;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Bobcat.EventModel.Tests.Clinic;
using Wolverine.Configuration.EventModeling.Scaffolding;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6009: <c>scaffold --pending-specs</c> writes one pending specification per declared-only slice and one per
/// refusal it declares, through the writer <c>write-specs</c> uses, from the model alone.
/// </summary>
public class PendingSpecScaffolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wolverine-pending-specs-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string output => Path.Combine(_root, "Clinic");
    private string specs => Path.Combine(_root, "Clinic.Specs");

    internal static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Clinic").WithProvenance(EventModelProvenance.Declared);
    }

    internal static Type? resolve(TypeDescriptor descriptor)
        => typeof(Appointment).Assembly.GetTypes().FirstOrDefault(x => x.Namespace == typeof(Appointment).Namespace && x.Name == descriptor.Name);

    /// <summary>The request the scaffold command builds: the model, the plan it made for it, and where things go.</summary>
    internal static PendingSpecRequest request(EventModelDescriptor model, string output, bool dryRun = false, bool wolverineHttp = true,
        string? specsOut = null, string? specsNamespace = null, string? store = "marten", StreamIdentity? streamIdentity = null)
        => new()
        {
            Model = model,
            Plan = SliceScaffolder.Plan(model, new SliceScaffoldOptions
            {
                RootNamespace = "Clinic", ResolveType = resolve, WolverineHttp = wolverineHttp, StreamIdentity = streamIdentity
            }),
            RootNamespace = "Clinic",
            OutputDirectory = output,
            SpecsDirectory = specsOut,
            SpecsNamespace = specsNamespace,
            ResolveType = resolve,
            WolverineHttp = wolverineHttp,
            Store = store,
            StreamIdentity = streamIdentity,
            DryRun = dryRun,
        };

    private PendingSpecPlan plan(Action<EventModelBuilder> configure, bool wolverineHttp = true)
        => PendingSpecScaffolder.Plan(request(declared(configure), output, wolverineHttp: wolverineHttp));

    private static string fileOf(PendingSpecPlan plan, string slice) => plan.Files.Single(x => x.Path.EndsWith($"{slice}.cs", StringComparison.Ordinal)).Content;

    internal static void scheduling(EventModelBuilder m)
    {
        m.Slice("BookAppointment").InChapter("Scheduling").TriggeredBy(TriggerKind.MessageHandler)
            .Command<BookAppointment>().StartsStream<Appointment>().Emits<AppointmentBooked>();

        m.Slice("ConfirmAppointment").InChapter("Scheduling").TriggeredBy(TriggerKind.MessageHandler)
            .Command<ConfirmAppointment>().Against<Appointment>().Emits<AppointmentConfirmed>()
            .Refuses("Appointment is already confirmed")
            .Refuses("The slot has been taken");
    }

    // ---------------------------------------------------------------- a command slice

    [Fact]
    public void a_command_slice_with_two_refusals_gets_three_pending_specifications()
    {
        var result = plan(scheduling);

        result.Specs.Where(x => x.Spec.Slice == "ConfirmAppointment").Select(x => x.Spec).ShouldBe(
        [
            new PendingSpec("ConfirmAppointment", "ConfirmAppointment/confirm appointment", "confirm_appointment", null),
            new PendingSpec("ConfirmAppointment", "ConfirmAppointment/appointment is already confirmed", "appointment_is_already_confirmed", "Appointment is already confirmed"),
            new PendingSpec("ConfirmAppointment", "ConfirmAppointment/the slot has been taken", "the_slot_has_been_taken", "The slot has been taken"),
        ]);

        // The whole file: the stream has to exist, so it is given what the slice that starts it emits. GH-6621: no banner,
        // the class is {slice}_specs, and a refusal the model gives no example of says what it still needs
        fileOf(result, "ConfirmAppointment").ShouldBe(
            """
            namespace Clinic.Specs.Scheduling;

            [BobcatFeature("ConfirmAppointment")]
            [BobcatSlice(SliceType = typeof(ConfirmAppointment))]
            public class confirm_appointment_specs(AppFixture app) : ClinicSpec(app)
            {
                [BobcatSpec(Pending = true)]
                public async Task confirm_appointment()
                {
                    var theAppointment = Guid.CreateVersion7();

                    await GivenEvents<Appointment>(theAppointment, Booked());

                    await WhenReceived(Specify<ConfirmAppointment>());

                    ThenEvents(typeof(AppointmentConfirmed));
                }

                [BobcatSpec(Pending = true)]
                public async Task appointment_is_already_confirmed()
                {
                    // TODO: the events that make this refusal true

                    var theAppointment = Guid.CreateVersion7();

                    await GivenEvents<Appointment>(theAppointment, Booked());

                    await WhenReceived(Specify<ConfirmAppointment>());

                    ThenRefusedWith("Appointment is already confirmed");
                    ThenNoEvents();
                }

                [BobcatSpec(Pending = true)]
                public async Task the_slot_has_been_taken()
                {
                    // TODO: the events that make this refusal true

                    var theAppointment = Guid.CreateVersion7();

                    await GivenEvents<Appointment>(theAppointment, Booked());

                    await WhenReceived(Specify<ConfirmAppointment>());

                    ThenRefusedWith("The slot has been taken");
                    ThenNoEvents();
                }
            }

            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void a_stream_start_slice_arranges_nothing()
    {
        var code = fileOf(plan(scheduling), "BookAppointment");

        code.ShouldNotContain("GivenEvents");
        code.ShouldNotContain("var the");
        code.ShouldContain(
            """
                public async Task book_appointment()
                {
                    await WhenReceived(Specify<BookAppointment>());

                    await ThenStreamIsStartedWithEvents<Appointment>(Specify<AppointmentBooked>());
                }
            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void a_stream_nothing_in_the_model_starts_is_said_and_not_arranged()
    {
        var code = fileOf(plan(m => m.Slice("ConfirmAppointment").TriggeredBy(TriggerKind.MessageHandler)
            .Command<ConfirmAppointment>().Against<Appointment>().Emits<AppointmentConfirmed>()), "ConfirmAppointment");

        // GH-6621: stream starts are never inferred, and the TODO says what to arrange or declare
        code.ShouldContain("// TODO: arrange the events the Appointment stream already has; no slice declares .StartsStream<Appointment>()");
        code.ShouldNotContain("GivenEvents");
        code.ShouldContain("ThenEvents(typeof(AppointmentConfirmed));");
        code.ShouldNotContain("ThenStreamIsStartedWithEvents");
    }

    [Fact]
    public void every_emitted_event_is_expected_by_type_and_a_published_message_as_sent()
    {
        var code = fileOf(plan(m =>
        {
            scheduling(m);
            m.Slice("CancelAppointment").TriggeredBy(TriggerKind.MessageHandler)
                .Command<CancelAppointment>().Against<Appointment>().Emits<AppointmentCancelled>().Emits<AppointmentConfirmed>()
                .Publishes<SendReminder>();
        }), "CancelAppointment");

        code.ShouldContain("ThenEvents(typeof(AppointmentCancelled), typeof(AppointmentConfirmed));");
        code.ShouldContain("ThenMessageSent<SendReminder>();");
    }

    [Fact]
    public void a_command_that_declares_nothing_it_emits_is_expected_to_succeed_and_append_nothing()
    {
        var code = fileOf(plan(m => m.Slice("CancelAppointment").TriggeredBy(TriggerKind.MessageHandler).NoAggregate()
            .Command<CancelAppointment>()), "CancelAppointment");

        code.ShouldContain("await WhenReceived(Specify<CancelAppointment>());\n\n        ThenTheActSucceeded();\n        ThenNoEvents();");
    }

    // ---------------------------------------------------------------- the act agrees with the skeleton scaffold writes

    [Fact]
    public void an_http_command_is_posted_at_the_route_scaffold_writes_and_refuses_with_problem_details()
    {
        void model(EventModelBuilder m)
        {
            scheduling(m);
            m.Slice("CancelAppointment").InChapter("Scheduling").TriggeredBy(TriggerKind.Http)
                .Command<CancelAppointment>().Against<Appointment>().Emits<AppointmentCancelled>()
                .Refuses("Too late to cancel");
        }

        var result = plan(model);
        var code = fileOf(result, "CancelAppointment");

        // The same route the endpoint skeleton gets
        request(declared(model), output).Plan.Files.Single(x => x.RelativePath.EndsWith("CancelAppointment.cs")).Code
            .ShouldContain("[WolverinePost(\"/api/cancel-appointment\")]");

        code.ShouldContain("public class cancel_appointment_specs(AppFixture app) : ClinicHttpSpec(app)");
        code.ShouldContain("await WhenPosted(Specify<CancelAppointment>(), \"/api/cancel-appointment\");");
        // GH-6649: the endpoint's Validate yields the reason, which the 400 ProblemDetails carries in "errors"; ThenRefusedWith
        // finds it there (or in a detail), and binds the reason to the model's refusal
        code.ShouldContain("ThenRefusedWith(\"Too late to cancel\");");
        code.ShouldNotContain("ThenRefusedWithProblem");
    }

    [Fact]
    public void an_http_command_in_an_application_that_maps_no_endpoints_is_not_written_against_types_nothing_wrote()
    {
        // scaffold writes no endpoint there, and a message handler only when the slice says so: the act follows it
        var code = fileOf(plan(m =>
        {
            scheduling(m);
            m.Slice("CancelAppointment").TriggeredBy(TriggerKind.Http).Command<CancelAppointment>().Against<Appointment>().Emits<AppointmentCancelled>();
        }, wolverineHttp: false), "CancelAppointment");

        code.ShouldContain("await WhenReceived(Specify<CancelAppointment>());");
        code.ShouldContain(": ClinicSpec(app)");
    }

    [Fact]
    public void a_human_triggered_command_is_posted_at_the_endpoint_its_skeleton_is()
    {
        // GH-6085: a person's command is scaffolded as the HTTP endpoint a screen posts to
        var code = fileOf(plan(m =>
        {
            scheduling(m);
            m.Slice("CancelAppointment").TriggeredBy(TriggerKind.Human).Command<CancelAppointment>().Against<Appointment>().Emits<AppointmentCancelled>();
        }), "CancelAppointment");

        code.ShouldContain("await WhenPosted(Specify<CancelAppointment>()");
        code.ShouldContain("\"/api/cancel-appointment\"");
        code.ShouldNotContain("WhenReceived");
    }

    // ---------------------------------------------------------------- the other patterns

    [Fact]
    public void a_view_is_given_the_events_it_folds_and_read_by_the_key_of_their_stream()
    {
        var code = fileOf(plan(m =>
        {
            scheduling(m);
            m.Slice("AppointmentCalendar").Pattern(SlicePattern.View)
                .Produces<AppointmentCalendar>().From<AppointmentConfirmed>().From<AppointmentBooked>();
        }), "AppointmentCalendar");

        // What starts the stream comes first, whatever order the view declares them in
        code.ShouldContain(
            """
                    var theAppointment = Guid.CreateVersion7();

                    await GivenEvents<Appointment>(theAppointment,
                        Booked(),
                        Confirmed());

                    await ThenSingleReadModel<AppointmentCalendar>();
            """.ReplaceLineEndings("\n"));
        code.ShouldContain("[BobcatSlice(SliceType = typeof(AppointmentCalendar))]");
    }

    [Fact]
    public void an_automation_receives_its_trigger_and_sends_what_it_publishes()
    {
        var code = fileOf(plan(m => m.Slice("RemindPatient").Pattern(SlicePattern.Automation)
            .On<AppointmentConfirmed>().Publishes<SendReminder>()), "RemindPatient");

        code.ShouldContain("[BobcatSlice(SliceName = \"RemindPatient\")]");
        code.ShouldContain("await WhenReceived(Specify<AppointmentConfirmed>());\n\n        ThenMessageSent<SendReminder>();");
    }

    [Fact]
    public void an_automation_issuing_its_own_command_receives_the_event_and_expects_what_the_command_caused()
    {
        // GH-6602: scaffold writes the event's handler issuing ConfirmAppointment and the command's handler appending
        // AppointmentConfirmed, so the specification acts with the event and reads the events from the cascade
        var code = fileOf(plan(m => m.Automation("ConfirmOnBooking").On<AppointmentBooked>()
            .Command<ConfirmAppointment>().Against<Appointment>().Emits<AppointmentConfirmed>()), "ConfirmOnBooking");

        code.ShouldContain("// ConfirmOnBooking is an Automation, triggered by \"AppointmentBooked\"");
        code.ShouldContain("""
                                   await WhenReceived(Specify<AppointmentBooked>());

                                   ThenCaused<AppointmentConfirmed>();
                                   ThenMessageSent<ConfirmAppointment>();
                           """.ReplaceLineEndings("\n"));
        code.ShouldNotContain("WhenReceived(Specify<ConfirmAppointment>())");
        code.ShouldNotContain("ThenEvents(");
    }

    [Fact]
    public void an_http_query_reads_at_the_route_scaffold_writes_with_the_stream_it_arranged()
    {
        var code = fileOf(plan(m =>
        {
            scheduling(m);
            m.Slice("GetAppointment").Pattern(SlicePattern.Query).TriggeredBy(TriggerKind.Http).Reads<Appointment>();
        }), "GetAppointment");

        code.ShouldContain("// TODO: what the response holds");
        code.ShouldContain("await GivenEvents<Appointment>(theAppointment, Booked());");
        code.ShouldContain("var response = await WhenReading<Appointment>(\"/api/appointment/{id}\", theAppointment);");
    }

    [Fact]
    public void a_message_query_receives_the_query_message_scaffold_stubs_and_binds_to_it_by_type()
    {
        var code = fileOf(plan(m => m.Slice("FindCalendar").Pattern(SlicePattern.Query).TriggeredBy(TriggerKind.MessageHandler)
            .Reads<AppointmentCalendar>()), "FindCalendar");

        // Bobcat refuses a slice named by a string when a type has that name (BOBCAT024)
        code.ShouldContain("[BobcatSlice(SliceType = typeof(FindCalendar))]");
        code.ShouldContain("// TODO: what the AppointmentCalendar the query answers with holds");
        code.ShouldContain("await WhenReceived(Specify<FindCalendar>());");
    }

    // ---------------------------------------------------------------- GH-6509: a stream keyed by a natural key

    internal static void practitioners(EventModelBuilder m)
    {
        m.Slice("RegisterPractitioner").InChapter("Staff").TriggeredBy(TriggerKind.MessageHandler)
            .Command<RegisterPractitioner>().StartsStream<Practitioner>().Emits<PractitionerRegistered>();

        m.Slice("SuspendPractitioner").InChapter("Staff").TriggeredBy(TriggerKind.MessageHandler)
            .Command<SuspendPractitioner>().Against<Practitioner>().Emits<PractitionerSuspended>()
            .Refuses("The practitioner is already suspended");
    }

    internal static void rooms(EventModelBuilder m)
    {
        m.Aggregate<Room>().IdentifiedBy<RoomCode>();

        m.Slice("OpenRoom").InChapter("Rooms").TriggeredBy(TriggerKind.MessageHandler)
            .Command<OpenRoom>().StartsStream<Room>().Emits<RoomOpened>();

        m.Slice("CloseRoom").InChapter("Rooms").TriggeredBy(TriggerKind.MessageHandler)
            .Command<CloseRoom>().Against<Room>().Emits<RoomClosed>();
    }

    [Fact]
    public void the_stream_key_is_the_identity_scaffold_reads_unwrapped()
    {
        var model = declared(m =>
        {
            scheduling(m);
            practitioners(m);
            rooms(m);
        });

        Type keyOf(string aggregate)
            => SliceScaffolder.StreamKeyOf(model, model.Slices.SelectMany(x => x.AggregateTypes).First(x => x.Name == aggregate), resolve);

        // The class's own Id, a declared strong-typed id over a string, and a Guid
        keyOf("Practitioner").ShouldBe(typeof(string));
        keyOf("Room").ShouldBe(typeof(string));
        keyOf("Appointment").ShouldBe(typeof(Guid));

        PendingSpecScaffolder.StringKeyedStreams(model, resolve).ShouldBe(["Practitioner", "Room"], ignoreOrder: true);
    }

    [Fact]
    public void a_stream_keyed_by_a_string_is_arranged_with_a_string_and_not_a_minted_guid()
    {
        var code = fileOf(plan(practitioners), "SuspendPractitioner").ReplaceLineEndings("\n");

        code.ShouldNotContain("Guid.CreateVersion7()");
        code.ShouldContain(
            """
                public async Task suspend_practitioner()
                {
                    var thePractitioner = "practitioner-1";

                    await GivenEvents<Practitioner>(thePractitioner, Registered());

                    await WhenReceived(Specify<SuspendPractitioner>());

                    ThenEvents(typeof(PractitionerSuspended));
                }
            """.ReplaceLineEndings("\n"));

        // The refusal's specification arranges the same stream the same way
        code.ShouldContain(
            """
                public async Task the_practitioner_is_already_suspended()
                {
                    // TODO: the events that make this refusal true

                    var thePractitioner = "practitioner-1";
            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void a_stream_keyed_by_a_declared_strong_typed_id_over_a_string_is_arranged_with_a_string()
    {
        var code = fileOf(plan(rooms), "CloseRoom");

        code.ShouldNotContain("Guid.CreateVersion7()");
        code.ShouldContain("var theRoom = \"room-1\";");
        code.ShouldContain("await GivenEvents<Room>(theRoom, Opened());");
    }

    [Fact]
    public void a_view_and_a_query_over_a_string_keyed_stream_read_it_by_the_string()
    {
        var result = plan(m =>
        {
            practitioners(m);
            m.Slice("PractitionerRoster").Pattern(SlicePattern.View).Produces<PractitionerRoster>().From<PractitionerRegistered>();
            m.Slice("GetPractitioner").Pattern(SlicePattern.Query).TriggeredBy(TriggerKind.Http).Reads<Practitioner>();
        });

        var view = fileOf(result, "PractitionerRoster");
        view.ShouldNotContain("Guid.CreateVersion7()");
        view.ShouldContain("var thePractitioner = \"practitioner-1\";");
        // GH-6621 (GH-6610): a single-stream view is read off the scenario's stream, whatever its lifecycle
        view.ShouldContain("await ThenSingleReadModel<PractitionerRoster>();");

        var query = fileOf(result, "GetPractitioner");
        query.ShouldNotContain("Guid.CreateVersion7()");
        query.ShouldContain("var response = await WhenReading<Practitioner>(\"/api/practitioner/{id}\", thePractitioner);");
    }

    [Fact]
    public void a_guid_stream_beside_a_string_keyed_one_keeps_its_minted_guid()
    {
        var result = plan(m =>
        {
            scheduling(m);
            practitioners(m);
        });

        fileOf(result, "ConfirmAppointment").ShouldContain("var theAppointment = Guid.CreateVersion7();");
        fileOf(result, "SuspendPractitioner").ShouldContain("var thePractitioner = \"practitioner-1\";");
    }

    // ---------------------------------------------------------------- GH-6531: a store that keys streams by a string

    internal static void lockers(EventModelBuilder m)
    {
        m.Slice("RentLocker").InChapter("Lockers").TriggeredBy(TriggerKind.MessageHandler)
            .Command("RentLocker").StartsStream("Locker").Emits("LockerRented");

        m.Slice("ReturnLocker").InChapter("Lockers").TriggeredBy(TriggerKind.MessageHandler)
            .Command("ReturnLocker").Against("Locker").Emits("LockerReturned");
    }

    [Fact]
    public void a_string_identity_store_arranges_a_stream_with_no_aggregate_class_with_a_string()
    {
        var model = declared(lockers);

        PendingSpecScaffolder.StringKeyedStreams(model, resolve, StreamIdentity.AsString).ShouldBe(["Locker"]);
        PendingSpecScaffolder.StringKeyedStreams(model, resolve).ShouldBeEmpty();

        var code = fileOf(PendingSpecScaffolder.Plan(request(model, output, streamIdentity: StreamIdentity.AsString)), "ReturnLocker");

        code.ShouldNotContain("Guid.CreateVersion7()");
        code.ShouldContain("var theLocker = \"locker-1\";");
        code.ShouldContain("await GivenEvents<Locker>(theLocker, Rented());");
    }

    [Fact]
    public void a_guid_identity_store_keeps_the_minted_guid()
    {
        var code = fileOf(PendingSpecScaffolder.Plan(request(declared(lockers), output, streamIdentity: StreamIdentity.AsGuid)), "ReturnLocker");

        code.ShouldContain("var theLocker = Guid.CreateVersion7();");
    }

    // ---------------------------------------------------------------- what gets nothing

    [Fact]
    public void a_slice_with_a_specification_bound_on_the_model_gets_nothing()
    {
        var result = plan(m =>
        {
            scheduling(m);
            m.Slice("CancelAppointment").TriggeredBy(TriggerKind.MessageHandler)
                .Command<CancelAppointment>().Against<Appointment>().Emits<AppointmentCancelled>()
                .Refuses("Too late to cancel")
                .LinksToSpecification("CancelAppointment/cancels a booked appointment");
        });

        result.Specs.ShouldNotContain(x => x.Spec.Slice == "CancelAppointment");
        result.Files.ShouldNotContain(x => x.Path.EndsWith("CancelAppointment.cs"));

        var notice = result.Skipped.Single();
        notice.Code.ShouldBe(ScaffoldNoticeCodes.PendingSpecSkipped);
        notice.Kind.ShouldBe(ScaffoldNoticeKind.Skipped);
        notice.Subject.ShouldBe("CancelAppointment");
        notice.Message.ShouldContain("'CancelAppointment/cancels a booked appointment'");
    }

    [Fact]
    public void a_slice_whose_feature_the_spec_project_already_specifies_gets_nothing_wherever_its_class_is()
    {
        Directory.CreateDirectory(Path.Combine(specs, "Moved"));
        File.WriteAllText(Path.Combine(specs, "Moved", "Confirming.cs"),
            """
            namespace Clinic.Specs;

            [BobcatFeature("ConfirmAppointment")]
            public class confirming(AppFixture app) : ClinicSpec(app)
            {
                [Fact]
                public async Task confirms_a_booked_appointment() { }
            }
            """);

        var result = plan(scheduling);

        result.Specs.Select(x => x.Spec.Slice).Distinct().ShouldBe(["BookAppointment"]);
        var notice = result.Skipped.Single();
        notice.Subject.ShouldBe("ConfirmAppointment");
        notice.Path.ShouldBe("../Clinic.Specs/Moved/Confirming.cs");
    }

    [Fact]
    public void a_slice_with_code_behind_it_is_not_declared_only_and_gets_nothing()
    {
        var builder = new EventModelBuilder();
        scheduling(builder);
        var declaredModel = builder.Build("Clinic").WithProvenance(EventModelProvenance.Declared);
        var implemented = EventModelSliceDescriptor.Named("ConfirmAppointment") with
        {
            CommandType = TypeDescriptor.For(typeof(ConfirmAppointment)),
            HandlerType = TypeDescriptor.For(typeof(Appointment)),
        };
        var derived = new EventModelDescriptor("Clinic", [implemented]).WithProvenance(EventModelProvenance.Derived);
        var merged = EventModelDescriptor.Merge("Clinic", [declaredModel, derived]);

        var result = PendingSpecScaffolder.Plan(request(merged, output));

        result.Specs.Select(x => x.Spec.Slice).Distinct().ShouldBe(["BookAppointment"]);
        result.Skipped.ShouldBeEmpty();
    }

    [Fact]
    public void a_type_declared_by_name_is_named_only_when_the_scaffold_wrote_it()
    {
        void model(EventModelBuilder m)
        {
            scheduling(m);

            // scaffolded: its handler file stubs the command and the event
            m.Slice("Reschedule").InChapter("Scheduling").TriggeredBy(TriggerKind.MessageHandler)
                .Command("RescheduleAppointment").Against<Appointment>().Emits("AppointmentRescheduled");

            // no trigger, so scaffold writes nothing for it and RecordNoShow exists nowhere
            m.Slice("NoShow").Command("RecordNoShow").Against<Appointment>().Emits<AppointmentCancelled>();
        }

        var result = plan(model);

        fileOf(result, "Reschedule").ShouldContain("await WhenReceived(Specify<RescheduleAppointment>());");
        fileOf(result, "Reschedule").ShouldContain("ThenEvents(typeof(AppointmentRescheduled));");

        // The stubs land in the chapter's namespace, which the specifications then need
        var usings = result.Files.Single(x => x.Path == EmlangSpecWriter.GlobalUsingsFile).Content;
        usings.ShouldContain("global using Clinic.Scheduling;");
        usings.ShouldContain("global using Wolverine.Bobcat.EventModel.Tests.Clinic;");

        var notice = result.Skipped.Single();
        notice.Subject.ShouldBe("NoShow");
        notice.Message.ShouldContain("would name RecordNoShow, which is declared by name only and the scaffold did not write");
    }

    [Fact]
    public void two_reasons_that_would_share_a_method_name_are_numbered()
    {
        var result = plan(m =>
        {
            scheduling(m);
            m.Slice("CancelAppointment").TriggeredBy(TriggerKind.MessageHandler)
                .Command<CancelAppointment>().Against<Appointment>().Emits<AppointmentCancelled>()
                .Refuses("Too late!").Refuses("Too late?").Refuses("Cancel appointment");
        });

        result.Specs.Where(x => x.Spec.Slice == "CancelAppointment").Select(x => x.Spec.Method)
            .ShouldBe(["cancel_appointment", "too_late", "too_late_2", "cancel_appointment_2"]);
    }

    // ---------------------------------------------------------------- where it goes

    [Fact]
    public void the_spec_project_is_a_sibling_of_the_output_named_for_the_spec_namespace_as_write_specs_resolves_it()
    {
        var byDefault = plan(scheduling);
        byDefault.SpecsNamespace.ShouldBe("Clinic.Specs");
        byDefault.SpecsDirectory.ShouldBe(Path.GetFullPath(specs));

        var named = PendingSpecScaffolder.Plan(request(declared(scheduling), output, specsNamespace: "Clinic.Behaviour"));
        named.SpecsDirectory.ShouldBe(Path.GetFullPath(Path.Combine(_root, "Clinic.Behaviour")));
        fileOf(named, "ConfirmAppointment").ShouldContain("namespace Clinic.Behaviour.Scheduling;");

        var elsewhere = PendingSpecScaffolder.Plan(request(declared(scheduling), output, specsOut: Path.Combine(_root, "tests", "Specs")));
        elsewhere.SpecsDirectory.ShouldBe(Path.GetFullPath(Path.Combine(_root, "tests", "Specs")));
        elsewhere.SpecsNamespace.ShouldBe("Clinic.Specs");
    }

    // ---------------------------------------------------------------- on disk

    private void writeApp()
    {
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "Clinic.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="WolverineFx" Version="7.0.0" />
                <PackageReference Include="WolverineFx.RuntimeCompilation" Version="7.0.0" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(output, "Program.cs"), "var app = WebApplication.CreateBuilder(args).Build();\napp.Run();\npublic partial class Program;\n");
    }

    private static readonly string[] SpecFiles =
    [
        "Scheduling/BookAppointment.cs",
        "Scheduling/ConfirmAppointment.cs",
        "Givens/AppointmentEvents.cs",
        "GlobalUsings.cs",
        "TestSupport.cs",
        "Clinic.Specs.csproj",
        "AssemblyAttributes.cs",
        "global.json",
    ];

    [Fact]
    public void the_specifications_and_the_spec_project_around_them_are_written_and_each_is_reported()
    {
        writeApp();

        var result = new PendingSpecScaffolder().Scaffold(request(declared(scheduling), output));

        foreach (var file in SpecFiles) File.Exists(Path.Combine(specs, file)).ShouldBeTrue(file);
        result.Files.Select(x => x.RelativePath).ShouldBe(SpecFiles.Select(x => "../Clinic.Specs/" + x), ignoreOrder: true);
        result.Files.ShouldAllBe(x => x.Mode == null && x.AppendClass == null && x.InsertInto == null);

        // One notice per skeleton, like every other scaffolded file
        var skeletons = result.Notices.Where(x => x.Code == ScaffoldNoticeCodes.PendingSpec).ToList();
        skeletons.ShouldAllBe(x => x.Kind == ScaffoldNoticeKind.Wrote);
        skeletons.Select(x => x.ToString()).ShouldBe(
        [
            "WROTE ../Clinic.Specs/Scheduling/BookAppointment.cs -- BookAppointment: pending specification 'BookAppointment/book appointment' for the declared slice.",
            "WROTE ../Clinic.Specs/Scheduling/ConfirmAppointment.cs -- ConfirmAppointment: pending specification 'ConfirmAppointment/confirm appointment' for the declared slice.",
            "WROTE ../Clinic.Specs/Scheduling/ConfirmAppointment.cs -- ConfirmAppointment: pending specification 'ConfirmAppointment/appointment is already confirmed' for the declared refusal \"Appointment is already confirmed\".",
            "WROTE ../Clinic.Specs/Scheduling/ConfirmAppointment.cs -- ConfirmAppointment: pending specification 'ConfirmAppointment/the slot has been taken' for the declared refusal \"The slot has been taken\".",
        ]);

        result.Notices.Where(x => x.Code == ScaffoldNoticeCodes.SpecProjectFile).Select(x => x.Path)
            .ShouldBe(SpecFiles.Skip(2).Select(x => "../Clinic.Specs/" + x), ignoreOrder: true);

        File.ReadAllText(Path.Combine(specs, "Clinic.Specs.csproj")).ShouldContain("WolverineFx.Bobcat");
        File.ReadAllText(Path.Combine(specs, "TestSupport.cs")).ShouldContain("services.MartenDaemonModeIsSolo();");
    }

    [Fact]
    public void the_spec_project_file_is_well_formed_xml_and_carries_no_banner()
    {
        writeApp();

        new PendingSpecScaffolder().Scaffold(request(declared(scheduling), output));

        // GH-6461: an XML comment cannot hold "--" (MSB4025)
        var csproj = File.ReadAllText(Path.Combine(specs, "Clinic.Specs.csproj"));
        Should.NotThrow(() => XDocument.Parse(csproj));

        // GH-6621: no "Written by" banner in anything the scaffold writes
        csproj.ShouldNotContain("Written by");
        csproj.ShouldNotContain("write-specs");
        foreach (var file in Directory.GetFiles(specs, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            text.ShouldNotContain("Written by", customMessage: file);
            text.ShouldNotContain("Generated by", customMessage: file);
            text.ShouldNotContain("Scaffolded by", customMessage: file);
            text.ShouldNotContain("pending skeletons", customMessage: file);
        }
    }

    [Fact]
    public void a_dry_run_reports_the_same_and_writes_nothing()
    {
        writeApp();

        var dry = new PendingSpecScaffolder().Scaffold(request(declared(scheduling), output, dryRun: true));

        Directory.Exists(specs).ShouldBeFalse();

        var wet = new PendingSpecScaffolder().Scaffold(request(declared(scheduling), output));
        dry.Notices.Select(x => x.ToString()).ShouldBe(wet.Notices.Select(x => x.ToString()));
        dry.Files.Select(x => x.RelativePath).ShouldBe(wet.Files.Select(x => x.RelativePath));
    }

    [Fact]
    public void a_second_run_writes_nothing_and_a_new_slice_is_added_beside_what_is_there()
    {
        writeApp();
        new PendingSpecScaffolder().Scaffold(request(declared(scheduling), output));

        // The person fills the skeletons in; nothing they wrote may change
        var confirm = Path.Combine(specs, "Scheduling", "ConfirmAppointment.cs");
        var edited = File.ReadAllText(confirm).Replace("[BobcatSpec(Pending = true)]\n    public async Task confirm_appointment()", "[Fact]\n    public async Task confirms_a_booked_appointment()");
        File.WriteAllText(confirm, edited);
        File.AppendAllText(Path.Combine(specs, "TestSupport.cs"), "// mine\n");

        var again = new PendingSpecScaffolder().Scaffold(request(declared(scheduling), output));

        again.Files.ShouldBeEmpty();
        again.Notices.ShouldAllBe(x => x.Code == ScaffoldNoticeCodes.PendingSpecSkipped);
        again.Notices.Select(x => x.Subject).ShouldBe(["BookAppointment", "ConfirmAppointment"]);
        File.ReadAllText(confirm).ShouldBe(edited);

        // A slice declared later, in a namespace the project does not import yet
        var grown = new PendingSpecScaffolder().Scaffold(request(declared(m =>
        {
            scheduling(m);
            m.Slice("Reschedule").InChapter("Rescheduling").TriggeredBy(TriggerKind.MessageHandler)
                .Command("RescheduleAppointment").Against<Appointment>().Emits("AppointmentRescheduled").Refuses("Too late to move");
        }), output));

        grown.Files.Select(x => (x.RelativePath, x.Mode)).ShouldBe(
        [
            ("../Clinic.Specs/Rescheduling/Reschedule.cs", null),
            // GH-6685: the Appointment's Given class gains the new slice's event, and keeps the factories it had
            ("../Clinic.Specs/Givens/AppointmentEvents.cs", "merge"),
            ("../Clinic.Specs/GlobalUsings.cs", "merge"),
        ]);
        File.ReadAllText(Path.Combine(specs, "Givens", "AppointmentEvents.cs")).ShouldContain("public static Specified<AppointmentRescheduled> Rescheduled()");
        File.ReadAllText(Path.Combine(specs, "Givens", "AppointmentEvents.cs")).ShouldContain("public static Specified<AppointmentBooked> Booked()");
        File.ReadAllText(Path.Combine(specs, "GlobalUsings.cs")).ShouldContain("global using Clinic.Rescheduling;");
        File.ReadAllText(Path.Combine(specs, "TestSupport.cs")).ShouldEndWith("// mine\n");
        File.ReadAllText(confirm).ShouldBe(edited);
        grown.Notices.Count(x => x.Code == ScaffoldNoticeCodes.PendingSpec).ShouldBe(2);
    }

    [Fact]
    public void a_file_in_the_way_is_reported_and_left_exactly_as_it_is()
    {
        writeApp();
        var path = Path.Combine(specs, "Scheduling", "ConfirmAppointment.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "// something else entirely\n");

        var result = new PendingSpecScaffolder().Scaffold(request(declared(scheduling), output));

        File.ReadAllText(path).ShouldBe("// something else entirely\n");
        var notice = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.FileExists);
        notice.Kind.ShouldBe(ScaffoldNoticeKind.Exists);
        notice.Subject.ShouldBe("ConfirmAppointment");
        notice.Path.ShouldBe("../Clinic.Specs/Scheduling/ConfirmAppointment.cs");
        result.Notices.Where(x => x.Code == ScaffoldNoticeCodes.PendingSpec).ShouldAllBe(x => x.Subject == "BookAppointment");
    }

    [Fact]
    public void nothing_to_specify_writes_no_spec_project()
    {
        writeApp();

        var result = new PendingSpecScaffolder().Scaffold(request(declared(m => m.Slice("NoShow").Command("RecordNoShow")), output));

        result.Files.ShouldBeEmpty();
        Directory.Exists(specs).ShouldBeFalse();
    }

    [Fact]
    public void the_command_finds_the_scaffolder_through_the_assembly_attribute()
    {
        var attribute = typeof(PendingSpecScaffolder).Assembly
            .GetCustomAttributes(typeof(PendingSpecScaffolderAttribute), false).Cast<PendingSpecScaffolderAttribute>().Single();

        attribute.ScaffolderType.ShouldBe(typeof(PendingSpecScaffolder));
    }

    [Fact]
    public void write_specs_output_is_untouched_by_the_skeleton_mode()
    {
        // The board path still writes partials and [Fact]s; the goldens pin the rest
        var board = global::Bobcat.EventModel.Emlang.EventModelersJsonReader.Read(Boards.OrdersSpec);
        var model = global::Bobcat.EventModel.Emlang.EmlangImport.ToCurated(board, "Orders").Model;
        var code = EmlangSpecWriter.Write(board, model, "Orders", null, null, null, ActStyle.Message).AllCode();

        code.ShouldContain("// Generated by `write-specs` (WolverineFx.Bobcat.EventModel) from the model's examples. Nothing regenerates it.");
        code.ShouldNotContain("typeof(OrderPlaced)");
        code.ShouldNotContain("scaffold --pending-specs");
    }
}
