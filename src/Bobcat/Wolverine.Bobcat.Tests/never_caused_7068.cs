using System.Diagnostics;
using Bobcat.Engine;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace Wolverine.Bobcat.Tests;

// GH-7068. ThenNeverCaused<T>(within): the counterpart of ThenCaused. For a window after the act, no T is sent, published
// or handled, and none is appended to the event store; the step fails on the first one, naming when and which. The
// window starts when the step does, so the reminder is sent from the background a second and a half after the act's handler ran
[Collection(nameof(AppointmentsCollection))]
public class never_caused_7068(AppointmentsHost app) : WolverineSpec(app.Host)
{
    private readonly Guid theAppointment = Guid.NewGuid();

    private Task scheduled() => GivenEvents<Appointment>(theAppointment,
        new AppointmentScheduled(theAppointment, new Patient("Ann", new Address("Austin")), []));

    [Fact]
    public async Task passes_when_nothing_of_the_type_happens_in_the_window_and_waits_the_window_out()
    {
        await scheduled();
        await WhenReceived(new ConfirmAppointment(theAppointment));

        var stopwatch = Stopwatch.StartNew();
        await ThenNeverCaused<PatientReminded>(TimeSpan.FromMilliseconds(500));
        await ThenNeverCaused<ReminderLogged>(TimeSpan.FromMilliseconds(500));

        stopwatch.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(950));
    }

    [Fact]
    public async Task fails_on_a_message_handled_after_the_act_within_the_window()
    {
        await scheduled();
        await WhenReceived(new RemindPatient(theAppointment, 1500));

        var failure = await Should.ThrowAsync<SpecificationFailedException>(
            () => ThenNeverCaused<PatientReminded>(TimeSpan.FromSeconds(3)));

        failure.Message.ShouldContain("Expected no PatientReminded for 3 seconds, but one came");
        failure.Message.ShouldContain("seconds into the window");
        failure.Message.ShouldContain("envelope ");
    }

    [Fact]
    public async Task fails_on_an_event_appended_after_the_act_within_the_window()
    {
        await scheduled();
        await WhenReceived(new RemindPatient(theAppointment, 1500));

        var thrown = await Record.ExceptionAsync(() => ThenNeverCaused<ReminderLogged>(TimeSpan.FromSeconds(3)));
        if (thrown is null)
        {
            // Says what the stream holds, so a pass that should have failed is explained
            await using var session = app.Host.Services.GetRequiredService<IDocumentStore>().QuerySession();
            var events = await session.Events.FetchStreamAsync(theAppointment, token: TestContext.Current.CancellationToken);
            throw new ShouldAssertException(
                $"ThenNeverCaused<ReminderLogged> passed, and the stream holds {string.Join(", ", events.Select(x => x.Data.GetType().Name))}");
        }

        var failure = thrown.ShouldBeOfType<SpecificationFailedException>();
        failure.Message.ShouldContain("Expected no ReminderLogged for 3 seconds, but one was appended");
        failure.Message.ShouldContain($"of stream {theAppointment}");
        failure.Message.ShouldContain("by the handling of envelope");
    }

    [Fact]
    public async Task fails_on_what_the_act_itself_caused()
    {
        await scheduled();
        await WhenReceived(new RemindPatient(theAppointment, 0));

        var failure = await Should.ThrowAsync<SpecificationFailedException>(
            () => ThenNeverCaused<PatientReminded>(TimeSpan.FromSeconds(3)));

        failure.Message.ShouldContain("but the act's own handling had one");
        failure.Message.ShouldContain("into the act");
    }

    [Fact]
    public async Task a_message_still_scheduled_past_the_window_has_not_happened()
    {
        await scheduled();
        await WhenReceived(new RemindPatient(theAppointment, 60_000, Scheduled: true));

        await ThenNeverCaused<PatientReminded>(TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public void the_window_is_required()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => ThenNeverCaused<PatientReminded>(TimeSpan.Zero));
    }

    [Fact]
    public async Task renders_the_window_and_the_type()
    {
        var recording = await Recordings.RecordAsync(async () =>
        {
            await scheduled();
            await WhenReceived(new ConfirmAppointment(theAppointment));
            await ThenNeverCaused<PatientReminded>(TimeSpan.FromSeconds(1));
        });

        recording.Step("for 1 second: no PatientReminded is published").ShouldNotBeNull();
    }
}
