using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using DocumentAlreadyExistsException = JasperFx.DocumentAlreadyExistsException;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Marten;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Tracking;
using Wolverine.Util;

// The samples read as application code, which has no test cancellation token
#pragma warning disable xUnit1051

namespace MartenTests.ScheduledJobs;

// GH-6187 / GH-5602. Marten writes the inbox through its own session, so it gets the compliance facts too
public class scheduled_message_cancellation_compliance_with_marten : ScheduledMessageCancellationCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(m =>
            {
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = "cancel_compliance_marten";
            })
            .IntegrateWithWolverine(x => x.MessageStorageSchemaName = "cancel_compliance_marten");
    }
}

// GH-6200. Scheduled messages still waiting, unsent, in Marten's outbox
public class outbox_scheduled_message_cancellation_compliance_with_marten
    : OutboxScheduledMessageCancellationCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(m =>
            {
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = "outbox_cancel_6200_marten";
            })
            .IntegrateWithWolverine(x => x.MessageStorageSchemaName = "outbox_cancel_6200_marten");
    }

    [Fact]
    public async Task a_message_a_marten_session_schedules_waits_in_the_inbox_and_is_cancelled_there()
    {
        theDestination.Unavailable = true;

        // Inside a transaction, a message scheduled for a broker that schedules natively is held in the inbox until it
        // is due, not in the outbox
        using (var scope = theHost.Services.CreateScope())
        {
            var outbox = scope.ServiceProvider.GetRequiredService<IMartenOutbox>();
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
/// GH-6187. The CancelScheduled side effect in a Marten handler happens with the handler's transaction: once it
/// commits, and not at all when it fails. Scheduled messages written through an ancillary Marten store are found by
/// the same bus call
/// </summary>
public class cancelling_scheduled_messages_with_marten : IAsyncLifetime
{
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                opts.Durability.ScheduledJobPollingTime = 1.Hours();

                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "cancel_6187_main";
                    })
                    .IntegrateWithWolverine(x => x.MessageStorageSchemaName = "cancel_6187_main");

                opts.Services.AddMartenStore<IReminderStore>(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "cancel_6187_reminders";
                    })
                    .IntegrateWithWolverine(x => x.SchemaName = "cancel_6187_reminders");

                opts.Policies.AutoApplyTransactions();
                opts.Policies.UseDurableLocalQueues();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(MartenBookingHandler))
                    .IncludeType(typeof(AncillaryReminderHandler));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await theHost.ResetResourceState();
        await theHost.DocumentStore().Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Booking));
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private async Task scheduleRemindersAsync(string bookingId)
    {
        var bus = theHost.MessageBus();
        await bus.ScheduleAsync(new MartenBookingReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });
        await bus.ScheduleAsync(new MartenBookingReminder(bookingId), 2.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });
    }

    private async Task<int> waitingFor(string bookingId)
    {
        var results = await theHost.GetRuntime().Storage.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { GroupId = $"booking/{bookingId}" }, CancellationToken.None);
        return results.TotalCount;
    }

    [Fact]
    public async Task the_side_effect_cancels_once_the_marten_transaction_commits()
    {
        var bookingId = Guid.NewGuid().ToString();
        await scheduleRemindersAsync(bookingId);
        (await waitingFor(bookingId)).ShouldBe(2);

        await theHost.InvokeMessageAndWaitAsync(new CancelMartenBooking(bookingId));

        (await waitingFor(bookingId)).ShouldBe(0);

        await using var session = theHost.DocumentStore().QuerySession();
        (await session.LoadAsync<Booking>(bookingId))!.Cancelled.ShouldBeTrue();
    }

    [Fact]
    public async Task nothing_is_cancelled_when_the_transaction_fails()
    {
        var bookingId = Guid.NewGuid().ToString();
        await scheduleRemindersAsync(bookingId);

        // The handler inserts the booking, so the second time fails on commit and rolls back
        await theHost.InvokeMessageAndWaitAsync(new CancelMartenBooking(bookingId));
        await scheduleRemindersAsync(bookingId);

        await Should.ThrowAsync<DocumentAlreadyExistsException>(() =>
            theHost.MessageBus().InvokeAsync(new CancelMartenBooking(bookingId)));

        (await waitingFor(bookingId)).ShouldBe(2);
    }

    [Fact]
    public async Task the_bus_finds_messages_scheduled_through_an_ancillary_store()
    {
        var bookingId = Guid.NewGuid().ToString();

        // The handler runs against IReminderStore, so its scheduled message is written to that store
        await theHost.InvokeMessageAndWaitAsync(new ScheduleAncillaryReminder(bookingId));

        var result = await theHost.MessageBus().CancelScheduledGroupAsync($"booking/{bookingId}");

        result.Cancelled.ShouldBe(1);
    }

    // GH-6222
    [Fact]
    public async Task the_bus_lists_messages_scheduled_in_the_main_and_an_ancillary_store()
    {
        var bookingId = Guid.NewGuid().ToString();
        await scheduleRemindersAsync(bookingId);
        await theHost.InvokeMessageAndWaitAsync(new ScheduleAncillaryReminder(bookingId));

        var listed = await theHost.MessageBus()
            .QueryScheduledAsync(new ScheduledMessageQuery { GroupId = $"booking/{bookingId}" });

        listed.TotalCount.ShouldBe(3);
        listed.Messages.ShouldAllBe(x => x.Source == ScheduledMessageSource.Store && x.IsCancellable);
        listed.Messages.Select(x => x.MessageType).ShouldContain(typeof(AncillaryReminder).ToMessageTypeName());
    }
}

// GH-6222. Marten writes the inbox through its own session, so it gets the listing facts too
public class scheduled_message_query_compliance_with_marten : ScheduledMessageQueryCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(m =>
            {
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = "query_scheduled_6222_marten";
            })
            .IntegrateWithWolverine(x => x.MessageStorageSchemaName = "query_scheduled_6222_marten");
    }
}

public interface IReminderStore : IDocumentStore;

public class Booking
{
    public string Id { get; set; } = null!;
    public bool Cancelled { get; set; }
}

public record MartenBookingReminder(string BookingId);

public record CancelMartenBooking(string BookingId);

public record ScheduleAncillaryReminder(string BookingId);

public record AncillaryReminder(string BookingId);

#region sample_cancel_scheduled_side_effect_with_marten

public static class MartenBookingHandler
{
    public static void Handle(MartenBookingReminder reminder)
    {
    }

    // The booking change and the cancellation of its reminders go together: the reminders are only cancelled once
    // the Marten transaction commits
    public static CancelScheduled Handle(CancelMartenBooking command, IDocumentSession session)
    {
        session.Insert(new Booking { Id = command.BookingId, Cancelled = true });
        return CancelScheduled.ForGroup($"booking/{command.BookingId}");
    }
}

#endregion

[MartenStore(typeof(IReminderStore))]
public static class AncillaryReminderHandler
{
    public static DeliveryMessage<AncillaryReminder> Handle(ScheduleAncillaryReminder command,
        IDocumentSession session)
    {
        session.Store(new Booking { Id = command.BookingId });
        return new AncillaryReminder(command.BookingId).ScheduleToGroup($"booking/{command.BookingId}", 1.Hours());
    }

    public static void Handle(AncillaryReminder reminder)
    {
    }
}
