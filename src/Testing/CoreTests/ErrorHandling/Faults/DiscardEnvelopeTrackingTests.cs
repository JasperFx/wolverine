using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Logging;
using Wolverine.Runtime;
using Xunit;

namespace CoreTests.ErrorHandling.Faults;

public class DiscardEnvelopeTrackingTests
{
    private static (IEnvelopeLifecycle lifecycle, Envelope envelope, IWolverineRuntime runtime,
        IMessageTracker tracker, ILogger logger)
        CreateRuntime()
    {
        var lifecycle = Substitute.For<IEnvelopeLifecycle>();
        var envelope = new Envelope { Id = Guid.NewGuid(), Source = "tests" };
        lifecycle.Envelope.Returns(envelope);

        var tracker = Substitute.For<IMessageTracker>();
        var logger = Substitute.For<ILogger>();

        // Plain IWolverineRuntime substitute is not IWolverineRuntimeInternal, so
        // PublishFaultIfEnabledAsync becomes a no-op (returns ValueTask.CompletedTask).
        // That is intentional: this test is only about the tracking-on-throw contract.
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.MessageTracking.Returns(tracker);
        runtime.Logger.Returns(logger);

        return (lifecycle, envelope, runtime, tracker, logger);
    }

    [Fact]
    public async Task tracking_event_fires_when_complete_async_throws()
    {
        var (lifecycle, envelope, runtime, tracker, logger) = CreateRuntime();
        lifecycle
            .When(x => x.CompleteAsync())
            .Do(_ => throw new InvalidOperationException("transient broker commit failure"));

        var original = new Exception("original");
        var continuation = new DiscardEnvelope(original);

        // Should not propagate.
        await continuation.ExecuteAsync(lifecycle, runtime, DateTimeOffset.UtcNow, activity: null);

        shouldHaveReportedTheDiscardOnce(tracker, envelope, original);
        logger.Received().Log(
            LogLevel.Error,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<InvalidOperationException>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task tracking_event_fires_exactly_once_on_success()
    {
        var (lifecycle, envelope, runtime, tracker, _) = CreateRuntime();
        runtime.Logger.Returns(NullLogger.Instance);

        var original = new Exception();
        var continuation = new DiscardEnvelope(original);

        await continuation.ExecuteAsync(lifecycle, runtime, DateTimeOffset.UtcNow, activity: null);

        shouldHaveReportedTheDiscardOnce(tracker, envelope, original);
    }

    // GH-6557 moved the error policy's discard to the DiscardedEnvelope(envelope, exception) overload, so a tracked
    // session's Discarded record carries the exception the message failed with. A substitute records the overload it
    // was called through and never runs the default interface method that forwards to DiscardedEnvelope(envelope), so
    // the discard is reported exactly once, through the two-argument overload, with the policy's exception (GH-6592).
    private static void shouldHaveReportedTheDiscardOnce(IMessageTracker tracker, Envelope envelope, Exception exception)
    {
        tracker.Received(1).DiscardedEnvelope(envelope, exception);
        tracker.DidNotReceive().DiscardedEnvelope(Arg.Any<Envelope>());
    }
}
