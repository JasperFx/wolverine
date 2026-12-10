using Fisher;
using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Fisher;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Tracking;
using Wolverine.Util;

namespace FisherTests.ScheduledJobs;

// GH-6360. The Fisher twins of MartenTests.ScheduledJobs.cancelling_scheduled_messages_with_marten

internal static class FisherCancellationStorage
{
    public static void UseFisher(this WolverineOptions opts, FisherTestDatabase database)
    {
        opts.Services.AddFisher(m =>
            {
                m.Connection(database.ConnectionString);
                m.AutoCreateSchemaObjects = AutoCreate.All;
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();
    }
}

// GH-6187 / GH-5602. Fisher writes the inbox through its own session, so it gets the compliance facts too
public class scheduled_message_cancellation_compliance_with_fisher : ScheduledMessageCancellationCompliance
{
    private readonly FisherTestDatabase theDatabase = Servers.CreateDatabase("cancel_compliance");

    protected override void configureStorage(WolverineOptions opts) => opts.UseFisher(theDatabase);

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        theDatabase.Dispose();
    }
}

// GH-6200. Scheduled messages still waiting, unsent, in Fisher's outbox
public class outbox_scheduled_message_cancellation_compliance_with_fisher
    : OutboxScheduledMessageCancellationCompliance
{
    private readonly FisherTestDatabase theDatabase = Servers.CreateDatabase("outbox_cancel_6200");

    protected override void configureStorage(WolverineOptions opts) => opts.UseFisher(theDatabase);

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        theDatabase.Dispose();
    }

    [Fact]
    public async Task a_message_a_fisher_session_schedules_waits_in_the_inbox_and_is_cancelled_there()
    {
        theDestination.Unavailable = true;

        // Inside a transaction, a message scheduled for a broker that schedules natively is held in the inbox until it
        // is due, not in the outbox
        await using (var scope = theHost.Services.CreateAsyncScope())
        {
            var outbox = scope.ServiceProvider.GetRequiredService<IFisherOutbox>();
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            outbox.Enroll(session);

            await outbox.ScheduleAsync(new OutboxReminder("1"), 1.Hours(), inGroup("booking/1"));
            await session.SaveChangesAsync(Token);
        }

        (await outboxRowsAsync("booking/1")).ShouldBeEmpty();

        var result = await theHost.MessageBus().CancelScheduledGroupAsync("booking/1", Token);

        result.Cancelled.ShouldBe(1);
        result.TooLate.ShouldBe(0);
        result.NotCancellable.ShouldBe(0);

        var waiting = await theHost.GetRuntime().Storage.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { GroupId = "booking/1" }, Token);
        waiting.TotalCount.ShouldBe(0);
    }
}

/// <summary>
/// GH-6187. The CancelScheduled side effect in a Fisher handler happens with the handler's transaction: once it
/// commits, and not at all when it fails. Scheduled messages written through an ancillary Fisher store are found by
/// the same bus call
/// </summary>
public class cancelling_scheduled_messages_with_fisher : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private FisherTestDatabase theMainDatabase = null!;
    private FisherTestDatabase theReminderDatabase = null!;
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theMainDatabase = Servers.CreateDatabase("cancel_6187_main");
        theReminderDatabase = Servers.CreateDatabase("cancel_6187_reminders");

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                opts.Durability.ScheduledJobPollingTime = 1.Hours();

                opts.UseFisher(theMainDatabase);

                opts.Services.AddFisherStore<IFiReminderStore>(m =>
                    {
                        m.Connection(theReminderDatabase.ConnectionString);
                        m.AutoCreateSchemaObjects = AutoCreate.All;
                    })
                    .ApplyAllDatabaseChangesOnStartup()
                    .IntegrateWithWolverine();

                opts.Policies.AutoApplyTransactions();
                opts.Policies.UseDurableLocalQueues();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(FisherBookingHandler))
                    .IncludeType(typeof(FiAncillaryReminderHandler));
            }).StartAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
        theMainDatabase.Dispose();
        theReminderDatabase.Dispose();
    }

    private async Task scheduleRemindersAsync(string bookingId)
    {
        var bus = theHost.MessageBus();
        await bus.ScheduleAsync(new FisherBookingReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });
        await bus.ScheduleAsync(new FisherBookingReminder(bookingId), 2.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });
    }

    private async Task<int> waitingFor(string bookingId)
    {
        var results = await theHost.GetRuntime().Storage.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { GroupId = $"booking/{bookingId}" }, Token);
        return results.TotalCount;
    }

    [Fact]
    public async Task the_side_effect_cancels_once_the_fisher_transaction_commits()
    {
        var bookingId = Guid.NewGuid().ToString();
        await scheduleRemindersAsync(bookingId);
        (await waitingFor(bookingId)).ShouldBe(2);

        await theHost.InvokeMessageAndWaitAsync(new CancelFisherBooking(bookingId));

        (await waitingFor(bookingId)).ShouldBe(0);

        await using var session = theHost.DocumentStore().QuerySession();
        (await session.LoadAsync<FiBooking>(bookingId, Token))!.Cancelled.ShouldBeTrue();
    }

    [Fact]
    public async Task nothing_is_cancelled_when_the_transaction_fails()
    {
        var bookingId = Guid.NewGuid().ToString();
        await scheduleRemindersAsync(bookingId);

        // The handler inserts the booking, so the second time fails on commit and rolls back
        await theHost.InvokeMessageAndWaitAsync(new CancelFisherBooking(bookingId));
        await scheduleRemindersAsync(bookingId);

        // Fisher reports the duplicate as SQLite's own unique constraint failure rather than
        // DocumentAlreadyExistsException (JasperFx/fisher#751), so only the failure itself is checked here
        var failure = await Record.ExceptionAsync(() =>
            theHost.MessageBus().InvokeAsync(new CancelFisherBooking(bookingId), Token));
        failure.ShouldNotBeNull();

        (await waitingFor(bookingId)).ShouldBe(2);
    }

    [Fact]
    public async Task the_bus_finds_messages_scheduled_through_an_ancillary_store()
    {
        var bookingId = Guid.NewGuid().ToString();

        // The handler runs against IFiReminderStore, so its scheduled message is written to that store
        await theHost.InvokeMessageAndWaitAsync(new ScheduleFiAncillaryReminder(bookingId));

        var result = await theHost.MessageBus().CancelScheduledGroupAsync($"booking/{bookingId}", Token);

        result.Cancelled.ShouldBe(1);
    }

    // GH-6222
    [Fact]
    public async Task the_bus_lists_messages_scheduled_in_the_main_and_an_ancillary_store()
    {
        var bookingId = Guid.NewGuid().ToString();
        await scheduleRemindersAsync(bookingId);
        await theHost.InvokeMessageAndWaitAsync(new ScheduleFiAncillaryReminder(bookingId));

        var listed = await theHost.MessageBus()
            .QueryScheduledAsync(new ScheduledMessageQuery { GroupId = $"booking/{bookingId}" }, Token);

        listed.TotalCount.ShouldBe(3);
        listed.Messages.ShouldAllBe(x => x.Source == ScheduledMessageSource.Store && x.IsCancellable);
        listed.Messages.Select(x => x.MessageType).ShouldContain(typeof(FiAncillaryReminder).ToMessageTypeName());
    }
}

// GH-6222. Fisher writes the inbox through its own session, so it gets the listing facts too
public class scheduled_message_query_compliance_with_fisher : ScheduledMessageQueryCompliance
{
    private readonly FisherTestDatabase theDatabase = Servers.CreateDatabase("query_scheduled_6222");

    protected override void configureStorage(WolverineOptions opts) => opts.UseFisher(theDatabase);

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        theDatabase.Dispose();
    }
}

public interface IFiReminderStore : IDocumentStore;

public class FiBooking
{
    public string Id { get; set; } = null!;
    public bool Cancelled { get; set; }
}

public record FisherBookingReminder(string BookingId);

public record CancelFisherBooking(string BookingId);

public record ScheduleFiAncillaryReminder(string BookingId);

public record FiAncillaryReminder(string BookingId);

public static class FisherBookingHandler
{
    public static void Handle(FisherBookingReminder reminder)
    {
    }

    // The booking change and the cancellation of its reminders go together: the reminders are only cancelled once
    // the Fisher transaction commits
    public static CancelScheduled Handle(CancelFisherBooking command, IDocumentSession session)
    {
        session.Insert(new FiBooking { Id = command.BookingId, Cancelled = true });
        return CancelScheduled.ForGroup($"booking/{command.BookingId}");
    }
}

[FisherStore(typeof(IFiReminderStore))]
public static class FiAncillaryReminderHandler
{
    public static DeliveryMessage<FiAncillaryReminder> Handle(ScheduleFiAncillaryReminder command,
        IDocumentSession session)
    {
        session.Store(new FiBooking { Id = command.BookingId });
        return new FiAncillaryReminder(command.BookingId).ScheduleToGroup($"booking/{command.BookingId}", 1.Hours());
    }

    public static void Handle(FiAncillaryReminder reminder)
    {
    }
}
