// The samples read as application code, which has no test cancellation token
#pragma warning disable xUnit1051

using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime;
using Wolverine.Runtime.Scheduled;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Runtime.Scheduled;

/// <summary>
/// GH-6222. Listing scheduled messages everywhere Wolverine holds them when there is no message store: the in-memory
/// scheduler, and the messages handed to a broker to schedule natively. The stub transport stands in for a broker that
/// schedules natively, and a fake canceller for one that can cancel there too
/// </summary>
public class querying_scheduled_messages_across_holders : IAsyncLifetime
{
    private IHost theHost = null!;

    private static readonly string ReminderType = typeof(ListedReminder).ToMessageTypeName();
    private static readonly string NoticeType = typeof(ListedPartnerNotice).ToMessageTypeName();

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ListedReminderHandler));

                // A broker that schedules natively: the stub transport stands in for one here
                opts.PublishMessage<ListedPartnerNotice>().To("stub://partner6222");
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private WolverineRuntime theRuntime => (WolverineRuntime)theHost.GetRuntime();

    // What a transport that supports native cancellation does once the broker answers with its handle
    private Task bindNativeHandleAsync(Guid envelopeId, DateTimeOffset scheduledTime, object handle)
    {
        var envelope = new Envelope
        {
            Id = envelopeId,
            ScheduledTime = scheduledTime,
            Destination = new Uri("stub://partner6222"),
            MessageType = NoticeType,
            ContentType = "application/json",
            Data = "{}"u8.ToArray()
        };

        return theRuntime.NativeScheduled.BindAsync(envelope, handle,
            new native_scheduled_cancellation_seam.FakeCanceller(), CancellationToken.None);
    }

    #region sample_query_scheduled_messages_across_every_holder

    [Fact]
    public async Task list_scheduled_messages_wherever_they_are_held()
    {
        var bus = theHost.MessageBus();

        // Without a message store, a message for a local queue waits in Wolverine's in-memory scheduler
        await bus.ScheduleAsync(new ListedReminder("1"), 1.Hours(), new DeliveryOptions { GroupId = "booking/1" });

        // A message for a broker that schedules natively is handed to the broker
        await bus.ScheduleAsync(new ListedPartnerNotice("1"), 2.Hours(), new DeliveryOptions { GroupId = "booking/1" });

        var results = await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" });

        results.TotalCount.ShouldBe(2);

        // Ordered by execution time
        var inMemory = results.Messages[0];
        inMemory.MessageType.ShouldBe(ReminderType);
        inMemory.Source.ShouldBe(ScheduledMessageSource.InMemory);
        inMemory.IsCancellable.ShouldBeTrue();

        var native = results.Messages[1];
        native.MessageType.ShouldBe(NoticeType);
        native.Source.ShouldBe(ScheduledMessageSource.Native);
        new Uri(native.Destination!).ShouldBe(new Uri("stub://partner6222"));

        // The stub broker cannot cancel what it scheduled, so Wolverine says so
        native.IsCancellable.ShouldBeFalse();

        // And how many are held where, across every page
        results.CountsBySource[ScheduledMessageSource.InMemory].ShouldBe(1);
        results.CountsBySource[ScheduledMessageSource.Native].ShouldBe(1);
        results.CountsBySource[ScheduledMessageSource.Store].ShouldBe(0);
        results.CountsBySource[ScheduledMessageSource.Outbox].ShouldBe(0);
    }

    [Fact]
    public async Task cancel_a_listed_message_by_its_id()
    {
        var bus = theHost.MessageBus();
        await bus.ScheduleAsync(new ListedReminder("1"), 1.Hours(), new DeliveryOptions { GroupId = "booking/1" });

        var listed = await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" });
        var row = listed.Messages.Single(x => x.IsCancellable);

        var result = await bus.CancelScheduledAsync(row.Id);
        result.Cancelled.ShouldBe(1);

        (await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" })).TotalCount.ShouldBe(0);
    }

    [Fact]
    public async Task list_from_outside_a_message_context()
    {
        await theHost.MessageBus().ScheduleAsync(new ListedReminder("1"), 1.Hours(),
            new DeliveryOptions { GroupId = "booking/1" });

        // For agents and tools with no message context, such as a monitoring console
        IWolverineRuntime runtime = theHost.GetRuntime();
        var results = await runtime.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" });

        results.Messages.Single().Source.ShouldBe(ScheduledMessageSource.InMemory);
    }

    #endregion

    [Fact]
    public async Task a_native_row_is_cancellable_once_the_broker_handle_is_bound()
    {
        var bus = theHost.MessageBus();
        var scheduled = await bus.ScheduleWithCancellationAsync(new ListedPartnerNotice("1"),
            DateTimeOffset.UtcNow.AddHours(1), new DeliveryOptions { GroupId = "booking/1", TenantId = "red" });

        var before = await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" });
        before.Messages.Single().IsCancellable.ShouldBeFalse();

        await bindNativeHandleAsync(scheduled.EnvelopeIds.Single(), scheduled.ScheduledTime, 42L);

        var after = await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" });
        var row = after.Messages.Single();
        row.Id.ShouldBe(scheduled.EnvelopeIds.Single());
        row.Source.ShouldBe(ScheduledMessageSource.Native);
        row.IsCancellable.ShouldBeTrue();
        row.TenantId.ShouldBe("red");
        new Uri(row.Destination!).ShouldBe(new Uri("stub://partner6222"));
        row.ScheduledTime!.Value.ShouldBe(scheduled.ScheduledTime, 1.Seconds());
    }

    [Fact]
    public void a_native_handle_without_a_sender_that_can_cancel_is_not_cancellable()
    {
        // As a handle read back from the message store: no bound sender, and the stub sender cannot cancel
        var message = new NativeScheduledMessage(Guid.NewGuid(), new Uri("stub://partner6222"),
            DateTimeOffset.UtcNow.AddHours(1)) { NativeHandle = "42" };

        NativeScheduledMessages.ToSummary(theRuntime, message).IsCancellable.ShouldBeFalse();

        message.Canceller = new native_scheduled_cancellation_seam.FakeCanceller();
        NativeScheduledMessages.ToSummary(theRuntime, message).IsCancellable.ShouldBeTrue();
    }

    [Fact]
    public async Task filters_apply_to_every_holder()
    {
        var bus = theHost.MessageBus();
        var now = DateTimeOffset.UtcNow;

        var reminder = await bus.ScheduleWithCancellationAsync(new ListedReminder("1"), now.AddHours(1),
            new DeliveryOptions { GroupId = "booking/1" });
        await bus.ScheduleAsync(new ListedReminder("2"), now.AddHours(3), new DeliveryOptions { GroupId = "booking/2" });
        var notice = await bus.ScheduleWithCancellationAsync(new ListedPartnerNotice("1"), now.AddHours(2),
            new DeliveryOptions { GroupId = "booking/1" });
        await bus.ScheduleAsync(new ListedPartnerNotice("2"), now.AddHours(4),
            new DeliveryOptions { GroupId = "booking/2" });

        async Task<Guid[]> idsFor(ScheduledMessageQuery query) =>
            (await bus.QueryScheduledAsync(query)).Messages.Select(x => x.Id).ToArray();

        var everything = await idsFor(new ScheduledMessageQuery());
        everything.Length.ShouldBe(4);

        (await idsFor(new ScheduledMessageQuery { GroupId = "booking/1" }))
            .ShouldBe([reminder.EnvelopeIds.Single(), notice.EnvelopeIds.Single()]);

        (await idsFor(new ScheduledMessageQuery { MessageType = NoticeType, GroupId = "booking/1" }))
            .ShouldBe([notice.EnvelopeIds.Single()]);

        (await idsFor(new ScheduledMessageQuery
            {
                ExecutionTimeFrom = now.AddMinutes(90), ExecutionTimeTo = now.AddMinutes(210)
            }))
            .Length.ShouldBe(2);

        (await idsFor(new ScheduledMessageQuery
            {
                MessageIds = [reminder.EnvelopeIds.Single(), notice.EnvelopeIds.Single()]
            }))
            .ShouldBe([reminder.EnvelopeIds.Single(), notice.EnvelopeIds.Single()]);
    }

    [Fact]
    public async Task pages_across_every_holder_in_execution_time_order()
    {
        var bus = theHost.MessageBus();
        var start = DateTimeOffset.UtcNow.AddHours(1);

        // Interleaved: in memory on even minutes, natively scheduled on odd ones
        for (var i = 0; i < 10; i++)
        {
            object message = i % 2 == 0 ? new ListedReminder(i.ToString()) : new ListedPartnerNotice(i.ToString());
            await bus.ScheduleAsync(message, start.AddMinutes(i), new DeliveryOptions { GroupId = "paging" });
        }

        var all = await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "paging", PageSize = 0 });
        all.TotalCount.ShouldBe(10);
        all.Messages.Select(x => x.ScheduledTime).ShouldBe(all.Messages.Select(x => x.ScheduledTime).Order());
        all.Messages.Select(x => x.Source).Distinct().Count().ShouldBe(2);

        var paged = new List<ScheduledMessageSummary>();
        for (var page = 1; page <= 4; page++)
        {
            var results = await bus.QueryScheduledAsync(
                new ScheduledMessageQuery { GroupId = "paging", PageNumber = page, PageSize = 3 });

            results.PageNumber.ShouldBe(page);
            results.TotalCount.ShouldBe(10);
            results.CountsBySource[ScheduledMessageSource.InMemory].ShouldBe(5);
            results.CountsBySource[ScheduledMessageSource.Native].ShouldBe(5);
            paged.AddRange(results.Messages);
        }

        paged.Select(x => x.Id).ShouldBe(all.Messages.Select(x => x.Id));
    }

    [Fact]
    public async Task the_bus_tenant_scopes_what_it_lists()
    {
        var tenantA = theHost.MessageBus();
        tenantA.TenantId = "a";
        await tenantA.ScheduleAsync(new ListedReminder("1"), 1.Hours(), new DeliveryOptions { GroupId = "booking/1" });
        await tenantA.ScheduleAsync(new ListedPartnerNotice("1"), 1.Hours(),
            new DeliveryOptions { GroupId = "booking/1" });

        var tenantB = theHost.MessageBus();
        tenantB.TenantId = "b";
        await tenantB.ScheduleAsync(new ListedReminder("1"), 1.Hours(), new DeliveryOptions { GroupId = "booking/1" });

        (await tenantA.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" }))
            .Messages.ShouldAllBe(x => x.TenantId == "a");
        (await tenantA.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" })).TotalCount.ShouldBe(2);
        (await tenantB.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" })).TotalCount.ShouldBe(1);

        // The runtime has no tenant of its own: every tenant, unless the query names one
        var runtime = theHost.GetRuntime();
        (await runtime.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" })).TotalCount.ShouldBe(3);
        (await runtime.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1", TenantId = "b" }))
            .TotalCount.ShouldBe(1);
    }

    [Fact]
    public async Task the_test_message_context_records_the_query()
    {
        var context = new TestMessageContext();
        context.ScheduledMessageQueryResults = new ScheduledMessageResults
        {
            TotalCount = 1,
            Messages = [new ScheduledMessageSummary { Id = Guid.NewGuid(), Source = ScheduledMessageSource.Native }]
        };

        var results = await context.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" });

        results.Messages.Single().Source.ShouldBe(ScheduledMessageSource.Native);
        context.QueriedScheduledMessages.Single().GroupId.ShouldBe("booking/1");
    }
}

public record ListedReminder(string BookingId);

public record ListedPartnerNotice(string BookingId);

public static class ListedReminderHandler
{
    public static void Handle(ListedReminder reminder)
    {
    }
}
