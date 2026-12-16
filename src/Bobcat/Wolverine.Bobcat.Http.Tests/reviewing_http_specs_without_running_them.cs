using Bobcat;
using Bobcat.Review;

namespace Wolverine.Bobcat.Http.Tests;

// Bobcat 1.5.0 (bobcat#967): the HTTP acts declare [StepText] too. The spec runs, then reads its own review out of this
// assembly and checks that every step reads as the run recorded it. An act with no route, or a route name, reviews
// without the URL the run resolves from the host, so this one names its route.
[BobcatFeature("Reviewing an HTTP specification without running it")]
[Collection(nameof(AppCollection))]
public class reviewing_http_specs_without_running_them(AppHost app) : WolverineHttpSpec(app.Host)
{
    [Fact]
    public async Task a_scheduled_appointment_is_confirmed_over_http()
    {
        var appointment = Guid.NewGuid();
        await GivenEvents<Appointment>(appointment, new AppointmentScheduled(appointment, "Ann"));

        await WhenPosted(new ConfirmAppointmentRequest(appointment), "/api/appointments/confirm");

        ThenMessageSent<SendConfirmationEmail>();

        var review = SpecReviews.From(GetType().Assembly).ShouldNotBeNull();
        var spec = review.Specs.Single(x => x.Method == nameof(a_scheduled_appointment_is_confirmed_over_http)
                                            && x.Class.EndsWith(nameof(reviewing_http_specs_without_running_them)));

        spec.Steps.ShouldAllBe(x => x.Origin == "template");
        spec.Steps.Select(x => $"{x.Keyword} {x.Text}")
            .ShouldBe(ScenarioRecorder.Current.ShouldNotBeNull().Steps.Select(x => $"{x.Keyword} {x.Text}"));
    }

    [Fact]
    public void every_http_act_has_step_text()
    {
        var missing = new[] { typeof(WolverineHttpSpec), typeof(WolverineHttpScenario) }
            .SelectMany(type => type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance |
                                                System.Reflection.BindingFlags.DeclaredOnly))
            .Where(x => System.Text.RegularExpressions.Regex.IsMatch(x.Name, "^(Given|When|Then)[A-Z]"))
            .Where(x => !x.IsDefined(typeof(StepTextAttribute), inherit: true))
            .Select(x => $"{x.DeclaringType!.Name}.{x.Name}")
            .ToArray();

        missing.ShouldBeEmpty();
    }
}
