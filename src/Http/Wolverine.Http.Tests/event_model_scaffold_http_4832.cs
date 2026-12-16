using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;

namespace Wolverine.Http.Tests.EventModel4832;

// GH-4832: a declared HTTP Command slice scaffolds to a Wolverine.HTTP endpoint that compiles as written
public class event_model_scaffold_http_4832
{
    [Fact]
    public void the_scaffolded_endpoint_compiles()
    {
        var builder = new EventModelBuilder();
        builder.InDomain("Scheduling");
        builder.Slice("ConfirmAppointment").TriggeredBy(TriggerKind.Http)
            .Command<ConfirmAppointmentRequest>().Against<Appointment>()
            .Emits<AppointmentConfirmed>().Publishes<AppointmentReminderScheduled>();
        builder.Slice("BookAppointment").TriggeredBy(TriggerKind.Http)
            .Command("BookAppointmentRequest").StartsStream<Appointment>().Emits("AppointmentBooked");

        var plan = SliceScaffolder.Plan(builder.Build("Clinic").WithProvenance(EventModelProvenance.Declared),
            new SliceScaffoldOptions
            {
                RootNamespace = "Clinic",
                ResolveType = descriptor => typeof(event_model_scaffold_http_4832).Assembly.GetTypes()
                    .FirstOrDefault(x => x.Namespace == typeof(event_model_scaffold_http_4832).Namespace &&
                                         x.Name == descriptor.Name)
            });

        var endpoint = plan.Files.Single(x => x.RelativePath.EndsWith("ConfirmAppointment.cs")).Code;
        endpoint.ShouldContain("[WolverinePost(\"/api/confirm-appointment\")]");
        endpoint.ShouldContain("""
                                   public static (EventsToAppend, OutgoingMessages) Post(
                                           ConfirmAppointmentRequest command,
                                           [WriteModel] Appointment appointment)
                                   """.ReplaceLineEndings("\n"));

        var booking = plan.Files.Single(x => x.RelativePath.EndsWith("BookAppointment.cs")).Code;
        // GH-4927: an HTTP stream start answers 201 with the id the endpoint assigned
        booking.ShouldContain("public static (CreationResponse<Guid>, StartStream) Post(BookAppointmentRequest command)");

        compile(plan).ShouldBeEmpty();
    }

    [Fact]
    public void a_human_triggered_command_and_query_scaffold_as_endpoints_that_compile()
    {
        // GH-6085: a board's person acts through a screen, and write-specs --acts board posts the command's examples at
        // the route the scaffold writes, and reads the query over HTTP, so the scaffold writes endpoints there
        var builder = new EventModelBuilder();
        builder.Slice("ConfirmAppointment").TriggeredBy("Confirm Appointment", TriggerKind.Human)
            .Command<ConfirmAppointmentRequest>().Against<Appointment>().Emits<AppointmentConfirmed>();
        builder.Query<AppointmentCard>("Card").TriggeredBy(TriggerKind.Human);

        var plan = planFor(builder, strongTypedIds: false);

        var confirm = plan.Files.Single(x => x.RelativePath.EndsWith("ConfirmAppointment.cs")).Code;
        confirm.ShouldContain("public static class ConfirmAppointmentEndpoint");
        confirm.ShouldContain($"[WolverinePost(\"{SliceScaffolder.RouteFor("ConfirmAppointment")}\")]");

        plan.Files.Single(x => x.RelativePath.EndsWith("AppointmentCardEndpoint.cs")).Code.ShouldContain("[WolverineGet(");

        compile(plan).ShouldBeEmpty();
    }

    [Fact]
    public void the_scaffolded_get_endpoints_compile()
    {
        // GH-4975: a Query over HTTP is a GET that reads an aggregate ([ReadModel]) or a document ([Entity])
        var builder = new EventModelBuilder();
        builder.Query<Appointment>().TriggeredBy(TriggerKind.Http);
        builder.Query<AppointmentCard>("Card").TriggeredBy(TriggerKind.Http);
        builder.Command<ConfirmAppointmentRequest>().TriggeredBy(TriggerKind.Http).Against<Appointment>()
            .Emits<AppointmentConfirmed>();

        var plan = planFor(builder, strongTypedIds: false);

        var get = plan.Files.Single(x => x.RelativePath.EndsWith("AppointmentEndpoint.cs")).Code;
        get.ShouldContain("[WolverineGet(\"/api/appointment/{id}\")]");
        get.ShouldContain("public static Appointment Get([ReadModel] Appointment appointment)");

        plan.Files.Single(x => x.RelativePath.EndsWith("AppointmentCardEndpoint.cs")).Code
            .ShouldContain("public static AppointmentCard Get([Entity] AppointmentCard appointmentCard)");

        compile(plan).ShouldBeEmpty();
    }

    [Fact]
    public void the_scaffolded_strong_typed_endpoints_compile()
    {
        // GH-4883: --strong-typed-ids, through a stream start's 201, a command and a GET
        var builder = new EventModelBuilder();
        builder.Slice("OpenTicket").TriggeredBy(TriggerKind.Http).Command("OpenTicketRequest")
            .StartsStream("Ticket").Emits("TicketOpened");
        builder.Slice("CloseTicket").TriggeredBy(TriggerKind.Http).Command("CloseTicketRequest")
            .Against("Ticket").Emits("TicketClosed");
        builder.Query("GetTicket").TriggeredBy(TriggerKind.Http).Reads("Ticket");

        var plan = planFor(builder, strongTypedIds: true);

        plan.Files.Single(x => x.RelativePath.EndsWith("OpenTicket.cs")).Code
            .ShouldContain("public static (CreationResponse<TicketId>, StartStream) Post(OpenTicketRequest command)");
        plan.Files.Single(x => x.RelativePath.EndsWith("TicketEndpoint.cs")).Code
            .ShouldContain("public static Ticket Get([ReadModel] Ticket ticket)");

        compile(plan).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("EventsToAppend", typeof(Wolverine.Persistence.EventSourcing.EventsToAppend))]
    [InlineData("OutgoingMessages", typeof(OutgoingMessages))]
    [InlineData("StartStream", typeof(Wolverine.Persistence.StartStream))]
    [InlineData("AppendEvents<Appointment>", typeof(Wolverine.Persistence.AppendEvents<Appointment>))]
    [InlineData("IStorageAction<AppointmentCard>", typeof(Wolverine.Persistence.IStorageAction<AppointmentCard>))]
    [InlineData("Events", typeof(Wolverine.Marten.Events))]
    [InlineData("AppointmentConfirmed", typeof(AppointmentConfirmed))]
    [InlineData("AppointmentConfirmed?", typeof(AppointmentConfirmed))]
    public void the_scaffolds_rule_for_a_body_less_return_agrees_with_wolverine_http(string written, Type type)
    {
        // GH-6649 (GH-6647): the scaffold writes [EmptyResponse] only where Wolverine.HTTP would otherwise write a body. It
        // writes text, not types, so its rule mirrors HttpChain.IsNonBodyReturnType by name
        SliceScaffolder.IsNonBodyReturn(written).ShouldBe(HttpChain.IsNonBodyReturnType(type));
    }

    [Fact]
    public void an_endpoint_returning_events_to_append_first_gets_no_empty_response_but_one_returning_an_event_does()
    {
        var builder = new EventModelBuilder();
        builder.Slice("ConfirmAppointment").TriggeredBy(TriggerKind.Http).Command<ConfirmAppointmentRequest>().Against<Appointment>()
            .Emits<AppointmentConfirmed>().Publishes<AppointmentReminderScheduled>();
        builder.Slice("BookAppointment").TriggeredBy(TriggerKind.Http).Command("BookAppointmentRequest").Against<Appointment>()
            .Emits<AppointmentConfirmed>();

        var plan = planFor(builder, strongTypedIds: false);

        var confirm = plan.Files.Single(x => x.Code.Contains("class ConfirmAppointmentEndpoint")).Code;
        confirm.ShouldContain("public static (EventsToAppend, OutgoingMessages) Post(");
        confirm.ShouldNotContain("[EmptyResponse]");

        var book = plan.Files.Single(x => x.Code.Contains("class BookAppointmentEndpoint")).Code;
        book.ShouldContain("public static AppointmentConfirmed Post(");
        book.ShouldContain("[EmptyResponse]");

        compile(plan).ShouldBeEmpty();
    }

    [Fact]
    public void a_streamed_get_and_a_validate_yielding_its_refusals_compile()
    {
        // GH-6649: on Marten, a GET of an aggregate streams it with Marten.AspNetCore's StreamAggregate<T>, and a refusal is
        // a message an IEnumerable<string> Validate yields
        _ = typeof(global::Marten.AspNetCore.StreamAggregate<>);

        var builder = new EventModelBuilder();
        builder.Query<Appointment>().TriggeredBy(TriggerKind.Http);
        builder.Command<ConfirmAppointmentRequest>().TriggeredBy(TriggerKind.Http).Against<Appointment>()
            .Emits<AppointmentConfirmed>().Refuses("Appointment is already confirmed");

        var plan = planFor(builder, strongTypedIds: false, o => o.EventStore = "marten");

        var get = plan.Files.Single(x => x.RelativePath.EndsWith("AppointmentEndpoint.cs")).Code;
        get.ShouldContain("using Marten.AspNetCore;");
        get.ShouldContain("public static StreamAggregate<Appointment> Get(Guid id, IDocumentSession session) => new(session, id);");

        var confirm = plan.Files.Single(x => x.Code.Contains("[WolverinePost(")).Code;
        confirm.ShouldContain("public static IEnumerable<string> Validate(ConfirmAppointmentRequest command, Appointment appointment)");
        confirm.ShouldContain("if (appointmentIsAlreadyConfirmed) yield return \"Appointment is already confirmed\";");

        compile(plan).ShouldBeEmpty();
    }

    private static ScaffoldPlan planFor(EventModelBuilder builder, bool strongTypedIds, Action<SliceScaffoldOptions>? configure = null)
    {
        var options = new SliceScaffoldOptions
        {
            RootNamespace = "Clinic",
            StrongTypedIds = strongTypedIds,
            ResolveType = descriptor => typeof(event_model_scaffold_http_4832).Assembly.GetTypes()
                .FirstOrDefault(x => x.Namespace == typeof(event_model_scaffold_http_4832).Namespace &&
                                     x.Name == descriptor.Name)
        };
        configure?.Invoke(options);
        return SliceScaffolder.Plan(builder.Build("Clinic").WithProvenance(EventModelProvenance.Declared), options);
    }

    private static string[] compile(ScaffoldPlan plan)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(x => !x.IsDynamic && !string.IsNullOrEmpty(x.Location))
            .Select(x => MetadataReference.CreateFromFile(x.Location));

        var compilation = CSharpCompilation.Create("Scaffolded",
            plan.Files.Select(x => CSharpSyntaxTree.ParseText(x.Code, path: x.RelativePath)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        return compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(x => x.Severity == DiagnosticSeverity.Error)
            .Select(x => x.ToString()).ToArray();
    }
}

public record AppointmentCard(Guid Id, string Summary);

public record ConfirmAppointmentRequest(Guid AppointmentId);

public record AppointmentConfirmed(Guid AppointmentId);

public record AppointmentReminderScheduled(Guid AppointmentId);

public class Appointment
{
    public Guid Id { get; set; }
}
