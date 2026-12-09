using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Polecat;
using Wolverine.Tracking;
using Wolverine.Util;
using DocumentAlreadyExistsException = JasperFx.DocumentAlreadyExistsException;

namespace PolecatTests.ScheduledJobs;

// GH-6360. The Polecat twins of MartenTests.ScheduledJobs.cancelling_scheduled_messages_with_marten

// GH-6187 / GH-5602. Polecat writes the inbox through its own session, so it gets the compliance facts too
public class scheduled_message_cancellation_compliance_with_polecat : ScheduledMessageCancellationCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = "cancel_compliance_polecat";
            })
            .IntegrateWithWolverine(x => x.MessageStorageSchemaName = "cancel_compliance_polecat");
    }
}

// GH-6200. Scheduled messages still waiting, unsent, in Polecat's outbox
public class outbox_scheduled_message_cancellation_compliance_with_polecat
    : OutboxScheduledMessageCancellationCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = "outbox_cancel_6200_polecat";
            })
            .IntegrateWithWolverine(x => x.MessageStorageSchemaName = "outbox_cancel_6200_polecat");
    }

    [Fact]
    public async Task a_message_a_polecat_session_schedules_waits_in_the_inbox_and_is_cancelled_there()
    {
        theDestination.Unavailable = true;

        // Inside a transaction, a message scheduled for a broker that schedules natively is held in the inbox until it
        // is due, not in the outbox
        await using (var scope = theHost.Services.CreateAsyncScope())
        {
            var outbox = scope.ServiceProvider.GetRequiredService<IPolecatOutbox>();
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
/// GH-6187. The CancelScheduled side effect in a Polecat handler happens with the handler's transaction: once it
/// commits, and not at all when it fails. Scheduled messages written through an ancillary Polecat store are found by
/// the same bus call
/// </summary>
public class cancelling_scheduled_messages_with_polecat : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                opts.Durability.ScheduledJobPollingTime = 1.Hours();

                opts.Services.AddPolecat(m =>
                    {
                        m.ConnectionString = Servers.SqlServerConnectionString;
                        m.DatabaseSchemaName = "pc_cancel_6187_main";
                    })
                    .IntegrateWithWolverine(x => x.MessageStorageSchemaName = "pc_cancel_6187_main");

                opts.Services.AddPolecatStore<IPcReminderStore>(m =>
                    {
                        m.Connection(Servers.SqlServerConnectionString);
                        m.DatabaseSchemaName = "pc_cancel_6187_reminders";
                    })
                    .IntegrateWithWolverine(x => x.SchemaName = "pc_cancel_6187_reminders");

                opts.Policies.AutoApplyTransactions();
                opts.Policies.UseDurableLocalQueues();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(PolecatBookingHandler))
                    .IncludeType(typeof(PcAncillaryReminderHandler));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(Token);

        await theHost.ResetResourceState();
        await theHost.DocumentStore().Advanced.Clean.DeleteAllDocumentsAsync(Token);
        await theHost.Services.GetRequiredService<IPcReminderStore>().Advanced.Clean.DeleteAllDocumentsAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private async Task scheduleRemindersAsync(string bookingId)
    {
        var bus = theHost.MessageBus();
        await bus.ScheduleAsync(new PolecatBookingReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });
        await bus.ScheduleAsync(new PolecatBookingReminder(bookingId), 2.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });
    }

    private async Task<int> waitingFor(string bookingId)
    {
        var results = await theHost.GetRuntime().Storage.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { GroupId = $"booking/{bookingId}" }, Token);
        return results.TotalCount;
    }

    [Fact]
    public async Task the_side_effect_cancels_once_the_polecat_transaction_commits()
    {
        var bookingId = Guid.NewGuid().ToString();
        await scheduleRemindersAsync(bookingId);
        (await waitingFor(bookingId)).ShouldBe(2);

        await theHost.InvokeMessageAndWaitAsync(new CancelPolecatBooking(bookingId));

        (await waitingFor(bookingId)).ShouldBe(0);

        await using var session = theHost.DocumentStore().QuerySession();
        (await session.LoadAsync<PcBooking>(bookingId, Token))!.Cancelled.ShouldBeTrue();
    }

    [Fact]
    public async Task nothing_is_cancelled_when_the_transaction_fails()
    {
        var bookingId = Guid.NewGuid().ToString();
        await scheduleRemindersAsync(bookingId);

        // The handler inserts the booking, so the second time fails on commit and rolls back
        await theHost.InvokeMessageAndWaitAsync(new CancelPolecatBooking(bookingId));
        await scheduleRemindersAsync(bookingId);

        await Should.ThrowAsync<DocumentAlreadyExistsException>(() =>
            theHost.MessageBus().InvokeAsync(new CancelPolecatBooking(bookingId), Token));

        (await waitingFor(bookingId)).ShouldBe(2);
    }

    [Fact]
    public async Task the_bus_finds_messages_scheduled_through_an_ancillary_store()
    {
        var bookingId = Guid.NewGuid().ToString();

        // The handler runs against IPcReminderStore, so its scheduled message is written to that store
        await theHost.InvokeMessageAndWaitAsync(new SchedulePcAncillaryReminder(bookingId));

        var result = await theHost.MessageBus().CancelScheduledGroupAsync($"booking/{bookingId}", Token);

        result.Cancelled.ShouldBe(1);
    }

    // GH-6222
    [Fact]
    public async Task the_bus_lists_messages_scheduled_in_the_main_and_an_ancillary_store()
    {
        var bookingId = Guid.NewGuid().ToString();
        await scheduleRemindersAsync(bookingId);
        await theHost.InvokeMessageAndWaitAsync(new SchedulePcAncillaryReminder(bookingId));

        var listed = await theHost.MessageBus()
            .QueryScheduledAsync(new ScheduledMessageQuery { GroupId = $"booking/{bookingId}" }, Token);

        listed.TotalCount.ShouldBe(3);
        listed.Messages.ShouldAllBe(x => x.Source == ScheduledMessageSource.Store && x.IsCancellable);
        listed.Messages.Select(x => x.MessageType).ShouldContain(typeof(PcAncillaryReminder).ToMessageTypeName());
    }
}

// GH-6222. Polecat writes the inbox through its own session, so it gets the listing facts too
public class scheduled_message_query_compliance_with_polecat : ScheduledMessageQueryCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = "query_scheduled_6222_polecat";
            })
            .IntegrateWithWolverine(x => x.MessageStorageSchemaName = "query_scheduled_6222_polecat");
    }
}

public interface IPcReminderStore : IDocumentStore;

public class PcBooking
{
    public string Id { get; set; } = null!;
    public bool Cancelled { get; set; }
}

public record PolecatBookingReminder(string BookingId);

public record CancelPolecatBooking(string BookingId);

public record SchedulePcAncillaryReminder(string BookingId);

public record PcAncillaryReminder(string BookingId);

public static class PolecatBookingHandler
{
    public static void Handle(PolecatBookingReminder reminder)
    {
    }

    // The booking change and the cancellation of its reminders go together: the reminders are only cancelled once
    // the Polecat transaction commits
    public static CancelScheduled Handle(CancelPolecatBooking command, IDocumentSession session)
    {
        session.Insert(new PcBooking { Id = command.BookingId, Cancelled = true });
        return CancelScheduled.ForGroup($"booking/{command.BookingId}");
    }
}

[PolecatStore(typeof(IPcReminderStore))]
public static class PcAncillaryReminderHandler
{
    public static DeliveryMessage<PcAncillaryReminder> Handle(SchedulePcAncillaryReminder command,
        IDocumentSession session)
    {
        session.Store(new PcBooking { Id = command.BookingId });
        return new PcAncillaryReminder(command.BookingId).ScheduleToGroup($"booking/{command.BookingId}", 1.Hours());
    }

    public static void Handle(PcAncillaryReminder reminder)
    {
    }
}
