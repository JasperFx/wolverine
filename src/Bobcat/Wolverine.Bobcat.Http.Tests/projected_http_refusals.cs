using System.Reflection;
using Bobcat;
using Bobcat.Generated.EventModel;
using Bobcat.Xunit;
using JasperFx.Events.EventModeling;
using Microsoft.AspNetCore.Mvc;

namespace Wolverine.Bobcat.Http.Tests;

// GH-6022: ThenRefusedWithProblem and ThenNotFound declare [EventModelOutcome], so the body Bobcat's generator
// derives for a projected HTTP spec says how the endpoint refused. Each spec names its own slice: the two acts
// go to different routes.
[BobcatFeature("Refusing over HTTP")]
[Collection(nameof(AppCollection))]
public class projected_http_refusals(AppHost app) : WolverineHttpSpec(app.Host)
{
    [Fact, BobcatSlice(SliceName = "Confirming a confirmed appointment")]
    public async Task confirming_an_appointment_twice_is_refused_with_problem_details()
    {
        var id = Guid.NewGuid();
        await GivenEvents<Appointment>(id, new AppointmentScheduled(id, "Ann"), new AppointmentConfirmed(id));

        await WhenPosted(new ConfirmAppointmentRequest(id), "/api/appointments/confirm");

        await ThenRefusedWithProblem(Specify<ProblemDetails>().With(x => x.Detail, "The appointment is already confirmed"));
        ThenNoEvents();
    }

    [Fact, BobcatSlice(SliceName = "Arriving for an unknown appointment")]
    public async Task arriving_for_an_appointment_that_does_not_exist_is_not_found()
    {
        await WhenPostedTo("/api/appointments/{id}/arrive", Guid.NewGuid());

        ThenNotFound();
    }

    [Fact]
    public void a_problem_details_refusal_reaches_the_body()
    {
        var body = bodyOf("Confirming a confirmed appointment");

        var act = body.Act.ShouldNotBeNull();
        act.Kind.ShouldBe(SpecificationActKind.HttpRequest);
        act.Subject.ShouldBe(nameof(ConfirmAppointmentRequest));
        act.Route.ShouldBe("/api/appointments/confirm");

        body.Refuses.ShouldBeTrue();
        body.Outcomes.Select(x => x.Kind).ShouldBe([SpecificationOutcomeKind.Refusal, SpecificationOutcomeKind.NothingEmitted]);
        body.Outcomes[0].RefusalKind.ShouldBe(SpecificationRefusalKind.ProblemDetails);

        // The expected ProblemDetails is a partial object, never a constant reason: the kind is stated, the reason is not
        body.Outcomes[0].Reason.ShouldBeNull();
    }

    [Fact]
    public void a_404_reaches_the_body_as_a_not_found_refusal()
    {
        var body = bodyOf("Arriving for an unknown appointment");

        body.Act.ShouldNotBeNull().Kind.ShouldBe(SpecificationActKind.HttpRequest);
        body.Outcomes.ShouldHaveSingleItem().RefusalKind.ShouldBe(SpecificationRefusalKind.NotFound);
    }

    [Fact]
    public void the_scenario_methods_and_their_spec_twins_declare_the_same_outcomes()
    {
        var onScenario = outcomes(typeof(WolverineHttpScenario));

        onScenario.ShouldBe(new Dictionary<string, string>
        {
            ["ThenNotFound()"] = "NotFoundRefusal",
            ["ThenRefusedWithProblem(Object)"] = "ProblemDetailsRefusal"
        }, ignoreOrder: true);

        // A forwarding wrapper is another method: the generator reads only the attributes on the method a spec calls
        outcomes(typeof(WolverineHttpSpec)).ShouldBe(onScenario, ignoreOrder: true);
    }

    [Fact]
    public void no_http_act_declares_a_kind_its_trigger_already_gives()
    {
        // An HTTP act's kind is derived from its trigger (a request, or a read for GET / HEAD), so none says one
        foreach (var type in new[] { typeof(WolverineHttpScenario), typeof(WolverineHttpSpec) })
        {
            type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttribute<EventModelActAttribute>(false) is not null)
                .Select(m => m.Name).ShouldBeEmpty(type.Name);
        }
    }

    private static SpecificationBody bodyOf(string slice)
        => BobcatEventModelSource.Describe().Slices.Single(x => x.Name == slice)
            .Specifications.ShouldHaveSingleItem().Body.ShouldNotBeNull();

    // signature => the outcome the method itself declares, with what it reads it from
    private static Dictionary<string, string> outcomes(Type type)
        => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(m => (Method: m, Outcome: m.GetCustomAttribute<EventModelOutcomeAttribute>(false)))
            .Where(x => x.Outcome is not null)
            .ToDictionary(
                x => $"{x.Method.Name}({string.Join(", ", x.Method.GetParameters().Select(p => p.ParameterType.Name))})",
                x => x.Outcome!.Kind
                     + (x.Outcome.From is null ? "" : $" from {x.Outcome.From}")
                     + (x.Outcome.Mentioning is null ? "" : $" mentioning {x.Outcome.Mentioning}"));
}
