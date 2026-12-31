using CoreTests.Runtime;
using JasperFx;
using JasperFx.Core;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Persistence.Durability;

public interface IOtherStore7158;

public interface IThirdStore7158;

public interface ITenantedStore7158;

/// <summary>
/// GH-7158. A tenant database that is down has had a write brake since GH-4659: its messages stop opening a connection
/// to it until one probe a cycle finds it back. An ancillary store had none, so while it was down every message for it
/// that went back to the broker -- all of those over <see cref="DurabilitySettings.StoreOutageWaitingLimit" /> since
/// GH-7135 / GH-7136 -- tried a connection to it again. It now has the same brake, kept per store for every listener.
/// </summary>
public class ancillary_store_write_brake_7158
{
    private readonly MockWolverineRuntime theRuntime = new();
    private readonly IMessageStore theMain = Substitute.For<IMessageStore>();
    private readonly IMessageStore theAncillary = Substitute.For<IMessageStore>();
    private readonly IMessageStore theThird = Substitute.For<IMessageStore>();
    private MessageStoreCollection theStores = null!;

    public ancillary_store_write_brake_7158()
    {
        theRuntime.Options.AutoBuildMessageStorageOnStartup = AutoCreate.None;
        theRuntime.DurabilitySettings.TenantWriteBrakeCycle = 10.Seconds();

        theMain.Uri.Returns(new Uri("wolverinedb://main"));
        theMain.Role.Returns(MessageStoreRole.Main);
        theRuntime.Storage = theMain;

        foreach (var (store, name) in new[] { (theAncillary, "other"), (theThird, "third") })
        {
            store.Name.Returns(name);
            store.Uri.Returns(new Uri($"wolverinedb://{name}"));
            store.Role.Returns(MessageStoreRole.Ancillary);
        }
    }

    private void buildStores(params AncillaryMessageStore[] extra)
    {
        theStores = new MessageStoreCollection(theRuntime, [theMain],
        [
            new AncillaryMessageStore(typeof(IOtherStore7158), theAncillary),
            new AncillaryMessageStore(typeof(IThirdStore7158), theThird),
            ..extra
        ]);
        theRuntime.StoresOverride = theStores;
    }

    // The listener's own inbox: the one DurableReceiver builds
    private DelegatingMessageInbox aListenersInbox() => new(theMain.Inbox, theStores, brakeAncillaryWrites: true);

    private static Envelope envelopeFor(IMessageStore store)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Store = store;
        return envelope;
    }

    private static void isDown(IMessageStore store)
    {
        store.Inbox.StoreIncomingAsync(Arg.Any<Envelope>())
            .Returns(_ => Task.FromException(new TimeoutException($"{store.Name} is unreachable")));
        store.Inbox.StoreIncomingAsync(Arg.Any<IReadOnlyList<Envelope>>())
            .Returns(_ => Task.FromException(new TimeoutException($"{store.Name} is unreachable")));
    }

    private static void isBack(IMessageStore store)
    {
        store.Inbox.StoreIncomingAsync(Arg.Any<Envelope>()).Returns(Task.CompletedTask);
        store.Inbox.StoreIncomingAsync(Arg.Any<IReadOnlyList<Envelope>>()).Returns(Task.CompletedTask);
    }

    private static int attemptsOn(IMessageStore store) =>
        store.Inbox.ReceivedCalls().Count(x => x.GetMethodInfo().Name == nameof(IMessageInbox.StoreIncomingAsync));

    [Fact]
    public async Task a_refused_write_holds_the_next_ones_without_connecting()
    {
        buildStores();
        isDown(theAncillary);
        var inbox = aListenersInbox();

        await Should.ThrowAsync<TimeoutException>(() => inbox.StoreIncomingAsync(envelopeFor(theAncillary)));

        for (var i = 0; i < 50; i++)
        {
            var refused = await Should.ThrowAsync<AncillaryStoreBrakedException>(() =>
                inbox.StoreIncomingAsync(envelopeFor(theAncillary)));
            refused.StoreName.ShouldBe("other");
        }

        // Before GH-7158, 51 connection attempts
        attemptsOn(theAncillary).ShouldBe(1);
    }

    [Fact]
    public async Task every_listener_shares_the_brake_of_a_store()
    {
        buildStores();
        isDown(theAncillary);

        await Should.ThrowAsync<TimeoutException>(() => aListenersInbox().StoreIncomingAsync(envelopeFor(theAncillary)));
        await Should.ThrowAsync<AncillaryStoreBrakedException>(() =>
            aListenersInbox().StoreIncomingAsync(envelopeFor(theAncillary)));

        attemptsOn(theAncillary).ShouldBe(1);
    }

    [Fact]
    public async Task one_write_a_cycle_tries_the_store_and_a_success_lifts_the_brake()
    {
        theRuntime.DurabilitySettings.TenantWriteBrakeCycle = 50.Milliseconds();
        buildStores();
        isDown(theAncillary);
        var inbox = aListenersInbox();

        await Should.ThrowAsync<TimeoutException>(() => inbox.StoreIncomingAsync(envelopeFor(theAncillary)));
        await Should.ThrowAsync<AncillaryStoreBrakedException>(() => inbox.StoreIncomingAsync(envelopeFor(theAncillary)));

        await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        isBack(theAncillary);

        // The probe, then everything again
        for (var i = 0; i < 5; i++) await inbox.StoreIncomingAsync(envelopeFor(theAncillary));

        attemptsOn(theAncillary).ShouldBe(6);
    }

    [Fact]
    public async Task a_probe_that_fails_holds_it_for_another_cycle()
    {
        theRuntime.DurabilitySettings.TenantWriteBrakeCycle = 50.Milliseconds();
        buildStores();
        isDown(theAncillary);
        var inbox = aListenersInbox();

        await Should.ThrowAsync<TimeoutException>(() => inbox.StoreIncomingAsync(envelopeFor(theAncillary)));
        await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);

        await Should.ThrowAsync<TimeoutException>(() => inbox.StoreIncomingAsync(envelopeFor(theAncillary)));
        await Should.ThrowAsync<AncillaryStoreBrakedException>(() => inbox.StoreIncomingAsync(envelopeFor(theAncillary)));

        attemptsOn(theAncillary).ShouldBe(2);
    }

    // It answered, so it is up
    [Fact]
    public async Task a_duplicate_lifts_the_brake_too()
    {
        theRuntime.DurabilitySettings.TenantWriteBrakeCycle = 50.Milliseconds();
        buildStores();
        isDown(theAncillary);
        var inbox = aListenersInbox();

        await Should.ThrowAsync<TimeoutException>(() => inbox.StoreIncomingAsync(envelopeFor(theAncillary)));
        await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);

        var duplicate = envelopeFor(theAncillary);
        theAncillary.Inbox.StoreIncomingAsync(Arg.Any<Envelope>())
            .Returns(Task.FromException(new DuplicateIncomingEnvelopeException(duplicate)));
        await Should.ThrowAsync<DuplicateIncomingEnvelopeException>(() => inbox.StoreIncomingAsync(duplicate));

        isBack(theAncillary);
        await inbox.StoreIncomingAsync(envelopeFor(theAncillary));
        attemptsOn(theAncillary).ShouldBe(3);
    }

    [Fact]
    public async Task a_batch_for_a_store_that_is_held_does_not_connect_either()
    {
        buildStores();
        isDown(theAncillary);
        var inbox = aListenersInbox();

        await Should.ThrowAsync<TimeoutException>(() =>
            inbox.StoreIncomingAsync([envelopeFor(theAncillary), envelopeFor(theAncillary)]));
        await Should.ThrowAsync<AncillaryStoreBrakedException>(() =>
            inbox.StoreIncomingAsync([envelopeFor(theAncillary), envelopeFor(theAncillary)]));

        attemptsOn(theAncillary).ShouldBe(1);
    }

    [Fact]
    public async Task the_other_stores_are_not_held()
    {
        buildStores();
        isDown(theAncillary);
        var inbox = aListenersInbox();

        await Should.ThrowAsync<TimeoutException>(() => inbox.StoreIncomingAsync(envelopeFor(theAncillary)));

        for (var i = 0; i < 3; i++)
        {
            await inbox.StoreIncomingAsync(envelopeFor(theThird));
            await inbox.StoreIncomingAsync(ObjectMother.Envelope());
        }

        attemptsOn(theThird).ShouldBe(3);
        attemptsOn(theMain).ShouldBe(3);
    }

    // A main store that is down pauses the listener for inbox recovery, as it always has
    [Fact]
    public async Task the_main_store_is_never_held()
    {
        buildStores();
        isDown(theMain);
        var inbox = aListenersInbox();

        for (var i = 0; i < 5; i++)
        {
            await Should.ThrowAsync<TimeoutException>(() => inbox.StoreIncomingAsync(ObjectMother.Envelope()));
            await Should.ThrowAsync<TimeoutException>(() => inbox.StoreIncomingAsync(envelopeFor(theMain)));
        }

        attemptsOn(theMain).ShouldBe(10);
    }

    // Durable local queues, scheduling and the dead letter queue keep the retries they have
    [Fact]
    public async Task only_a_listeners_inbox_is_held()
    {
        buildStores();
        isDown(theAncillary);
        var inbox = new DelegatingMessageInbox(theMain.Inbox, theStores);

        for (var i = 0; i < 5; i++)
        {
            await Should.ThrowAsync<TimeoutException>(() => inbox.StoreIncomingAsync(envelopeFor(theAncillary)));
        }

        attemptsOn(theAncillary).ShouldBe(5);
    }

    // Holding the whole store would hold its tenants whose databases work: its own per-tenant brakes (GH-4659) apply
    [Fact]
    public async Task a_multi_tenanted_ancillary_store_keeps_its_per_tenant_brakes()
    {
        var tenantMain = Substitute.For<IMessageStore>();
        tenantMain.Uri.Returns(new Uri("wolverinedb://tenanted"));
        tenantMain.Role.Returns(MessageStoreRole.Ancillary);
        var red = Substitute.For<IMessageStore>();
        var blue = Substitute.For<IMessageStore>();
        var source = Substitute.For<ITenantedMessageSource>();
        source.FindAsync("red").Returns(red);
        source.FindAsync("blue").Returns(blue);

        var tenanted = new MultiTenantedMessageStore(tenantMain, theRuntime, source);
        buildStores(new AncillaryMessageStore(typeof(ITenantedStore7158), tenanted));
        isDown(red);
        var inbox = aListenersInbox();

        Envelope forTenant(string tenant)
        {
            var envelope = envelopeFor(tenanted);
            envelope.TenantId = tenant;
            return envelope;
        }

        for (var i = 0; i < 5; i++)
        {
            await Should.ThrowAsync<TenantedInboxWriteException>(() => inbox.StoreIncomingAsync(forTenant("red")));
            await inbox.StoreIncomingAsync(forTenant("blue"));
        }

        attemptsOn(red).ShouldBe(1);
        attemptsOn(blue).ShouldBe(5);
    }
}

/// <summary>
/// GH-7158. The same, end to end through a listener: the messages over the waiting limit go back to the broker at once,
/// and now without trying the store that is down on the way
/// </summary>
public class ancillary_store_write_brake_in_a_listener_7158
{
    private readonly FakeTimeProvider theClock = new();
    private readonly IListener theListener = Substitute.For<IListener>();
    private readonly IHandlerPipeline thePipeline = Substitute.For<IHandlerPipeline>();
    private readonly MockWolverineRuntime theRuntime = new();
    private readonly IMessageStore theMain = Substitute.For<IMessageStore>();
    private readonly IMessageStore theAncillary = Substitute.For<IMessageStore>();

    [Fact]
    public async Task messages_over_the_waiting_limit_go_back_without_trying_the_store_that_is_down()
    {
        theRuntime.DurabilitySettings.Clock = theClock;
        theRuntime.DurabilitySettings.StoreOutageRedeliveryDelay = 1.Seconds();
        theRuntime.DurabilitySettings.StoreOutageWaitingLimit = 1;
        theRuntime.DurabilitySettings.TenantWriteBrakeCycle = 10.Seconds();

        theMain.Uri.Returns(new Uri("wolverinedb://main"));
        theMain.Role.Returns(MessageStoreRole.Main);
        theRuntime.Storage = theMain;
        theAncillary.Name.Returns("other");
        theAncillary.Uri.Returns(new Uri("wolverinedb://other"));
        theAncillary.Role.Returns(MessageStoreRole.Ancillary);

        var stores = new MessageStoreCollection(theRuntime, [theMain],
            [new AncillaryMessageStore(typeof(IOtherStore7158), theAncillary)]);
        theRuntime.StoresOverride = stores;

        var envelopes = Enumerable.Range(0, 5).Select(_ => ObjectMother.Envelope()).ToArray();
        stores.MapMessageTypeToAncillaryStore(envelopes[0].MessageType!, typeof(IOtherStore7158));
        theAncillary.Inbox.StoreIncomingAsync(Arg.Any<Envelope>()).Throws(new TimeoutException("the other database is down"));
        theAncillary.Inbox.StoreIncomingAsync(Arg.Any<IReadOnlyList<Envelope>>())
            .Throws(new TimeoutException("the other database is down"));

        var receiver = new DurableReceiver(new StubEndpoint("one", new StubTransport()) { MaxDegreeOfParallelism = 10 },
            theRuntime, thePipeline);

        foreach (var envelope in envelopes)
        {
            await receiver.ProcessReceivedMessagesAsync(DateTimeOffset.UtcNow, theListener, [envelope]);
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (theListener.ReceivedCalls().Count(x => x.GetMethodInfo().Name == nameof(IListener.DeferAsync)) < 4)
        {
            watch.Elapsed.ShouldBeLessThan(10.Seconds());
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        // One waits, the other four went back at once. Before GH-7158 each of them tried the store on its way, and the
        // first one more than once
        receiver.WaitingForStoreOutage.ShouldBe(1);
        receiver.InboxUnavailableSignaled.ShouldBeFalse();
        theAncillary.Inbox.ReceivedCalls().Count(x => x.GetMethodInfo().Name == nameof(IMessageInbox.StoreIncomingAsync))
            .ShouldBe(1);
    }
}
