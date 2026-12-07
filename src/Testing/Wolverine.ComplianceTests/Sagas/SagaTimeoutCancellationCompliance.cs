using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Tracking;
using Wolverine.Util;
using Xunit;

namespace Wolverine.ComplianceTests.Sagas;

// String ids, so every saga storage can keep the saga
public record StartTrial(string Id);

public record TrialExpired(string Id) : TimeoutMessage(14.Days());

// A plain scheduled message, not a TimeoutMessage, so it would fail with UnknownSagaException if it arrived after the
// saga completed
public record TrialEndingReminder(string Id);

public record ConvertTrial(string Id);

public record MuteTrialReminders(string Id);

public record ExtendTrial(string Id, DateTimeOffset NewEnd);

public record RestartTrial(string Id);

#region sample_saga_cancelling_and_rescheduling_its_timeouts

public partial class Trial : Saga
{
    public string Id { get; set; } = string.Empty;

    public static string GroupFor(string id) => $"trial/{id}";

    public static (Trial, TrialExpired, DeliveryMessage<TrialEndingReminder>) Start(StartTrial command)
    {
        var trial = new Trial { Id = command.Id };

        // Both carry the saga's id in their SagaId header. The reminder is in a group too
        return (trial, new TrialExpired(command.Id),
            new TrialEndingReminder(command.Id).ScheduleToGroup(GroupFor(command.Id), 12.Days()));
    }

    // The customer paid, so nothing this trial scheduled should run any more. Cancel by the saga id
    public CancelScheduled Handle(ConvertTrial command)
    {
        MarkCompleted();
        return CancelScheduled.Matching(new ScheduledMessageQuery { SagaId = Id });
    }

    // The customer doesn't want reminders, so cancel just the ones in the trial's group
    public CancelScheduled Handle(MuteTrialReminders command) => CancelScheduled.ForGroup(GroupFor(Id));

    // The trial was extended, so move the expiry (by saga id and message type) and the reminders (by group)
    public (RescheduleScheduled, RescheduleScheduled) Handle(ExtendTrial command)
    {
        var expiry = RescheduleScheduled.Matching(new ScheduledMessageQuery
        {
            SagaId = Id,
            MessageType = typeof(TrialExpired).ToMessageTypeName()
        }, command.NewEnd);

        var reminders = RescheduleScheduled.ForGroup(GroupFor(Id), command.NewEnd.AddDays(-2));

        return (expiry, reminders);
    }

    public void Handle(TrialExpired timeout) => MarkCompleted();

    public void Handle(TrialEndingReminder reminder)
    {
        // Send the reminder email
    }
}

#endregion

public partial class Trial
{
    // Only for the tests: starting a trial that already exists fails when the saga is inserted, so the saga's
    // transaction never commits
    public static (Trial, CancelScheduled) Start(RestartTrial command)
        => (new Trial { Id = command.Id }, CancelScheduled.ForGroup(GroupFor(command.Id)));
}

/// <summary>
/// GH-6237. A saga handler returns <see cref="CancelScheduled" /> or <see cref="RescheduleScheduled" /> for its own
/// pending timeouts, by saga id or by group id, and the change is applied once the saga's transaction commits. The
/// timeouts go to a durable local queue, so they wait in the message store, and the scheduled message poller never
/// runs here
/// </summary>
public abstract class SagaTimeoutCancellationCompliance : IAsyncLifetime
{
    protected IHost theHost = null!;

    /// <summary>
    /// Configure the saga storage under test, with a message store. The handler discovery is already restricted to
    /// <see cref="Trial" />
    /// </summary>
    protected abstract void ConfigureStorage(WolverineOptions opts);

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Trial>();

                ConfigureStorage(opts);
                opts.Durability.Mode = DurabilityMode.Solo;

                // Nothing here may be released by the scheduled message poller
                opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                opts.Durability.ScheduledJobPollingTime = 1.Hours();

                opts.Policies.UseDurableLocalQueues();
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        await theHost.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private IScheduledMessages scheduled => theHost.GetRuntime().Storage.ScheduledMessages;

    private async Task<IReadOnlyList<ScheduledMessageSummary>> timeoutsOfAsync(string id)
    {
        var results = await scheduled.QueryAsync(new ScheduledMessageQuery { SagaId = id },
            TestContext.Current.CancellationToken);
        return results.Messages;
    }

    private static string newId() => Guid.NewGuid().ToString();

    private async Task<string> startTrialAsync()
    {
        var id = newId();
        await theHost.InvokeMessageAndWaitAsync(new StartTrial(id));
        return id;
    }

    private static string expiredType => typeof(TrialExpired).ToMessageTypeName();
    private static string reminderType => typeof(TrialEndingReminder).ToMessageTypeName();

    [Fact]
    public async Task the_saga_timeouts_wait_in_the_store_with_the_saga_id_and_the_group()
    {
        var id = await startTrialAsync();

        var timeouts = await timeoutsOfAsync(id);
        timeouts.Select(x => x.MessageType).OrderBy(x => x).ShouldBe(new[] { expiredType, reminderType }.OrderBy(x => x));
        timeouts.ShouldAllBe(x => x.SagaId == id);
        timeouts.Single(x => x.MessageType == reminderType).GroupId.ShouldBe(Trial.GroupFor(id));
    }

    [Fact]
    public async Task cancel_the_saga_timeouts_by_saga_id()
    {
        var id = await startTrialAsync();
        var other = await startTrialAsync();

        await theHost.InvokeMessageAndWaitAsync(new ConvertTrial(id));

        (await timeoutsOfAsync(id)).ShouldBeEmpty();
        (await timeoutsOfAsync(other)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task cancel_the_saga_timeouts_by_group_id()
    {
        var id = await startTrialAsync();
        var other = await startTrialAsync();

        await theHost.InvokeMessageAndWaitAsync(new MuteTrialReminders(id));

        (await timeoutsOfAsync(id)).Select(x => x.MessageType).ShouldBe([expiredType]);
        (await timeoutsOfAsync(other)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task reschedule_the_saga_timeouts_by_saga_id_and_by_group_id()
    {
        var id = await startTrialAsync();
        var other = await startTrialAsync();

        var originals = (await timeoutsOfAsync(other)).ToDictionary(x => x.MessageType!, x => x.ScheduledTime);

        var newEnd = DateTimeOffset.UtcNow.AddDays(30);
        await theHost.InvokeMessageAndWaitAsync(new ExtendTrial(id, newEnd));

        var timeouts = await timeoutsOfAsync(id);
        timeouts.Count.ShouldBe(2);
        shouldBeAbout(timeouts.Single(x => x.MessageType == expiredType).ScheduledTime, newEnd);
        shouldBeAbout(timeouts.Single(x => x.MessageType == reminderType).ScheduledTime, newEnd.AddDays(-2));

        // The other trial's timeouts didn't move
        foreach (var timeout in await timeoutsOfAsync(other))
        {
            timeout.ScheduledTime.ShouldBe(originals[timeout.MessageType!]);
        }
    }

    [Fact]
    public async Task nothing_is_cancelled_when_the_saga_transaction_fails()
    {
        var id = await startTrialAsync();

        // The saga already exists, so inserting it again fails and the saga's transaction rolls back
        await Should.ThrowAsync<Exception>(() => theHost.MessageBus().InvokeAsync(new RestartTrial(id)));

        var timeouts = await timeoutsOfAsync(id);
        timeouts.Count.ShouldBe(2);
        timeouts.ShouldContain(x => x.GroupId == Trial.GroupFor(id));
    }

    private static void shouldBeAbout(DateTimeOffset? actual, DateTimeOffset expected)
    {
        actual.ShouldNotBeNull();
        (actual.Value - expected).Duration().ShouldBeLessThan(1.Seconds());
    }
}
