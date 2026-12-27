using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;
using Xunit;

namespace CoreTests.ErrorHandling;

/// <summary>
/// GH-6932. An inline or native-ack listener settles a failed delivery only once the error policy has stored it, as a
/// scheduled retry or a dead letter. When the store was away that write threw out of the policy and the pipeline acked
/// the delivery as a message that could never be handled, so it was in neither the broker nor the store.
/// </summary>
public class failed_deliveries_wait_for_the_message_store_6932 : IAsyncLifetime
{
    private readonly IMessageStore theStore = Substitute.For<IMessageStore>();
    private readonly IMessageInbox theInbox = Substitute.For<IMessageInbox>();
    private readonly SettlingListener theListener = new();
    private IHost _host = null!;
    private WolverineRuntime theRuntime = null!;
    private HandlerPipeline thePipeline = null!;
    private int _writes;

    public async ValueTask InitializeAsync()
    {
        theStore.Inbox.Returns(theInbox);

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(StoreOutageHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.SettlementWritePauses = [10.Milliseconds(), 10.Milliseconds(), 10.Milliseconds()];

                opts.OnException<StoredRetryFailure>().ScheduleRetry(1.Minutes());
                opts.OnException<CustomRetryFailure>().CustomActionIndefinitely(
                    async (_, lifecycle, _) => await lifecycle.ReScheduleAsync(DateTimeOffset.UtcNow.AddMinutes(1)),
                    "Reschedule a minute from now");
                opts.OnException<DeadLetterFailure>().MoveToErrorQueue();
                opts.OnException<BrokenActionFailure>().CustomActionIndefinitely(
                    (_, _, _) => throw new InvalidOperationException("A bug in the action"), "Throw");
            }).StartAsync(TestContext.Current.CancellationToken);

        theRuntime = _host.GetRuntime();
        thePipeline = new HandlerPipeline(theRuntime, theRuntime);
        theListener.Pipeline = thePipeline;
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private void theStoreRefuses(int writes)
    {
        Task write() => Interlocked.Increment(ref _writes) <= writes
            ? Task.FromException(new InvalidOperationException("The database is down"))
            : Task.CompletedTask;

        theInbox.RescheduleExistingEnvelopeForRetryAsync(Arg.Any<Envelope>()).Returns(call =>
        {
            // As the relational stores do, before they reach the database
            call.Arg<Envelope>().Status = EnvelopeStatus.Scheduled;
            return write();
        });
        theInbox.MoveToDeadLetterStorageAsync(Arg.Any<Envelope>(), Arg.Any<Exception?>()).Returns(_ => write());
    }

    private Task handle(object message)
    {
        var envelope = new Envelope(message)
        {
            MessageType = message.GetType().ToMessageTypeName(),
            Destination = theListener.Address,
            Store = theStore
        };
        envelope.MarkReceived(theListener, DateTimeOffset.UtcNow, theRuntime.DurabilitySettings);

        return thePipeline.InvokeAsync(envelope, theListener).WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(typeof(FailsIntoStoredRetry))]
    [InlineData(typeof(FailsIntoCustomRetry))]
    [InlineData(typeof(FailsIntoDeadLetter))]
    public async Task a_store_that_comes_back_takes_the_write_before_the_delivery_is_acked(Type messageType)
    {
        theStoreRefuses(2);
        theListener.OnComplete = () => _writes.ShouldBe(3);

        await handle(Activator.CreateInstance(messageType)!);

        _writes.ShouldBe(3);
        theListener.Settlements.ShouldHaveSingleItem().ShouldBe("complete");
    }

    [Theory]
    [InlineData(typeof(FailsIntoStoredRetry))]
    [InlineData(typeof(FailsIntoCustomRetry))]
    [InlineData(typeof(FailsIntoDeadLetter))]
    public async Task a_store_that_stays_away_hands_the_delivery_back_instead_of_acking_it(Type messageType)
    {
        theStoreRefuses(int.MaxValue);

        await handle(Activator.CreateInstance(messageType)!);

        _writes.ShouldBe(4);
        theListener.Settlements.ShouldHaveSingleItem().ShouldBe("defer");

        // Handed back as it was delivered, not as the scheduled message it did not become
        theListener.Deferred!.ScheduledTime.ShouldBeNull();
        theListener.Deferred.Status.ShouldBe(EnvelopeStatus.Incoming);
    }

    [Theory]
    [InlineData(typeof(FailsIntoStoredRetry))]
    [InlineData(typeof(FailsIntoCustomRetry))]
    [InlineData(typeof(FailsIntoDeadLetter))]
    public async Task a_stopping_listener_does_not_wait_for_the_store(Type messageType)
    {
        theRuntime.DurabilitySettings.SettlementWritePauses = [10.Minutes()];
        theStoreRefuses(int.MaxValue);

        var handling = handle(Activator.CreateInstance(messageType)!);
        await thePipeline.SignalStoppingAsync();
        await handling;

        theListener.Settlements.ShouldHaveSingleItem().ShouldBe("defer");
    }

    // The last resort is still there for a message whose error policy fails for a reason of its own
    [Fact]
    public async Task an_error_action_that_throws_still_acks_the_message_out_of_the_way()
    {
        await handle(new FailsIntoBrokenAction());

        theListener.Settlements.ShouldHaveSingleItem().ShouldBe("complete");
    }

    private class SettlingListener : IListener
    {
        public ConcurrentQueue<string> Settlements { get; } = new();
        public Action OnComplete { get; set; } = () => { };
        public Envelope? Deferred { get; private set; }

        public Uri Address { get; } = new("stub://gh6932");
        public bool RequiresAckAfterPersistedRetry => true;
        public IHandlerPipeline? Pipeline { get; set; }

        public ValueTask CompleteAsync(Envelope envelope)
        {
            OnComplete();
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

public record FailsIntoStoredRetry;

public record FailsIntoCustomRetry;

public record FailsIntoDeadLetter;

public record FailsIntoBrokenAction;

public class StoredRetryFailure : Exception;

public class CustomRetryFailure : Exception;

public class DeadLetterFailure : Exception;

public class BrokenActionFailure : Exception;

public static class StoreOutageHandler
{
    public static void Handle(FailsIntoStoredRetry message) => throw new StoredRetryFailure();

    public static void Handle(FailsIntoCustomRetry message) => throw new CustomRetryFailure();

    public static void Handle(FailsIntoDeadLetter message) => throw new DeadLetterFailure();

    public static void Handle(FailsIntoBrokenAction message) => throw new BrokenActionFailure();
}
