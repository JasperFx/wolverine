using Bobcat;
using Bobcat.Engine;
using Bobcat.Rendering;
using Microsoft.AspNetCore.Http;
using Wolverine.Http;

namespace Wolverine.Bobcat.Http.Tests;

// The Wolverine 7.2 release rehearsal's HTTP spec-failure diagnostics. GH-6655: a refusal or status step on a 5xx names
// the server's exception on the step, where it was only in the HTTP exchanges report.
[Collection(nameof(AppCollection))]
public class rehearsal_http_failure_diagnostics(AppHost app) : WolverineHttpSpec(app.Host)
{
    [Fact]
    public async Task a_refusal_step_on_a_500_names_the_server_failure_6655()
    {
        await WhenPosted(new FailingRequest("x"));

        var message = (await Should.ThrowAsync<SpecificationFailedException>(() => ThenRefusedWithProblem())).Message;

        message.ShouldStartWith("Expected the endpoint to refuse with a 4xx ProblemDetails, but it answered 500");
        message.ShouldContain("the server failed: Server failure: TODO: AddItem");
    }

    [Fact]
    public async Task the_rendered_refusal_step_shows_the_failure_rather_than_only_a_status_cell_6655()
    {
        var recording = await Recordings.RecordAsync(async () =>
        {
            await WhenPosted(new FailingRequest("x"));
            await ThenRefusedWithProblem();
        });

        var then = recording.Step("refused with ProblemDetails");
        then.Status.ShouldBe(ResultStatus.failed);

        // The status is shown, unjudged: a failed cell would suppress the step's message, and with it the failure
        then.Cells.Single(x => x.Name == "status").Status.ShouldBe(ResultStatus.ok);

        StepRender.FromRecordedStep(then).ErrorMessage.ShouldNotBeNull()
            .ShouldContain("the server failed: Server failure: TODO: AddItem");
    }

    [Fact]
    public async Task a_status_step_on_a_500_names_the_server_failure_6655()
    {
        await WhenPosted(new FailingRequest("x"));

        Should.Throw<SpecificationFailedException>(ThenNotFound)
            .Message.ShouldContain("Expected status 404 but the response was 500 — the server failed: Server failure: TODO: AddItem");
    }

    [Fact]
    public async Task a_refusal_step_after_an_endpoint_that_threw_names_its_exception_6655()
    {
        // The in-memory server hands the endpoint's exception back instead of answering 500
        await WhenPosted(new ExplodingRequest("x"));

        var message = (await Should.ThrowAsync<SpecificationFailedException>(() => ThenRefusedWithProblem())).Message;
        message.ShouldBe("Expected the endpoint to refuse with a 4xx ProblemDetails, but it threw instead of answering — " +
                         "the server failed: DivideByZeroException: boom");

        Should.Throw<SpecificationFailedException>(ThenNotFound)
            .Message.ShouldContain("the server failed: DivideByZeroException: boom");
    }

    [Fact]
    public async Task a_refusal_step_after_a_message_act_still_says_there_was_no_http_call()
    {
        await WhenReceived(new SendConfirmationEmail(Guid.NewGuid()));

        (await Should.ThrowAsync<SpecificationFailedException>(() => ThenRefusedWithProblem()))
            .Message.ShouldStartWith("No HTTP response was captured");
    }

    [Fact]
    public async Task a_4xx_refusal_that_disagrees_still_judges_the_status_cell_6655()
    {
        var id = Guid.NewGuid();
        await GivenEvents<Appointment>(id, new AppointmentScheduled(id, "Ann"));
        await WhenPosted(new ConfirmAppointmentRequest(id));

        // A 200 where a refusal was expected is a disagreement about the status, so the cell still judges it
        var recording = await Recordings.RecordAsync(async () => await ThenRefusedWithProblem());
        recording.Steps.Single().Cells.Single(x => x.Name == "status").Status.ShouldBe(ResultStatus.failed);
    }

    [Fact]
    public async Task a_read_the_server_failed_fails_its_own_when_step_6673()
    {
        var id = Guid.NewGuid();
        var recording = await Recordings.RecordAsync(async () =>
        {
            var appointment = await WhenReading<Appointment>("/api/unreadable-appointments/{id}", id);
            ThenMatches(appointment, Specify<Appointment>().With(x => x.Patient, "Ann"));
        });

        // The When step fails, naming the status and the server's exception, where it showed a ✓ beside "status: 500"
        var when = recording.Step("Appointment is read from \"/api/unreadable-appointments/{id}\"");
        when.Status.ShouldBe(ResultStatus.failed);
        when.Cells.Single(x => x.Name == "status").DisplayText.ShouldBe("500");
        StepRender.FromRecordedStep(when).ErrorMessage.ShouldNotBeNull().ShouldBe(
            $"The read failed: GET /api/unreadable-appointments/{id} answered 500 — the server failed: Server failure: TODO: Appointment.Apply(AppointmentScheduled)");

        // and the Then step after it says why there was nothing to verify, rather than only that
        var then = recording.Step("the Appointment matches");
        then.Status.ShouldBe(ResultStatus.failed);
        StepRender.FromRecordedStep(then).ErrorMessage.ShouldNotBeNull()
            .ShouldStartWith("Expected a Appointment but there was nothing to verify. The act failed: ");
        StepRender.FromRecordedStep(then).ErrorMessage!
            .ShouldContain("answered 500 — the server failed: Server failure: TODO: Appointment.Apply(AppointmentScheduled)");
    }

    [Fact]
    public async Task outside_a_recording_a_failed_read_throws_once_the_act_is_captured_6673()
    {
        var id = Guid.NewGuid();

        var message = (await Should.ThrowAsync<SpecificationFailedException>(() =>
            WhenReading<Appointment>("/api/unreadable-appointments/{id}", id))).Message;

        message.ShouldBe(
            $"The read failed: GET /api/unreadable-appointments/{id} answered 500 — the server failed: Server failure: TODO: Appointment.Apply(AppointmentScheduled)");

        // The act was still captured, so the steps after it judge it
        LastAct.Error.ShouldNotBeNull();
        LastResponse.ShouldNotBeNull().Context.Response.StatusCode.ShouldBe(500);
        Should.Throw<SpecificationFailedException>(() => ThenResponseIs(200)).Message.ShouldContain("the server failed: Server failure");
    }

    [Fact]
    public async Task a_read_whose_endpoint_threw_fails_its_when_step_with_the_exception_6673()
    {
        var recording = await Recordings.RecordAsync(async () =>
        {
            await WhenReading<Appointment>("/api/exploding-appointments/{id}", Guid.NewGuid());
        });

        var when = recording.Steps.Single();
        when.Status.ShouldBe(ResultStatus.failed);
        StepRender.FromRecordedStep(when).ErrorMessage.ShouldNotBeNull()
            .ShouldContain("threw instead of answering — the server failed: NotImplementedException: TODO: read the appointment");
    }

    [Fact]
    public async Task a_read_answered_with_a_404_is_not_a_failed_when_step_6673()
    {
        var recording = await Recordings.RecordAsync(async () =>
        {
            var appointment = await WhenReading<Appointment>("/api/appointments/{id}", Guid.NewGuid());
            appointment.ShouldBeNull();
            ThenNotFound();
        });

        recording.GatheredFailures().ShouldBeNull();
    }

    [Fact]
    public async Task a_command_act_the_server_failed_names_the_exception_not_the_whole_body_6673()
    {
        await WhenPosted(new FailingRequest("x"));

        LastAct.Error.ShouldNotBeNull().Message
            .ShouldBe("POST /api/fail-with-problem answered 500 — the server failed: Server failure: TODO: AddItem");
    }

    [Fact]
    public void a_development_exception_body_is_read_down_to_its_messages_6655()
    {
        var body = string.Join("\n",
            "System.InvalidOperationException: Failure to apply event #1",
            " ---> System.NotImplementedException: TODO: Cart.Apply(CartCreated)",
            "   at ShoppingCart.Cart.Apply(CartCreated e) in /src/Cart.cs:line 11",
            "   --- End of inner exception stack trace ---",
            "   at Marten.Events.Aggregation.Evolve()",
            "",
            "HEADERS",
            "=======");

        WolverineHttpScenario.ServerFailure(body).ShouldBe(
            "the server failed: System.InvalidOperationException: Failure to apply event #1" + Environment.NewLine +
            " ---> System.NotImplementedException: TODO: Cart.Apply(CartCreated)");
    }

    [Fact]
    public void a_problem_details_body_is_read_for_its_title_and_detail_6655()
    {
        WolverineHttpScenario.ServerFailure("""{"title":"An error occurred","detail":"TODO: AddItem","status":500}""")
            .ShouldBe("the server failed: An error occurred: TODO: AddItem");
    }

    [Fact]
    public void an_empty_body_says_so_6655()
        => WolverineHttpScenario.ServerFailure("").ShouldBe("the server failed, with an empty response body.");
}

public record FailingRequest(string Name);

// GH-6655: a 5xx the endpoint answers with, rather than an exception it throws
public static class FailingEndpoint
{
    [WolverinePost("/api/fail-with-problem")]
    public static IResult Post(FailingRequest request)
        => Results.Problem(title: "Server failure", detail: "TODO: AddItem", statusCode: 500);
}

// GH-6673: a read the server fails, as a scaffolded projection's TODO Apply makes a GET endpoint answer 500
public static class UnreadableAppointmentEndpoint
{
    [WolverineGet("/api/unreadable-appointments/{id}")]
    public static IResult Get(Guid id)
        => Results.Problem(title: "Server failure", detail: "TODO: Appointment.Apply(AppointmentScheduled)", statusCode: 500);
}

// GH-6673: a read whose exception reaches the in-memory server rather than becoming a 500
public static class ExplodingAppointmentEndpoint
{
    [WolverineGet("/api/exploding-appointments/{id}")]
    public static Appointment Get(Guid id) => throw new NotImplementedException("TODO: read the appointment");
}

// GH-6656: a command only an HTTP endpoint accepts, acted on with WhenReceived from a message spec
[Collection(nameof(AppCollection))]
public class received_http_commands(AppHost app) : WolverineSpec(app.Host)
{
    [Fact]
    public async Task receiving_a_command_only_an_endpoint_accepts_names_the_endpoint_6656()
    {
        await WhenReceived(new ConfirmAppointmentRequest(Guid.NewGuid()));

        var message = Should.Throw<SpecificationFailedException>(() => ThenEvents(typeof(AppointmentConfirmed))).Message;

        message.ShouldContain("IndeterminateRoutesException");
        message.ShouldContain(
            "ConfirmAppointmentRequest is accepted by POST /api/appointments/confirm, not by a message handler: act with WhenPosted on a WolverineHttpSpec.");
    }

    [Fact]
    public async Task a_message_with_a_handler_gets_no_endpoint_hint_6656()
    {
        // SendConfirmationEmail has a message handler, so its act succeeds and nothing is said about endpoints
        await WhenReceived(new SendConfirmationEmail(Guid.NewGuid()));

        Should.Throw<SpecificationFailedException>(() => ThenEvents(typeof(AppointmentConfirmed)))
            .Message.ShouldNotContain("WhenPosted");
    }
}
