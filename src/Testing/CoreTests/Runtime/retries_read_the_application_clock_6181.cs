using Bobcat;
using JasperFx.Core;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Runtime.Scheduled;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Runtime;

/// <summary>
/// GH-6181. Since GH-6174 a time the application schedules is computed from its own TimeProvider, so every decision
/// whether a scheduled message is due, and every time Wolverine stamps for a retry it schedules itself, reads that
/// same clock. These are the in-process halves; the message store pollers are covered in PostgresqlTests and
/// SqlServerTests.
/// </summary>
public class retries_read_the_application_clock_6181
{
    // A date in the real past, as a test's frozen clock often is
    private static readonly DateTimeOffset Start = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task the_in_memory_scheduler_waits_as_long_as_the_application_clock_says_is_left()
    {
        var clock = new FakeTimeProvider(Start);
        var queue = Substitute.For<ILocalQueue>();
        using var scheduler = new InMemoryScheduledJobProcessor(queue) { Clock = clock };

        // An hour from now on the application's clock, which is long gone on the real clock
        var envelope = ObjectMother.Envelope();
        scheduler.Enqueue(Start.AddHours(1), envelope);

        // Nothing was handed to the queue yet
        (await SpecAssert.ContinuallyAsync(() => !queue.ReceivedCalls().Any(), 250.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("queue.ReceivedCalls() stays empty for 250.Milliseconds()");
        scheduler.Count().ShouldBe(1);
    }

    [Fact]
    public void an_envelope_received_with_a_time_in_the_application_clocks_future_is_scheduled()
    {
        var clock = new FakeTimeProvider(Start);
        var settings = new DurabilitySettings { Clock = clock };

        var envelope = ObjectMother.Envelope();
        envelope.ScheduledTime = Start.AddDays(1);

        var listener = Substitute.For<IListener>();
        listener.Address.Returns(TransportConstants.LocalUri);

        // The real clock stamps ReceivedAt, but it does not decide whether the envelope is due
        var receivedAt = DateTimeOffset.UtcNow;
        envelope.MarkReceived(listener, receivedAt, settings);

        envelope.Status.ShouldBe(EnvelopeStatus.Scheduled);
        envelope.OwnerId.ShouldBe(TransportConstants.AnyNode);
        envelope.ReceivedAt.ShouldBe(receivedAt);
    }

    [Fact]
    public void an_envelope_received_with_a_time_the_application_clock_has_passed_is_incoming()
    {
        var clock = new FakeTimeProvider(Start);
        var settings = new DurabilitySettings { Clock = clock };

        var envelope = ObjectMother.Envelope();
        envelope.ScheduledTime = Start.AddMinutes(-1);

        var listener = Substitute.For<IListener>();
        listener.Address.Returns(TransportConstants.LocalUri);

        envelope.MarkReceived(listener, DateTimeOffset.UtcNow, settings);

        envelope.Status.ShouldBe(EnvelopeStatus.Incoming);
        envelope.OwnerId.ShouldBe(settings.AssignedNodeNumber);
    }
}
