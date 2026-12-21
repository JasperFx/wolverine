using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.EnvelopeManagement;
using Wolverine.Runtime;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.ComplianceTests;

/// <summary>
///     The read-only, body-free listings of a message store's outbox and inbox:
///     <see cref="IMessageStoreAdmin.SummarizeOutgoingAsync" />, <see cref="IMessageStoreAdmin.QueryOutgoingAsync" />,
///     <see cref="IMessageStoreAdmin.SummarizeIncomingAsync" /> and <see cref="IMessageStoreAdmin.QueryIncomingAsync" />
/// </summary>
public abstract class EnvelopeListingCompliance : IAsyncLifetime
{
    public static readonly Uri OrdersQueue = new("tcp://localhost:2501/orders");
    public static readonly Uri BillingQueue = new("tcp://localhost:2502/billing");

    public static readonly Uri OrdersListener = new("tcp://localhost:2601/orders");
    public static readonly Uri BillingListener = new("tcp://localhost:2602/billing");

    public const int ThisNode = 7;
    public const int OtherNode = 8;

    private IHost _host = null!;

    /// <summary>
    ///     Configure the message store under test. Called for every host a specification builds, all of which must
    ///     share one database
    /// </summary>
    protected abstract void configureStorage(WolverineOptions opts);

    /// <summary>
    ///     Runs once before the first host is built, to provision or clear a database
    /// </summary>
    protected virtual Task beforeEachAsync() => Task.CompletedTask;

    protected IMessageStore theStore => _host.Services.GetRequiredService<IWolverineRuntime>().Storage;

    public async ValueTask InitializeAsync()
    {
        await beforeEachAsync();

        _host = await buildHostAsync(_ => { });
        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task<IHost> buildHostAsync(Action<WolverineOptions> configure)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // Nothing recovers, sends or runs the seeded rows, so they stay where the specification put them
                opts.Durability.DurabilityAgentEnabled = false;

                opts.Discovery.DisableConventionalDiscovery();

                configureStorage(opts);
                configure(opts);

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    private static Envelope outgoing(Uri destination, string messageType = "Orders.ShipOrder")
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = destination;
        envelope.MessageType = messageType;
        envelope.Status = EnvelopeStatus.Outgoing;
        return envelope;
    }

    private async Task<Envelope> storeOutgoingAsync(Uri destination, int ownerId,
        string messageType = "Orders.ShipOrder")
    {
        var envelope = outgoing(destination, messageType);
        await theStore.Outbox.StoreOutgoingAsync(envelope, ownerId);
        return envelope;
    }

    private static Envelope incoming(Uri listener, int ownerId, string messageType = "Orders.ShipOrder")
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = listener;
        envelope.MessageType = messageType;
        envelope.OwnerId = ownerId;
        envelope.Status = EnvelopeStatus.Incoming;
        return envelope;
    }

    private async Task<Envelope> storeIncomingAsync(Uri listener, int ownerId,
        string messageType = "Orders.ShipOrder")
    {
        var envelope = incoming(listener, ownerId, messageType);
        await theStore.Inbox.StoreIncomingAsync(envelope);
        return envelope;
    }

    private async Task<Envelope> storeScheduledAsync(Uri listener, string messageType = "Orders.OrderTimeout")
    {
        var envelope = incoming(listener, TransportConstants.AnyNode, messageType);
        envelope.Status = EnvelopeStatus.Scheduled;
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddDays(1);
        await theStore.Inbox.StoreIncomingAsync(envelope);
        return envelope;
    }

    // A stored time is the database's clock, which is this machine's. Far off means it was read in the wrong time zone
    private static void shouldBeRecent(DateTimeOffset? stored)
    {
        stored.ShouldNotBeNull();
        (stored.Value - DateTimeOffset.UtcNow).Duration().ShouldBeLessThan(5.Minutes());
    }

    private static void shouldBeTheSameInstant(DateTimeOffset? stored, DateTimeOffset? expected)
    {
        stored.ShouldNotBeNull();
        expected.ShouldNotBeNull();
        (stored.Value - expected.Value).Duration().ShouldBeLessThan(1.Seconds());
    }

    [Fact]
    public async Task an_empty_store_has_nothing_to_list()
    {
        var token = TestContext.Current.CancellationToken;

        (await theStore.Admin.SummarizeOutgoingAsync(token)).ShouldBeEmpty();
        (await theStore.Admin.SummarizeIncomingAsync(token)).ShouldBeEmpty();

        var outgoingPage = await theStore.Admin.QueryOutgoingAsync(new OutgoingEnvelopeQuery(), token);
        outgoingPage.TotalCount.ShouldBe(0);
        outgoingPage.Envelopes.ShouldBeEmpty();
        outgoingPage.PageNumber.ShouldBe(1);
        outgoingPage.DatabaseUri.ShouldBe(theStore.Uri);

        var incomingPage = await theStore.Admin.QueryIncomingAsync(new IncomingEnvelopeQuery(), token);
        incomingPage.TotalCount.ShouldBe(0);
        incomingPage.Envelopes.ShouldBeEmpty();
        incomingPage.DatabaseUri.ShouldBe(theStore.Uri);
    }

    [Fact]
    public async Task summarizes_the_outbox_by_destination_and_owner()
    {
        for (var i = 0; i < 3; i++) await storeOutgoingAsync(OrdersQueue, TransportConstants.AnyNode);
        for (var i = 0; i < 2; i++) await storeOutgoingAsync(OrdersQueue, ThisNode);
        await storeOutgoingAsync(BillingQueue, OtherNode);

        var groups = await theStore.Admin.SummarizeOutgoingAsync(TestContext.Current.CancellationToken);

        groups.Select(x => (x.Database, x.Destination, x.OwnerId, x.Count)).ShouldBe([
                (theStore.Uri, OrdersQueue.ToString(), TransportConstants.AnyNode, 3L),
                (theStore.Uri, OrdersQueue.ToString(), ThisNode, 2L),
                (theStore.Uri, BillingQueue.ToString(), OtherNode, 1L)
            ], ignoreOrder: true);

        foreach (var group in groups)
        {
            shouldBeRecent(group.OldestTimestamp);
            shouldBeRecent(group.NewestTimestamp);
            group.OldestTimestamp!.Value.ShouldBeLessThanOrEqualTo(group.NewestTimestamp!.Value);
        }
    }

    [Fact]
    public async Task the_outbox_is_listed_oldest_first_with_the_oldest_and_newest_timestamps()
    {
        var first = await storeOutgoingAsync(OrdersQueue, ThisNode);

        // Some stores keep the timestamp to the second
        await Task.Delay(TimeSpan.FromMilliseconds(1100), TestContext.Current.CancellationToken);

        var second = await storeOutgoingAsync(OrdersQueue, ThisNode);

        var token = TestContext.Current.CancellationToken;
        var group = (await theStore.Admin.SummarizeOutgoingAsync(token)).ShouldHaveSingleItem();
        group.Count.ShouldBe(2);
        group.OldestTimestamp!.Value.ShouldBeLessThan(group.NewestTimestamp!.Value);

        var page = await theStore.Admin.QueryOutgoingAsync(new OutgoingEnvelopeQuery(), token);
        page.Envelopes.Select(x => x.Id).ShouldBe([first.Id, second.Id]);

        page.Envelopes[0].Timestamp.ShouldBe(group.OldestTimestamp);
        page.Envelopes[1].Timestamp.ShouldBe(group.NewestTimestamp);
    }

    [Fact]
    public async Task lists_an_outbox_row_from_its_columns()
    {
        var envelope = outgoing(OrdersQueue, "Orders.ShipOrder");
        envelope.Attempts = 3;
        await theStore.Outbox.StoreOutgoingAsync(envelope, ThisNode);

        var page = await theStore.Admin.QueryOutgoingAsync(new OutgoingEnvelopeQuery(),
            TestContext.Current.CancellationToken);

        page.TotalCount.ShouldBe(1);
        var row = page.Envelopes.ShouldHaveSingleItem();
        row.Id.ShouldBe(envelope.Id);
        row.MessageType.ShouldBe("Orders.ShipOrder");
        row.Destination.ShouldBe(OrdersQueue.ToString());
        row.OwnerId.ShouldBe(ThisNode);
        row.Attempts.ShouldBe(3);
        shouldBeTheSameInstant(row.DeliverBy, envelope.DeliverBy);
        shouldBeRecent(row.Timestamp);
    }

    [Fact]
    public async Task filters_the_outbox_by_destination_owner_and_message_type()
    {
        var unowned = await storeOutgoingAsync(OrdersQueue, TransportConstants.AnyNode);
        var owned = await storeOutgoingAsync(OrdersQueue, ThisNode);
        var billing = await storeOutgoingAsync(BillingQueue, ThisNode, "Billing.Invoice");

        async Task<Guid[]> idsFor(OutgoingEnvelopeQuery query)
        {
            var page = await theStore.Admin.QueryOutgoingAsync(query, TestContext.Current.CancellationToken);
            page.TotalCount.ShouldBe(page.Envelopes.Count);
            return page.Envelopes.Select(x => x.Id).OrderBy(x => x).ToArray();
        }

        Guid[] sorted(params Envelope[] envelopes) => envelopes.Select(x => x.Id).OrderBy(x => x).ToArray();

        (await idsFor(new OutgoingEnvelopeQuery { Destination = OrdersQueue.ToString() }))
            .ShouldBe(sorted(unowned, owned));

        (await idsFor(new OutgoingEnvelopeQuery { OwnerId = TransportConstants.AnyNode }))
            .ShouldBe(sorted(unowned));

        (await idsFor(new OutgoingEnvelopeQuery { OwnerId = ThisNode })).ShouldBe(sorted(owned, billing));

        (await idsFor(new OutgoingEnvelopeQuery { MessageType = "Billing.Invoice" })).ShouldBe(sorted(billing));

        (await idsFor(new OutgoingEnvelopeQuery { Destination = OrdersQueue.ToString(), OwnerId = ThisNode }))
            .ShouldBe(sorted(owned));

        (await idsFor(new OutgoingEnvelopeQuery { Destination = "tcp://localhost:2599/nowhere" })).ShouldBeEmpty();
    }

    [Fact]
    public async Task pages_the_outbox()
    {
        var stored = new List<Guid>();
        for (var i = 0; i < 7; i++)
        {
            stored.Add((await storeOutgoingAsync(OrdersQueue, i % 2 == 0 ? TransportConstants.AnyNode : ThisNode)).Id);
        }

        var token = TestContext.Current.CancellationToken;
        var listed = new List<Guid>();
        for (var pageNumber = 1; pageNumber <= 3; pageNumber++)
        {
            var page = await theStore.Admin.QueryOutgoingAsync(
                new OutgoingEnvelopeQuery { PageNumber = pageNumber, PageSize = 3 }, token);

            page.PageNumber.ShouldBe(pageNumber);
            page.PageSize.ShouldBe(3);
            page.TotalCount.ShouldBe(7);
            page.Envelopes.Count.ShouldBe(pageNumber < 3 ? 3 : 1);
            listed.AddRange(page.Envelopes.Select(x => x.Id));
        }

        listed.ShouldBe(stored, ignoreOrder: true);
        listed.Distinct().Count().ShouldBe(7);

        var pastTheEnd = await theStore.Admin.QueryOutgoingAsync(
            new OutgoingEnvelopeQuery { PageNumber = 4, PageSize = 3 }, token);
        pastTheEnd.Envelopes.ShouldBeEmpty();
        pastTheEnd.TotalCount.ShouldBe(7);
    }

    [Fact]
    public async Task a_page_is_bounded()
    {
        await storeOutgoingAsync(OrdersQueue, ThisNode);
        await storeOutgoingAsync(OrdersQueue, ThisNode);

        var token = TestContext.Current.CancellationToken;

        var tooLarge = await theStore.Admin.QueryOutgoingAsync(
            new OutgoingEnvelopeQuery { PageSize = StoredEnvelopeQuery.MaxPageSize + 1 }, token);
        tooLarge.PageSize.ShouldBe(StoredEnvelopeQuery.MaxPageSize);
        tooLarge.Envelopes.Count.ShouldBe(2);

        var tooSmall = await theStore.Admin.QueryIncomingAsync(
            new IncomingEnvelopeQuery { PageSize = 0, PageNumber = 0 }, token);
        tooSmall.PageSize.ShouldBe(1);
        tooSmall.PageNumber.ShouldBe(1);
    }

    [Fact]
    public async Task summarizes_the_inbox_by_listener_owner_and_status()
    {
        for (var i = 0; i < 2; i++) await storeIncomingAsync(OrdersListener, TransportConstants.AnyNode);
        await storeIncomingAsync(OrdersListener, ThisNode);
        await storeScheduledAsync(OrdersListener);
        await storeIncomingAsync(BillingListener, OtherNode);

        // Handled rows are kept for idempotency only, so they wait for nothing
        var handled = await storeIncomingAsync(BillingListener, ThisNode);
        await theStore.Inbox.MarkIncomingEnvelopeAsHandledAsync(handled);

        var groups = await theStore.Admin.SummarizeIncomingAsync(TestContext.Current.CancellationToken);

        groups.Select(x => (x.Database, x.ReceivedAt, x.OwnerId, x.Status, x.Count)).ShouldBe([
            (theStore.Uri, OrdersListener.ToString(), TransportConstants.AnyNode, EnvelopeStatus.Incoming, 2L),
            (theStore.Uri, OrdersListener.ToString(), TransportConstants.AnyNode, EnvelopeStatus.Scheduled, 1L),
            (theStore.Uri, OrdersListener.ToString(), ThisNode, EnvelopeStatus.Incoming, 1L),
            (theStore.Uri, BillingListener.ToString(), OtherNode, EnvelopeStatus.Incoming, 1L)
        ], ignoreOrder: true);

        foreach (var group in groups)
        {
            shouldBeRecent(group.OldestTimestamp);
            shouldBeRecent(group.NewestTimestamp);
            group.OldestTimestamp!.Value.ShouldBeLessThanOrEqualTo(group.NewestTimestamp!.Value);
        }
    }

    [Fact]
    public async Task lists_an_inbox_row_from_its_columns()
    {
        var scheduled = await storeScheduledAsync(OrdersListener, "Orders.OrderTimeout");

        var page = await theStore.Admin.QueryIncomingAsync(new IncomingEnvelopeQuery(),
            TestContext.Current.CancellationToken);

        page.TotalCount.ShouldBe(1);
        var row = page.Envelopes.ShouldHaveSingleItem();
        row.Id.ShouldBe(scheduled.Id);
        row.MessageType.ShouldBe("Orders.OrderTimeout");
        row.Status.ShouldBe(EnvelopeStatus.Scheduled);
        row.OwnerId.ShouldBe(TransportConstants.AnyNode);
        row.ReceivedAt.ShouldBe(OrdersListener.ToString());
        row.Attempts.ShouldBe(scheduled.Attempts);
        shouldBeTheSameInstant(row.ExecutionTime, scheduled.ScheduledTime);
        shouldBeRecent(row.Timestamp);
    }

    [Fact]
    public async Task filters_the_inbox_by_status_listener_owner_and_message_type()
    {
        var unowned = await storeIncomingAsync(OrdersListener, TransportConstants.AnyNode);
        var owned = await storeIncomingAsync(OrdersListener, ThisNode);
        var scheduled = await storeScheduledAsync(OrdersListener);
        var billing = await storeIncomingAsync(BillingListener, ThisNode, "Billing.Invoice");
        var handled = await storeIncomingAsync(BillingListener, OtherNode);
        await theStore.Inbox.MarkIncomingEnvelopeAsHandledAsync(handled);

        async Task<Guid[]> idsFor(IncomingEnvelopeQuery query)
        {
            var page = await theStore.Admin.QueryIncomingAsync(query, TestContext.Current.CancellationToken);
            page.TotalCount.ShouldBe(page.Envelopes.Count);
            return page.Envelopes.Select(x => x.Id).OrderBy(x => x).ToArray();
        }

        Guid[] sorted(params Envelope[] envelopes) => envelopes.Select(x => x.Id).OrderBy(x => x).ToArray();

        // Without a status, the rows that still wait
        (await idsFor(new IncomingEnvelopeQuery())).ShouldBe(sorted(unowned, owned, scheduled, billing));

        (await idsFor(new IncomingEnvelopeQuery { Status = EnvelopeStatus.Scheduled })).ShouldBe(sorted(scheduled));
        (await idsFor(new IncomingEnvelopeQuery { Status = EnvelopeStatus.Handled })).ShouldBe(sorted(handled));

        (await idsFor(new IncomingEnvelopeQuery { ReceivedAt = BillingListener.ToString() })).ShouldBe(sorted(billing));

        (await idsFor(new IncomingEnvelopeQuery { OwnerId = ThisNode })).ShouldBe(sorted(owned, billing));

        (await idsFor(new IncomingEnvelopeQuery { MessageType = "Billing.Invoice" })).ShouldBe(sorted(billing));

        (await idsFor(new IncomingEnvelopeQuery
        {
            ReceivedAt = OrdersListener.ToString(), OwnerId = TransportConstants.AnyNode,
            Status = EnvelopeStatus.Incoming
        })).ShouldBe(sorted(unowned));
    }

    [Fact]
    public async Task pages_the_inbox()
    {
        var stored = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            stored.Add((await storeIncomingAsync(OrdersListener, ThisNode)).Id);
        }

        var token = TestContext.Current.CancellationToken;
        var first = await theStore.Admin.QueryIncomingAsync(new IncomingEnvelopeQuery { PageSize = 2 }, token);
        var second = await theStore.Admin.QueryIncomingAsync(
            new IncomingEnvelopeQuery { PageSize = 2, PageNumber = 2 }, token);
        var third = await theStore.Admin.QueryIncomingAsync(
            new IncomingEnvelopeQuery { PageSize = 2, PageNumber = 3 }, token);

        first.TotalCount.ShouldBe(5);
        second.TotalCount.ShouldBe(5);
        third.TotalCount.ShouldBe(5);
        third.Envelopes.Count.ShouldBe(1);

        first.Envelopes.Concat(second.Envelopes).Concat(third.Envelopes).Select(x => x.Id)
            .ShouldBe(stored, ignoreOrder: true);

        var pastTheEnd = await theStore.Admin.QueryIncomingAsync(
            new IncomingEnvelopeQuery { PageSize = 2, PageNumber = 4 }, token);
        pastTheEnd.Envelopes.ShouldBeEmpty();
        pastTheEnd.TotalCount.ShouldBe(5);
    }

    [Fact]
    public async Task listing_changes_nothing()
    {
        var unowned = await storeOutgoingAsync(OrdersQueue, TransportConstants.AnyNode);
        var owned = await storeOutgoingAsync(OrdersQueue, OtherNode);
        var incomingRow = await storeIncomingAsync(OrdersListener, OtherNode);

        var token = TestContext.Current.CancellationToken;
        await theStore.Admin.SummarizeOutgoingAsync(token);
        await theStore.Admin.QueryOutgoingAsync(new OutgoingEnvelopeQuery(), token);
        await theStore.Admin.SummarizeIncomingAsync(token);
        await theStore.Admin.QueryIncomingAsync(new IncomingEnvelopeQuery(), token);

        var outbox = await theStore.Admin.AllOutgoingAsync();
        outbox.Single(x => x.Id == unowned.Id).OwnerId.ShouldBe(TransportConstants.AnyNode);
        outbox.Single(x => x.Id == owned.Id).OwnerId.ShouldBe(OtherNode);

        var inbox = (await theStore.Admin.AllIncomingAsync()).ShouldHaveSingleItem();
        inbox.Id.ShouldBe(incomingRow.Id);
        inbox.OwnerId.ShouldBe(OtherNode);
        inbox.Status.ShouldBe(EnvelopeStatus.Incoming);
    }

    [Fact]
    public async Task without_the_timestamp_columns_the_times_are_not_reported()
    {
        await _host.StopAsync();
        _host.Dispose();

        // The Wolverine 6.x layout: the timestamp columns are only provisioned for the stale times, and those are off
        _host = await buildHostAsync(opts =>
        {
            opts.Durability.AlwaysProvisionOptionalSchemaObjects = false;
            opts.Durability.OutboxStaleTime = null;
            opts.Durability.InboxStaleTime = null;
        });

        await storeOutgoingAsync(OrdersQueue, ThisNode);
        await storeIncomingAsync(OrdersListener, ThisNode);

        var token = TestContext.Current.CancellationToken;

        var outgoingGroup = (await theStore.Admin.SummarizeOutgoingAsync(token)).ShouldHaveSingleItem();
        outgoingGroup.Count.ShouldBe(1);
        outgoingGroup.OldestTimestamp.ShouldBeNull();
        outgoingGroup.NewestTimestamp.ShouldBeNull();

        var incomingGroup = (await theStore.Admin.SummarizeIncomingAsync(token)).ShouldHaveSingleItem();
        incomingGroup.Count.ShouldBe(1);
        incomingGroup.OldestTimestamp.ShouldBeNull();

        (await theStore.Admin.QueryOutgoingAsync(new OutgoingEnvelopeQuery(), token)).Envelopes
            .ShouldHaveSingleItem().Timestamp.ShouldBeNull();
        (await theStore.Admin.QueryIncomingAsync(new IncomingEnvelopeQuery(), token)).Envelopes
            .ShouldHaveSingleItem().Timestamp.ShouldBeNull();
    }
}
