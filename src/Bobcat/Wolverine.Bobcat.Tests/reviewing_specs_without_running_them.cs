using Bobcat;
using Bobcat.Review;

namespace Wolverine.Bobcat.Tests;

// Bobcat 1.5.0 (bobcat#967): WolverineFx.Bobcat's vocabulary declares [StepText], so a specification reviewed without
// running it (bobcat preview, the Specifications tab of bobcat ui) reads in the words the run records. Each spec below
// runs, then reads its own review out of this assembly -- the document Bobcat's generator wrote at build time -- and
// checks that every step reads the same in both.
//
// A template cannot agree an article or a verb with its argument, so steps like ThenAggregate<Appointment> review as
// "there is a Appointment #appointment" where the run says "an"; these specs keep to steps that read word for word.
[BobcatFeature("Reviewing a specification without running it")]
[Collection(nameof(AppointmentsCollection))]
public class reviewing_specs_without_running_them(AppointmentsHost app) : WolverineSpec(app.Host)
{
    [Fact]
    public async Task a_patient_checks_in()
    {
        var appointment = Guid.NewGuid();

        await GivenEvents<Appointment>(appointment,
            new AppointmentScheduled(appointment, new Patient("Ann", new Address("Austin")), []));
        await WhenReceived(new CheckInPatient(appointment, "North", 25m));
        ThenEvents(typeof(PatientCheckedIn), typeof(CopayCollected));
        ThenNoMessageSent<SendConfirmationEmail>();
        ThenHandled<CheckInPatient>();

        theReviewReadsAsTheRun(nameof(a_patient_checks_in));
    }

    [Fact]
    public async Task a_confirmed_appointment_sends_its_email()
    {
        var appointment = Guid.NewGuid();

        await GivenEvents<Appointment>(appointment,
            new AppointmentScheduled(appointment, new Patient("Ann", new Address("Austin")), []));
        await WhenReceived(new ConfirmAppointment(appointment));
        ThenMessageSent<SendConfirmationEmail>();
        ThenHandled(typeof(SendConfirmationEmail));
        ThenNotHandled<PatientArrived>();
        ThenNoMessageScheduled<ConfirmationOverdue>();

        theReviewReadsAsTheRun(nameof(a_confirmed_appointment_sends_its_email));
    }

    private void theReviewReadsAsTheRun(string method)
    {
        var review = SpecReviews.From(GetType().Assembly).ShouldNotBeNull("Bobcat's generator wrote no review into this assembly");
        var spec = review.Specs.Single(x => x.Method == method && x.Class.EndsWith(nameof(reviewing_specs_without_running_them)));

        var reviewed = spec.Steps.Select(x => $"{x.Keyword} {x.Text}").ToArray();
        var recorded = ScenarioRecorder.Current.ShouldNotBeNull().Steps.Select(x => $"{x.Keyword} {x.Text}").ToArray();

        spec.Steps.ShouldAllBe(x => x.Origin == "template");
        reviewed.ShouldBe(recorded);
    }
}

// Every step of the vocabulary declares how it reads, so a spec written in it never reviews as the method's name
// ("Given events Cart #theCart: ..."). A new Given/When/Then needs its [StepText]; BOBCAT047 checks its placeholders
// when Wolverine.Bobcat builds.
public class every_vocabulary_step_declares_how_it_reads
{
    public static IEnumerable<Type> Vocabulary =>
    [
        typeof(WolverineSpec), typeof(WolverineScenario),
        typeof(global::Bobcat.CritterStack.CritterStackSpec), typeof(global::Bobcat.CritterStack.CritterStackScenario)
    ];

    [Fact]
    public void every_given_when_and_then_has_step_text()
    {
        StepTextCoverage.Missing(Vocabulary).ShouldBeEmpty();
    }
}

public static class StepTextCoverage
{
    public static string[] Missing(IEnumerable<Type> vocabulary)
        => vocabulary
            .SelectMany(type => type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance |
                                                System.Reflection.BindingFlags.DeclaredOnly))
            .Where(x => !x.IsSpecialName && System.Text.RegularExpressions.Regex.IsMatch(x.Name, "^(Given|When|Then|While)[A-Z]"))
            .Where(x => !x.IsDefined(typeof(StepTextAttribute), inherit: true))
            .Select(x => $"{x.DeclaringType!.Name}.{x.Name}({string.Join(", ", x.GetParameters().Select(p => p.ParameterType.Name))})")
            .Distinct()
            .ToArray();
}
