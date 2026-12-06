using System.Diagnostics;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace Wolverine.ComplianceTests;

/// <summary>
/// GH-6222. Listing scheduled messages across every place Wolverine holds them, for every message store. A store's
/// suite subclasses this and supplies its persistence. One host holds a scheduled message in each place:
/// <list type="bullet">
/// <item>the store, for a durable local queue and, wrapped, for a TCP endpoint without native scheduling;</item>
/// <item>the in-memory scheduler of a buffered local queue, with a message store but without
/// <see cref="DurabilitySettings.AlwaysMakeScheduledMessagesDurable" />;</item>
/// <item>the outbox, for a <see cref="GatedTransport" /> destination that schedules natively and is down;</item>
/// <item>natively, for a stub endpoint standing in for a broker that schedules natively.</item>
/// </list>
/// Neither the scheduled message poller nor the outbox recovery runs here
/// </summary>
public abstract class ScheduledMessageQueryCompliance : IAsyncLifetime
{
    public const string OutboxDestinationName = "listing-6222";

    private static readonly TimeSpan FailureBound = 15.Seconds();

    protected IHost theHost = null!;
    protected readonly ShiftableClock theClock = new();
    protected GatedEndpoint theOutboxDestination = null!;

    protected static Uri OutboxDestinationUri => GatedTransport.ToUri(OutboxDestinationName);
    protected static readonly Uri NativeDestinationUri = new("stub://native6222");

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected static readonly string StoreReminderType = typeof(ListedStoreReminder).ToMessageTypeName();
    protected static readonly string WrappedNoticeType = typeof(ListedWrappedNotice).ToMessageTypeName();
    protected static readonly string MemoryReminderType = typeof(ListedMemoryReminder).ToMessageTypeName();
    protected static readonly string OutboxNoticeType = typeof(ListedOutboxNotice).ToMessageTypeName();
    protected static readonly string NativeNoticeType = typeof(ListedNativeNotice).ToMessageTypeName();

    /// <summary>Wire this provider's message persistence into the options</summary>
    protected abstract void configureStorage(WolverineOptions opts);

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ListedMessagesHandler));

                configureStorage(opts);
                opts.Durability.Mode = DurabilityMode.Solo;

                // Nothing here may be released by the scheduled message poller or the outbox recovery
                opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                opts.Durability.ScheduledJobPollingTime = 1.Hours();

                // Held in the store
                opts.LocalQueue("durable6222").UseDurableInbox();
                opts.PublishMessage<ListedStoreReminder>().ToLocalQueue("durable6222");
                opts.PublishMessage<ListedWrappedNotice>().ToPort(PortFinder.GetAvailablePort());

                // Held in memory, though there is a message store: since 7.0 a message store keeps these unless told not to
                opts.Durability.AlwaysMakeScheduledMessagesDurable = false;
                opts.LocalQueue("buffered6222").BufferedInMemory();
                opts.PublishMessage<ListedMemoryReminder>().ToLocalQueue("buffered6222");

                // Held in the outbox while the destination is down
                var transport = opts.Transports.GetOrCreate<GatedTransport>();
                theOutboxDestination = transport.Endpoints[OutboxDestinationName];
                theOutboxDestination.Mode = EndpointMode.Durable;
                theOutboxDestination.SupportsNativeScheduling = true;
                theOutboxDestination.PingIntervalForCircuitResume = 100.Milliseconds();
                opts.PublishMessage<ListedOutboxNotice>().To(OutboxDestinationUri);

                // Handed to a broker to schedule natively
                opts.PublishMessage<ListedNativeNotice>().To(NativeDestinationUri);

                opts.Services.AddSingleton<TimeProvider>(theClock);
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(Token);

        await theHost.ResetResourceState();
    }

    public virtual async ValueTask DisposeAsync()
    {
        // Nothing may still be waiting on the destination when the host stops
        theOutboxDestination.Unavailable = false;
        theOutboxDestination.SendGate.Open();

        await theHost.StopAsync();
        theHost.Dispose();
    }

    private WolverineRuntime theRuntime => (WolverineRuntime)theHost.GetRuntime();

    private DurableSendingAgent theOutboxSendingAgent =>
        (DurableSendingAgent)theRuntime.Endpoints.GetOrBuildSendingAgent(OutboxDestinationUri);

    protected static DeliveryOptions inGroup(string groupId) => new() { GroupId = groupId };

    private async Task waitUntilHeldAsync(params Guid[] envelopeIds)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!envelopeIds.All(theOutboxSendingAgent.IsHeldForRetry))
        {
            if (stopwatch.Elapsed > FailureBound)
            {
                throw new TimeoutException("The sending agent never held the scheduled messages for retry");
            }

            await Task.Delay(25, Token);
        }
    }

    /// <summary>
    /// Schedule for the outbox destination while it is down, and wait until the sending agent holds the message
    /// </summary>
    protected async Task<IScheduledMessage> scheduleInTheOutboxAsync(IMessageBus bus, ListedOutboxNotice message,
        DateTimeOffset time, string groupId)
    {
        theOutboxDestination.Unavailable = true;
        var scheduled = await bus.ScheduleWithCancellationAsync(message, time, inGroup(groupId));
        await waitUntilHeldAsync(scheduled.EnvelopeIds.ToArray());
        return scheduled;
    }

    /// <summary>
    /// An outbox row written straight to the store, owned by <paramref name="ownerId" />
    /// </summary>
    protected async Task<Envelope> storeOutboxRowAsync(int ownerId, string groupId)
    {
        var envelope = new Envelope(new ListedOutboxNotice("stored"))
        {
            Destination = OutboxDestinationUri,
            ScheduledTime = DateTimeOffset.UtcNow.AddHours(1),
            GroupId = groupId,
            MessageType = OutboxNoticeType,
            ContentType = "application/json",
            Data = "{\"BookingId\":\"stored\"}"u8.ToArray()
        };

        await theRuntime.Storage.Outbox.StoreOutgoingAsync(envelope, ownerId);
        return envelope;
    }

    /// <summary>
    /// What a transport that supports native cancellation does once the broker answers with its handle
    /// </summary>
    protected Task bindNativeHandleAsync(Guid envelopeId, Uri destination, DateTimeOffset scheduledTime,
        string groupId, ISupportNativeScheduledCancellation canceller)
    {
        var envelope = new Envelope
        {
            Id = envelopeId,
            ScheduledTime = scheduledTime,
            Destination = destination,
            GroupId = groupId,
            MessageType = OutboxNoticeType,
            ContentType = "application/json",
            Data = "{}"u8.ToArray()
        };

        return theRuntime.NativeScheduled.BindAsync(envelope, 42L, canceller, CancellationToken.None);
    }

    /// <summary>
    /// One scheduled message in every place Wolverine holds them, an hour apart in this order
    /// </summary>
    protected async Task scheduleEverywhereAsync(IMessageBus bus, string bookingId, string groupId)
    {
        var start = DateTimeOffset.UtcNow.AddHours(1);

        await bus.ScheduleAsync(new ListedStoreReminder(bookingId), start, inGroup(groupId));
        await bus.ScheduleAsync(new ListedWrappedNotice(bookingId), start.AddHours(1), inGroup(groupId));
        await bus.ScheduleAsync(new ListedMemoryReminder(bookingId), start.AddHours(2), inGroup(groupId));
        await scheduleInTheOutboxAsync(bus, new ListedOutboxNotice(bookingId), start.AddHours(3), groupId);
        await bus.ScheduleAsync(new ListedNativeNotice(bookingId), start.AddHours(4), inGroup(groupId));
    }

    [Fact]
    public async Task every_holder_is_listed_with_its_source_and_whether_it_can_be_cancelled()
    {
        var bus = theHost.MessageBus();
        await scheduleEverywhereAsync(bus, "1", "booking/1");
        await scheduleEverywhereAsync(bus, "2", "booking/2");

        var results = await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, Token);

        results.TotalCount.ShouldBe(5);
        results.Messages.Select(x => (x.MessageType, x.Source, x.IsCancellable)).ShouldBe([
            (StoreReminderType, ScheduledMessageSource.Store, true),
            (WrappedNoticeType, ScheduledMessageSource.Store, true),
            (MemoryReminderType, ScheduledMessageSource.InMemory, true),
            (OutboxNoticeType, ScheduledMessageSource.Outbox, true),

            // The stub broker cannot cancel what it scheduled
            (NativeNoticeType, ScheduledMessageSource.Native, false)
        ]);

        results.Messages.ShouldAllBe(x => x.GroupId == "booking/1");
        new Uri(results.Messages.Single(x => x.Source == ScheduledMessageSource.Outbox).Destination!)
            .ShouldBe(OutboxDestinationUri);
        new Uri(results.Messages.Single(x => x.Source == ScheduledMessageSource.Native).Destination!)
            .ShouldBe(NativeDestinationUri);

        results.CountsBySource[ScheduledMessageSource.Store].ShouldBe(2);
        results.CountsBySource[ScheduledMessageSource.InMemory].ShouldBe(1);
        results.CountsBySource[ScheduledMessageSource.Outbox].ShouldBe(1);
        results.CountsBySource[ScheduledMessageSource.Native].ShouldBe(1);
    }

    [Fact]
    public async Task the_runtime_lists_the_same_outside_a_message_context()
    {
        await scheduleEverywhereAsync(theHost.MessageBus(), "1", "booking/1");

        var results = await theHost.GetRuntime()
            .QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, Token);

        results.TotalCount.ShouldBe(5);
        results.Messages.Select(x => x.Source).Distinct().Count().ShouldBe(4);
    }

    [Fact]
    public async Task every_listed_cancellable_message_is_cancelled_by_its_id()
    {
        var bus = theHost.MessageBus();
        await scheduleEverywhereAsync(bus, "1", "booking/1");

        var listed = await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, Token);
        var cancellable = listed.Messages.Where(x => x.IsCancellable).Select(x => x.Id).ToArray();
        cancellable.Length.ShouldBe(4);

        var result = await bus.CancelScheduledAsync(new ScheduledMessageQuery { MessageIds = cancellable }, Token);
        result.Cancelled.ShouldBe(4);
        result.NotCancellable.ShouldBe(0);

        // Only the natively scheduled message is left
        var remaining = await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, Token);
        remaining.Messages.Single().Source.ShouldBe(ScheduledMessageSource.Native);
    }

    [Fact]
    public async Task a_store_row_already_due_is_listed_but_not_cancellable()
    {
        var bus = theHost.MessageBus();
        await bus.ScheduleAsync(new ListedStoreReminder("1"), DateTimeOffset.UtcNow.AddHours(1), inGroup("booking/1"));

        // Due now by the application's clock, so the scheduler may already be running it
        theClock.Advance(2.Hours());

        var row = (await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, Token))
            .Messages.Single();
        row.Source.ShouldBe(ScheduledMessageSource.Store);
        row.IsCancellable.ShouldBeFalse();
    }

    [Fact]
    public async Task an_outbox_row_no_node_owns_is_cancellable()
    {
        var row = await storeOutboxRowAsync(TransportConstants.AnyNode, "booking/1");

        var listed = (await theHost.MessageBus()
            .QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, Token)).Messages.Single();

        listed.Id.ShouldBe(row.Id);
        listed.Source.ShouldBe(ScheduledMessageSource.Outbox);
        listed.IsCancellable.ShouldBeTrue();
    }

    [Fact]
    public async Task an_outbox_row_another_node_owns_is_listed_but_not_cancellable()
    {
        var row = await storeOutboxRowAsync(999_999, "booking/1");

        var listed = (await theHost.MessageBus()
            .QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, Token)).Messages.Single();

        listed.Id.ShouldBe(row.Id);
        listed.Source.ShouldBe(ScheduledMessageSource.Outbox);
        listed.IsCancellable.ShouldBeFalse();
    }

    [Fact]
    public async Task a_held_outbox_row_a_broker_also_knows_is_listed_once_from_the_outbox()
    {
        var bus = theHost.MessageBus();
        var scheduled = await scheduleInTheOutboxAsync(bus, new ListedOutboxNotice("1"),
            DateTimeOffset.UtcNow.AddHours(1), "booking/1");

        var canceller = new ListingCanceller();
        await bindNativeHandleAsync(scheduled.EnvelopeIds.Single(), OutboxDestinationUri, scheduled.ScheduledTime,
            "booking/1", canceller);

        var listed = await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, Token);
        listed.TotalCount.ShouldBe(1);
        listed.Messages.Single().Source.ShouldBe(ScheduledMessageSource.Outbox);
        listed.CountsBySource[ScheduledMessageSource.Native].ShouldBe(0);

        // As cancelling answers for it: from the outbox, never the broker
        (await bus.CancelScheduledGroupAsync("booking/1", Token)).Cancelled.ShouldBe(1);
        canceller.Cancelled.ShouldBe(0);
    }

    [Fact]
    public async Task an_outbox_row_being_sent_that_a_broker_already_has_is_listed_once_as_native()
    {
        var row = await storeOutboxRowAsync(999_999, "booking/1");

        var canceller = new ListingCanceller();
        await bindNativeHandleAsync(row.Id, OutboxDestinationUri, row.ScheduledTime!.Value, "booking/1", canceller);

        var listed = await theHost.MessageBus()
            .QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, Token);

        listed.TotalCount.ShouldBe(1);
        var message = listed.Messages.Single();
        message.Id.ShouldBe(row.Id);
        message.Source.ShouldBe(ScheduledMessageSource.Native);
        message.IsCancellable.ShouldBeTrue();
        listed.CountsBySource[ScheduledMessageSource.Outbox].ShouldBe(0);

        // As cancelling answers for it: through the broker
        (await theHost.MessageBus().CancelScheduledGroupAsync("booking/1", Token)).Cancelled.ShouldBe(1);
        canceller.Cancelled.ShouldBe(1);
    }

    [Fact]
    public async Task filters_apply_across_every_holder()
    {
        var bus = theHost.MessageBus();
        await scheduleEverywhereAsync(bus, "1", "booking/1");
        await scheduleEverywhereAsync(bus, "2", "booking/2");

        async Task<IReadOnlyList<ScheduledMessageSummary>> list(ScheduledMessageQuery query) =>
            (await bus.QueryScheduledAsync(query, Token)).Messages;

        (await list(new ScheduledMessageQuery())).Count.ShouldBe(10);

        // By message type, a wrapped one included, in every holder
        foreach (var type in new[]
                 {
                     StoreReminderType, WrappedNoticeType, MemoryReminderType, OutboxNoticeType, NativeNoticeType
                 })
        {
            var ofType = await list(new ScheduledMessageQuery { MessageType = type });
            ofType.Count.ShouldBe(2);
            ofType.ShouldAllBe(x => x.MessageType == type);
        }

        // By execution time: the wrapped notice, the in-memory reminder and the outbox notice
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var window = await list(new ScheduledMessageQuery
        {
            GroupId = "booking/1", ExecutionTimeFrom = start.AddMinutes(30), ExecutionTimeTo = start.AddMinutes(210)
        });
        window.Select(x => x.Source).ShouldBe([
            ScheduledMessageSource.Store, ScheduledMessageSource.InMemory, ScheduledMessageSource.Outbox
        ]);

        // By id, from each holder
        var booking1 = await list(new ScheduledMessageQuery { GroupId = "booking/1" });
        var byIds = await list(new ScheduledMessageQuery { MessageIds = booking1.Select(x => x.Id).ToArray() });
        byIds.Select(x => x.Id).ShouldBe(booking1.Select(x => x.Id));
    }

    [Fact]
    public async Task a_wrapped_message_is_found_by_the_real_message_id()
    {
        var bus = theHost.MessageBus();
        var wrapped = await bus.ScheduleWithCancellationAsync(new ListedWrappedNotice("1"),
            DateTimeOffset.UtcNow.AddHours(1), inGroup("booking/1"));

        var listed = await bus.QueryScheduledAsync(
            new ScheduledMessageQuery { MessageIds = [wrapped.EnvelopeIds.Single()] }, Token);

        listed.Messages.Single().MessageType.ShouldBe(WrappedNoticeType);
    }

    [Fact]
    public async Task pages_across_every_holder_in_execution_time_order()
    {
        var bus = theHost.MessageBus();
        await scheduleEverywhereAsync(bus, "1", "paging");
        await scheduleEverywhereAsync(bus, "2", "paging");

        var all = await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "paging", PageSize = 0 }, Token);
        all.TotalCount.ShouldBe(10);
        all.Messages.Count.ShouldBe(10);
        all.Messages.Select(x => x.ScheduledTime).ShouldBe(all.Messages.Select(x => x.ScheduledTime).Order());

        var paged = new List<ScheduledMessageSummary>();
        for (var page = 1; page <= 4; page++)
        {
            var results = await bus.QueryScheduledAsync(
                new ScheduledMessageQuery { GroupId = "paging", PageNumber = page, PageSize = 3 }, Token);

            results.PageNumber.ShouldBe(page);
            results.TotalCount.ShouldBe(10);
            results.CountsBySource[ScheduledMessageSource.Store].ShouldBe(4);
            paged.AddRange(results.Messages);
        }

        paged.Select(x => x.Id).ShouldBe(all.Messages.Select(x => x.Id));
    }

    [Fact]
    public async Task the_tenant_scopes_every_holder()
    {
        var tenantA = theHost.MessageBus();
        tenantA.TenantId = "a";
        await scheduleEverywhereAsync(tenantA, "1", "booking/1");

        var tenantB = theHost.MessageBus();
        tenantB.TenantId = "b";
        await scheduleEverywhereAsync(tenantB, "1", "booking/1");

        var forA = await tenantA.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, Token);
        forA.TotalCount.ShouldBe(5);
        forA.Messages.ShouldAllBe(x => x.TenantId == "a");

        // The runtime has no tenant: every tenant, unless the query names one
        var runtime = theHost.GetRuntime();
        (await runtime.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, Token))
            .TotalCount.ShouldBe(10);

        var forB = await runtime.QueryScheduledAsync(
            new ScheduledMessageQuery { GroupId = "booking/1", TenantId = "b" }, Token);
        forB.TotalCount.ShouldBe(5);
        forB.Messages.ShouldAllBe(x => x.TenantId == "b");
    }
}

public record ListedStoreReminder(string BookingId);

public record ListedWrappedNotice(string BookingId);

public record ListedMemoryReminder(string BookingId);

public record ListedOutboxNotice(string BookingId);

public record ListedNativeNotice(string BookingId);

public static class ListedMessagesHandler
{
    public static void Handle(ListedStoreReminder message)
    {
    }

    public static void Handle(ListedMemoryReminder message)
    {
    }
}

/// <summary>
/// Stands in for a broker that can cancel what it scheduled natively
/// </summary>
public class ListingCanceller : ISupportNativeScheduledCancellation
{
    private int _cancelled;

    public int Cancelled => _cancelled;

    public Task<bool> TryCancelScheduledAsync(NativeScheduledMessage message, CancellationToken token)
    {
        Interlocked.Increment(ref _cancelled);
        return Task.FromResult(true);
    }
}
