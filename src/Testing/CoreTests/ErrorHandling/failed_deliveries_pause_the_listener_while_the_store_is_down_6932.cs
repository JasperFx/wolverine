using System.Collections.Concurrent;
using Bobcat;
using JasperFx.Core;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;
using Xunit;

namespace CoreTests.ErrorHandling;

/// <summary>
/// GH-6932. An inline or native-ack listener settles a failed delivery only once its error policy has stored it, as a
/// scheduled retry or a dead letter. When that write fails and the store does not answer a probe either, the store is
/// down: the delivery goes back to the broker and the listener pauses until a probe finds the store back, instead of
/// receiving more messages whose failures cannot be stored. A store of several databases keeps the bounded
/// retry-then-defer path, because one tenant database being down must not stop the listener for every tenant.
/// </summary>
public class failed_deliveries_pause_the_listener_while_the_store_is_down_6932 : IAsyncLifetime
{
    private const string ListenerName = "gh6932-pause";

    private readonly IMessageStore theStore = Substitute.For<IMessageStore>();
    private readonly IMessageInbox theInbox = Substitute.For<IMessageInbox>();
    private readonly RecordingListener theListener = new(new Uri($"stub://{ListenerName}"));
    private IHost _host = null!;
    private WolverineRuntime theRuntime = null!;
    private HandlerPipeline thePipeline = null!;
    private ListeningAgent theAgent = null!;

    private volatile bool _storeIsDown;
    private volatile bool _probeAnswers;
    private int _writes;
    private int _probes;

    public async ValueTask InitializeAsync()
    {
        theStore.Inbox.Returns(theInbox);

        Task write() => _storeIsDown
            ? Task.FromException(new InvalidOperationException("The database is down"))
            : Task.CompletedTask;

        theInbox.RescheduleExistingEnvelopeForRetryAsync(Arg.Any<Envelope>()).Returns(call =>
        {
            Interlocked.Increment(ref _writes);
            call.Arg<Envelope>().Status = EnvelopeStatus.Scheduled;
            return write();
        });
        theInbox.MoveToDeadLetterStorageAsync(Arg.Any<Envelope>(), Arg.Any<Exception?>()).Returns(_ =>
        {
            Interlocked.Increment(ref _writes);
            return write();
        });

        // The probe: the same genuine round trip as the inbox health probe
        theInbox.ReleaseIncomingAsync(0, Arg.Any<Uri>()).Returns(_ =>
        {
            Interlocked.Increment(ref _probes);
            return _storeIsDown && !_probeAnswers
                ? Task.FromException(new InvalidOperationException("The database is down"))
                : Task.CompletedTask;
        });

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(StoreOutageHandler))
                    .IncludeType(typeof(UncaughtDeadLetterHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.SettlementWritePauses = [10.Milliseconds(), 10.Milliseconds(), 10.Milliseconds()];
                opts.Durability.StoreRecoveryProbeFirstDelay = 50.Milliseconds();
                opts.Durability.StoreRecoveryProbeMaxDelay = 100.Milliseconds();

                opts.OnException<StoredRetryFailure>().ScheduleRetry(1.Minutes());
                opts.OnException<CustomRetryFailure>().CustomActionIndefinitely(
                    async (_, lifecycle, _) => await lifecycle.ReScheduleAsync(DateTimeOffset.UtcNow.AddMinutes(1)),
                    "Reschedule a minute from now");
                opts.OnException<DeadLetterFailure>().MoveToErrorQueue();

                // Neither catches DeadLetterMoveFailedException, as ApplyItemContinuation's fallback does not
                opts.OnException<UncaughtDeadLetterFailure>().CustomActionIndefinitely(
                    async (_, lifecycle, e) => await lifecycle.MoveToDeadLetterQueueAsync(e),
                    "Dead letter without catching a failed move");
                opts.OnException<SwallowedDeadLetterFailure>().CustomActionIndefinitely(
                    async (_, lifecycle, e) =>
                    {
                        try
                        {
                            await lifecycle.MoveToDeadLetterQueueAsync(e);
                        }
                        catch (Exception)
                        {
                            // A custom action that does not know a failed move left the delivery with the broker
                        }

                        await lifecycle.CompleteAsync();
                    },
                    "Dead letter, then complete whatever happened");

                // A real inline listener for the pause to stop and start again
                opts.ListenForMessagesFrom($"stub://{ListenerName}").ProcessInline();
            }).StartAsync(TestContext.Current.CancellationToken);

        theRuntime = _host.GetRuntime();
        thePipeline = new HandlerPipeline(theRuntime, theRuntime);
        theListener.Pipeline = thePipeline;
        theAgent = (ListeningAgent)theRuntime.Endpoints.FindListeningAgent(theListener.Address)!;
        theAgent.Status.ShouldBe(ListeningStatus.Accepting);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task handle(object message, IMessageStore? store = null)
    {
        var envelope = new Envelope(message)
        {
            MessageType = message.GetType().ToMessageTypeName(),
            Destination = theListener.Address,
            Store = store ?? theStore
        };

        // The listener that delivered it is the channel it settles against, as an inline or native-ack receiver does
        envelope.MarkReceived(theListener, DateTimeOffset.UtcNow, theRuntime.DurabilitySettings);

        return thePipeline.InvokeAsync(envelope, theListener).WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);
    }

    private async Task theListenerResumesAsync()
    {
        var deadline = DateTime.UtcNow.Add(10.Seconds());
        while (theAgent.Status != ListeningStatus.Accepting)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"The listener is still {theAgent.Status}");
            await Task.Delay(20.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(typeof(FailsIntoStoredRetry))]
    [InlineData(typeof(FailsIntoCustomRetry))]
    [InlineData(typeof(FailsIntoDeadLetter))]
    public async Task a_store_that_is_down_hands_the_delivery_back_and_pauses_the_listener_until_it_is_back(Type messageType)
    {
        _storeIsDown = true;

        await handle(Activator.CreateInstance(messageType)!);

        // No retry loop holding the handler: one write, one probe, and the delivery goes back
        _writes.ShouldBe(1);
        theListener.Settlements.ShouldHaveSingleItem().ShouldBe("defer");
        theListener.Deferred!.ScheduledTime.ShouldBeNull();
        theListener.Deferred.Status.ShouldBe(EnvelopeStatus.Incoming);

        theAgent.Status.ShouldBe(ListeningStatus.Paused);
        theAgent.IsPausedForStoreOutage.ShouldBeTrue();

        // Still down after a few probes, still paused
        (await SpecAssert.ContinuallyAsync("theAgent.Status", () => theAgent.Status, ListeningStatus.Paused, 300.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("theAgent.Status stays Paused for 300.Milliseconds()");

        _storeIsDown = false;
        await theListenerResumesAsync();

        theAgent.IsPausedForStoreOutage.ShouldBeFalse();
    }

    [Fact]
    public async Task the_pause_and_the_resume_are_reported_to_the_observer()
    {
        var observer = Substitute.For<IWolverineObserver>();
        theRuntime.Observer = observer;
        _storeIsDown = true;

        await handle(new FailsIntoStoredRetry());

        // Like an error policy's pause, with the store's failure as its cause; it lasts until the store answers
        await observer.Received(1).ListenerPaused(theAgent.Endpoint, Timeout.InfiniteTimeSpan,
            Arg.Is<Exception?>(e => e != null));
        await observer.DidNotReceive().ListenerResumed(Arg.Any<Endpoint>());

        _storeIsDown = false;
        await theListenerResumesAsync();

        await observer.Received(1).ListenerResumed(theAgent.Endpoint);
    }

    [Fact]
    public async Task more_failures_while_the_listener_is_paused_go_back_without_probing_again()
    {
        _storeIsDown = true;

        await handle(new FailsIntoStoredRetry());
        theAgent.IsPausedForStoreOutage.ShouldBeTrue();

        // Messages that were already in flight when it paused: each tries its write once, and goes straight back
        await handle(new FailsIntoDeadLetter());
        await handle(new FailsIntoCustomRetry());

        theListener.Settlements.ToArray().ShouldBe(["defer", "defer", "defer"]);
        _writes.ShouldBe(3);
        theAgent.Status.ShouldBe(ListeningStatus.Paused);

        _storeIsDown = false;
        await theListenerResumesAsync();
    }

    [Fact]
    public async Task a_write_that_fails_while_the_store_answers_is_retried_then_deferred_without_a_pause()
    {
        // Something about this write, not the store: retried while the delivery stays unacked, then handed back
        _storeIsDown = true;
        _probeAnswers = true;

        await handle(new FailsIntoStoredRetry());

        _writes.ShouldBe(4);
        theListener.Settlements.ShouldHaveSingleItem().ShouldBe("defer");
        theAgent.Status.ShouldBe(ListeningStatus.Accepting);
        theAgent.IsPausedForStoreOutage.ShouldBeFalse();
    }

    [Theory]
    [InlineData(typeof(FailsIntoStoredRetry))]
    [InlineData(typeof(FailsIntoDeadLetter))]
    public async Task a_store_of_several_databases_keeps_the_listener_running_and_retries_then_defers(Type messageType)
    {
        // The default tenant's writes go to the main database, which is down. A tenant database is still up, and
        // its tenants must not lose their listener over the main database's outage
        var tenantStore = Substitute.For<IMessageStore>();
        var source = Substitute.For<ITenantedMessageSource>();
        source.AllActive().Returns([theStore, tenantStore]);
        var multiTenanted = new MultiTenantedMessageStore(theStore, theRuntime, source);

        _storeIsDown = true;

        await handle(Activator.CreateInstance(messageType)!, multiTenanted);

        _writes.ShouldBe(4);
        theListener.Settlements.ShouldHaveSingleItem().ShouldBe("defer");
        theAgent.Status.ShouldBe(ListeningStatus.Accepting);
        theAgent.IsPausedForStoreOutage.ShouldBeFalse();
    }

    [Fact]
    public void the_single_database_rule()
    {
        MessageStoreOutage.IsSingleDatabase(theStore).ShouldBeTrue();

        var source = Substitute.For<ITenantedMessageSource>();
        source.AllActive().Returns([theStore]);
        MessageStoreOutage.IsSingleDatabase(new MultiTenantedMessageStore(theStore, theRuntime, source)).ShouldBeTrue();

        var several = Substitute.For<ITenantedMessageSource>();
        several.AllActive().Returns([Substitute.For<IMessageStore>()]);
        MessageStoreOutage.IsSingleDatabase(new MultiTenantedMessageStore(theStore, theRuntime, several)).ShouldBeFalse();
    }

    // The reviewer's gap: a dead-letter move that failed had already deferred the delivery when it threw. A caller
    // that did not catch DeadLetterMoveFailedException fell through to the pipeline's last resort, which completed it
    // as well, and "defer then complete" deletes the message on a transport without an acked guard (SQS)
    [Theory]
    [InlineData(typeof(FailsIntoUncaughtDeadLetter))]
    [InlineData(typeof(FailsIntoSwallowedDeadLetter))]
    public async Task a_delivery_handed_back_by_a_failed_dead_letter_move_is_never_completed(Type messageType)
    {
        _storeIsDown = true;
        _probeAnswers = true;

        await handle(Activator.CreateInstance(messageType)!);

        theListener.Settlements.ShouldHaveSingleItem().ShouldBe("defer");
        theListener.Lost.ShouldBeFalse();
    }

    [Theory]
    [InlineData(typeof(FailsIntoUncaughtDeadLetter))]
    [InlineData(typeof(FailsIntoSwallowedDeadLetter))]
    public async Task the_same_holds_when_the_store_is_down_and_the_listener_pauses(Type messageType)
    {
        _storeIsDown = true;

        await handle(Activator.CreateInstance(messageType)!);

        theListener.Settlements.ShouldHaveSingleItem().ShouldBe("defer");
        theListener.Lost.ShouldBeFalse();
        theAgent.Status.ShouldBe(ListeningStatus.Paused);

        _storeIsDown = false;
        await theListenerResumesAsync();
    }

    // GH-6933 released the inbox row of a recovered envelope handed back by a paused listener, and logged a release the
    // store refused. A store outage pause hands them back exactly when the store refuses, so the listener keeps them
    // and releases them all at once when its probe finds the store back
    [Fact]
    public async Task recovered_envelopes_the_store_could_not_release_are_released_in_one_batch_once_it_is_back()
    {
        theInbox.IncrementIncomingEnvelopeAttemptsAsync(Arg.Any<Envelope>()).Returns(_ => _storeIsDown
            ? Task.FromException(new InvalidOperationException("The database is down"))
            : Task.CompletedTask);

        var releases = new ConcurrentQueue<(int Owner, Envelope[] Envelopes)>();
        theStore.ReleaseClaimedIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>()).Returns(call =>
        {
            if (_storeIsDown) return Task.FromException(new InvalidOperationException("The database is down"));
            releases.Enqueue((call.Arg<int>(), call.Arg<IReadOnlyList<Envelope>>().ToArray()));
            return Task.CompletedTask;
        });

        _storeIsDown = true;

        var callback = new RetryOnInlineChannelCallback(theAgent.Listener!, theRuntime);
        var recovered = Enumerable.Range(0, 5)
            .Select(_ => new Envelope(new FailsIntoStoredRetry()) { Store = theStore, Destination = theListener.Address })
            .ToArray();

        foreach (var envelope in recovered) await callback.DeferAsync(envelope);

        theAgent.UnreleasedCount.ShouldBe(5);
        releases.ShouldBeEmpty();

        // Still down after a few probes
        (await SpecAssert.ContinuallyAsync("theAgent.UnreleasedCount", () => theAgent.UnreleasedCount, 5, 300.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("theAgent.UnreleasedCount stays 5 for 300.Milliseconds()");

        _storeIsDown = false;

        var deadline = DateTime.UtcNow.Add(10.Seconds());
        while (theAgent.UnreleasedCount > 0)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The rows were never released");
            await Task.Delay(20.Milliseconds(), TestContext.Current.CancellationToken);
        }

        // One batch, to any node, with each envelope's attempts persisted first. GH-7151: only what this node still owns
        var release = releases.ShouldHaveSingleItem();
        release.Owner.ShouldBe(theRuntime.DurabilitySettings.AssignedNodeNumber);
        await theStore.DidNotReceive().ReassignIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>());
        release.Envelopes.ShouldBe(recovered, ignoreOrder: true);
        foreach (var envelope in recovered)
        {
            await theInbox.Received(2).IncrementIncomingEnvelopeAttemptsAsync(envelope);
        }
    }

    [Fact]
    public async Task a_recovered_envelope_is_marked_handled_in_the_store_that_holds_its_row()
    {
        var callback = new RetryOnInlineChannelCallback(theAgent.Listener!, theRuntime);
        var envelope = new Envelope(new FailsIntoStoredRetry()) { Store = theStore, Destination = theListener.Address };

        await callback.CompleteAsync(envelope);

        await theInbox.Received(1).MarkIncomingEnvelopeAsHandledAsync(envelope);
    }

    [Fact]
    public async Task a_dead_letter_settled_by_the_move_is_completed_once()
    {
        // MoveToErrorQueue completes after the move, and the move had already completed against the listener
        await handle(new FailsIntoDeadLetter());

        theListener.Settlements.ShouldHaveSingleItem().ShouldBe("complete");
    }

    /// <summary>
    /// A listener whose complete after a defer loses the message, as SQS's delete does: nothing guards it
    /// </summary>
    private class RecordingListener : IListener
    {
        public RecordingListener(Uri address)
        {
            Address = address;
        }

        public ConcurrentQueue<string> Settlements { get; } = new();
        public Envelope? Deferred { get; private set; }
        public bool Lost { get; private set; }

        public Uri Address { get; }
        public bool RequiresAckAfterPersistedRetry => true;
        public IHandlerPipeline? Pipeline { get; set; }

        public ValueTask CompleteAsync(Envelope envelope)
        {
            if (Settlements.Contains("defer")) Lost = true;
            Settlements.Enqueue("complete");
            return ValueTask.CompletedTask;
        }

        public ValueTask DeferAsync(Envelope envelope)
        {
            Deferred = envelope;
            Settlements.Enqueue("defer");
            return ValueTask.CompletedTask;
        }

        public ValueTask StopAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

public record FailsIntoUncaughtDeadLetter;

public record FailsIntoSwallowedDeadLetter;

public class UncaughtDeadLetterFailure : Exception;

public class SwallowedDeadLetterFailure : Exception;

public static class UncaughtDeadLetterHandler
{
    public static void Handle(FailsIntoUncaughtDeadLetter message) => throw new UncaughtDeadLetterFailure();

    public static void Handle(FailsIntoSwallowedDeadLetter message) => throw new SwallowedDeadLetterFailure();
}
