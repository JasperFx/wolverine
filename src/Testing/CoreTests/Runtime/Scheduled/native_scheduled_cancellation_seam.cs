using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime;
using Wolverine.Runtime.Scheduled;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.Runtime.Scheduled;

/// <summary>
/// GH-3475. A transport that supports native cancellation binds the broker's handle and itself to the message once it
/// has scheduled it, and the bus cancels and reschedules through it. A fake canceller stands in for Azure Service Bus
/// </summary>
public class native_scheduled_cancellation_seam : IAsyncLifetime
{
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishMessage<PartnerNotice>().To("stub://partner3475");
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private NativeScheduledMessages theRegistry => ((WolverineRuntime)theHost.GetRuntime()).NativeScheduled;

    // What the transport does once the broker answers with its handle
    private static Task bindAsync(NativeScheduledMessages registry, IScheduledMessage scheduled, object handle,
        ISupportNativeScheduledCancellation canceller)
    {
        var envelope = new Envelope
        {
            Id = scheduled.EnvelopeIds.Single(),
            ScheduledTime = scheduled.ScheduledTime,
            Destination = new Uri("stub://partner3475"),
            MessageType = "partner-notice",
            ContentType = "application/json",
            Data = "{}"u8.ToArray()
        };

        return registry.BindAsync(envelope, handle, canceller, CancellationToken.None);
    }

    [Fact]
    public async Task cancels_through_the_bound_canceller()
    {
        var bus = theHost.MessageBus();
        var scheduled = await bus.ScheduleWithCancellationAsync(new PartnerNotice("1"), 1.Hours());

        var canceller = new FakeCanceller();
        await bindAsync(theRegistry, scheduled, 42L, canceller);

        var result = await scheduled.CancelAsync(TestContext.Current.CancellationToken);
        result.Cancelled.ShouldBe(1);
        canceller.Cancelled.ShouldBe([42L]);

        // Forgotten once cancelled, so asking again is too late
        (await scheduled.CancelAsync(TestContext.Current.CancellationToken)).TooLate.ShouldBe(1);
    }

    [Fact]
    public async Task a_broker_that_no_longer_has_it_is_too_late()
    {
        var bus = theHost.MessageBus();
        var scheduled = await bus.ScheduleWithCancellationAsync(new PartnerNotice("2"), 1.Hours());

        await bindAsync(theRegistry, scheduled, 7L, new FakeCanceller { Answer = false });

        var result = await scheduled.CancelAsync(TestContext.Current.CancellationToken);
        result.Cancelled.ShouldBe(0);
        result.TooLate.ShouldBe(1);
    }

    [Fact]
    public async Task not_yet_sent_to_the_broker_is_not_cancellable()
    {
        var bus = theHost.MessageBus();
        var scheduled = await bus.ScheduleWithCancellationAsync(new PartnerNotice("3"), 1.Hours());

        // Remembered when routed, but no handle bound yet, and the stub sender cannot cancel
        var result = await scheduled.CancelAsync(TestContext.Current.CancellationToken);
        result.NotCancellable.ShouldBe(1);

        (await scheduled.RescheduleAsync(DateTimeOffset.UtcNow.AddHours(2), TestContext.Current.CancellationToken))
            .NotCancellable.ShouldBe(1);
    }

    [Fact]
    public async Task reschedules_through_the_bound_canceller_under_the_new_handle()
    {
        var bus = theHost.MessageBus();
        var scheduled = await bus.ScheduleWithCancellationAsync(new PartnerNotice("4"), 1.Hours());

        var canceller = new FakeCanceller { NextHandle = 100L };
        await bindAsync(theRegistry, scheduled, 43L, canceller);

        var later = DateTimeOffset.UtcNow.AddHours(3);
        var result = await scheduled.RescheduleAsync(later, TestContext.Current.CancellationToken);
        result.Rescheduled.ShouldBe(1);
        result.NotCancellable.ShouldBe(0);

        // The transport was handed a copy of the envelope, already at the new time
        var (original, copy) = canceller.Rescheduled.Single();
        original.ShouldBe(43L);
        copy.Id.ShouldBe(scheduled.EnvelopeIds.Single());
        copy.ScheduledTime.ShouldBe(later.ToUniversalTime());
        copy.MessageType.ShouldBe("partner-notice");

        // Remembered at the new time under the new handle, so a later cancel uses that
        theRegistry.TryFind(scheduled.EnvelopeIds.Single(), out var moved).ShouldBeTrue();
        moved.NativeHandle.ShouldBe(100L);
        moved.ScheduledTime.ShouldBe(later.ToUniversalTime());

        (await scheduled.CancelAsync(TestContext.Current.CancellationToken)).Cancelled.ShouldBe(1);
        canceller.Cancelled.ShouldBe([100L]);
    }

    [Fact]
    public async Task a_reschedule_the_broker_says_is_too_late_is_too_late()
    {
        var bus = theHost.MessageBus();
        var scheduled = await bus.ScheduleWithCancellationAsync(new PartnerNotice("5"), 1.Hours());

        await bindAsync(theRegistry, scheduled, 44L, new FakeCanceller { RescheduleAnswer = NativeRescheduleStatus.TooLate });

        var result = await scheduled.RescheduleAsync(DateTimeOffset.UtcNow.AddHours(3),
            TestContext.Current.CancellationToken);
        result.Rescheduled.ShouldBe(0);
        result.TooLate.ShouldBe(1);
    }

    [Fact]
    public async Task a_canceller_that_cannot_reschedule_is_not_cancellable_for_a_reschedule()
    {
        var bus = theHost.MessageBus();
        var scheduled = await bus.ScheduleWithCancellationAsync(new PartnerNotice("6"), 1.Hours());

        await bindAsync(theRegistry, scheduled, 45L, new CancelOnlyCanceller());

        var result = await scheduled.RescheduleAsync(DateTimeOffset.UtcNow.AddHours(3),
            TestContext.Current.CancellationToken);
        result.NotCancellable.ShouldBe(1);
    }

    [Fact]
    public async Task a_handle_kept_in_the_message_store_by_another_node_is_found()
    {
        var store = new InMemoryNativeScheduledStore();
        var settings = new DurabilitySettings { TrackNativeScheduledMessages = true };

        // The node that scheduled it binds the handle, and the store keeps it
        var sendingNode = new NativeScheduledMessages(settings, NullLogger.Instance, () => store);
        var envelope = new Envelope
        {
            Id = Guid.NewGuid(), ScheduledTime = DateTimeOffset.UtcNow.AddHours(1),
            Destination = new Uri("stub://partner3475"), GroupId = "booking/1", TenantId = "red",
            MessageType = "partner-notice", Data = "{}"u8.ToArray()
        };
        await sendingNode.BindAsync(envelope, 46L, new FakeCanceller(), CancellationToken.None);

        var kept = store.Messages.Single();
        kept.NativeHandle.ShouldBe(46L);
        kept.TenantId.ShouldBe("red");
        kept.SerializedEnvelope.ShouldNotBeNull();

        // Another node never saw it, but finds it by group, and not by another tenant's query
        var otherNode = new NativeScheduledMessages(settings, NullLogger.Instance, () => store);
        var found = await otherNode.CandidatesAsync(theHost.GetRuntime(),
            new ScheduledMessageQuery { GroupId = "booking/1" }, DateTimeOffset.UtcNow, CancellationToken.None);
        found.Single().EnvelopeId.ShouldBe(envelope.Id);

        (await otherNode.CandidatesAsync(theHost.GetRuntime(),
            new ScheduledMessageQuery { GroupId = "booking/1", TenantId = "blue" }, DateTimeOffset.UtcNow,
            CancellationToken.None)).ShouldBeEmpty();

        // One already due is forgotten in the store, not offered
        (await otherNode.CandidatesAsync(theHost.GetRuntime(), new ScheduledMessageQuery { GroupId = "booking/1" },
            DateTimeOffset.UtcNow.AddHours(2), CancellationToken.None)).ShouldBeEmpty();
        store.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task without_the_opt_in_nothing_is_kept_in_the_store()
    {
        var store = new InMemoryNativeScheduledStore();
        var registry = new NativeScheduledMessages(new DurabilitySettings(), NullLogger.Instance,
            () => store);

        await registry.BindAsync(new Envelope
        {
            Id = Guid.NewGuid(), ScheduledTime = DateTimeOffset.UtcNow.AddHours(1),
            Destination = new Uri("stub://partner3475"), Data = "{}"u8.ToArray()
        }, 47L, new FakeCanceller(), CancellationToken.None);

        store.Messages.ShouldBeEmpty();
        registry.Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_store_that_fails_never_fails_the_send()
    {
        var registry = new NativeScheduledMessages(new DurabilitySettings { TrackNativeScheduledMessages = true },
            NullLogger.Instance, () => new InMemoryNativeScheduledStore { Fail = true });

        var envelope = new Envelope
        {
            Id = Guid.NewGuid(), ScheduledTime = DateTimeOffset.UtcNow.AddHours(1),
            Destination = new Uri("stub://partner3475"), Data = "{}"u8.ToArray()
        };

        // The broker already has it, so the handle is still remembered in this process
        await registry.BindAsync(envelope, 48L, new FakeCanceller(), CancellationToken.None);
        registry.TryFind(envelope.Id, out var message).ShouldBeTrue();
        message.NativeHandle.ShouldBe(48L);
    }

    public class FakeCanceller : ISupportNativeScheduledCancellation
    {
        public readonly List<long> Cancelled = new();
        public readonly List<(long Original, Envelope Copy)> Rescheduled = new();
        public bool Answer { get; set; } = true;
        public NativeRescheduleStatus RescheduleAnswer { get; set; } = NativeRescheduleStatus.Rescheduled;
        public long NextHandle { get; set; } = 1000L;

        public Task<bool> TryCancelScheduledAsync(NativeScheduledMessage message, CancellationToken token)
        {
            if (Answer) Cancelled.Add((long)message.NativeHandle!);
            return Task.FromResult(Answer);
        }

        public Task<NativeRescheduleResult> TryRescheduleScheduledAsync(NativeScheduledMessage message,
            Envelope envelope, DateTimeOffset newExecutionTime, CancellationToken token)
        {
            if (RescheduleAnswer != NativeRescheduleStatus.Rescheduled)
            {
                return Task.FromResult(new NativeRescheduleResult(RescheduleAnswer));
            }

            Rescheduled.Add(((long)message.NativeHandle!, envelope));
            return Task.FromResult(NativeRescheduleResult.Rescheduled(NextHandle));
        }
    }

    public class CancelOnlyCanceller : ISupportNativeScheduledCancellation
    {
        public Task<bool> TryCancelScheduledAsync(NativeScheduledMessage message, CancellationToken token)
        {
            return Task.FromResult(true);
        }
    }

    public class InMemoryNativeScheduledStore : INativeScheduledMessageStore
    {
        public readonly List<NativeScheduledMessage> Messages = new();
        public bool Fail { get; set; }
        public bool Enabled => true;

        public Task StoreNativeScheduledAsync(NativeScheduledMessage message, CancellationToken token)
        {
            if (Fail) throw new InvalidOperationException("The database is down");

            Messages.RemoveAll(x => x.EnvelopeId == message.EnvelopeId);
            Messages.Add(message);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<NativeScheduledMessage>> FindNativeScheduledAsync(ScheduledMessageQuery query,
            CancellationToken token)
        {
            // What a database gives back: no bound sender
            return Task.FromResult<IReadOnlyList<NativeScheduledMessage>>(Messages
                .Where(x => query.GroupId == null || x.GroupId == query.GroupId)
                .Select(x => new NativeScheduledMessage(x.EnvelopeId, x.Destination, x.ScheduledTime)
                {
                    TenantId = x.TenantId, GroupId = x.GroupId, MessageType = x.MessageType, SagaId = x.SagaId,
                    NativeHandle = x.NativeHandle?.ToString(), SerializedEnvelope = x.SerializedEnvelope
                }).ToList());
        }

        public Task DeleteNativeScheduledAsync(Guid[] envelopeIds, CancellationToken token)
        {
            Messages.RemoveAll(x => envelopeIds.Contains(x.EnvelopeId));
            return Task.CompletedTask;
        }

        public Task DeleteDueNativeScheduledAsync(DateTimeOffset now, CancellationToken token)
        {
            Messages.RemoveAll(x => x.ScheduledTime <= now);
            return Task.CompletedTask;
        }
    }
}
