using Microsoft.Extensions.Hosting;
using Wolverine.ComplianceTests;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Tracking;

public class TrackedSessionTester : IDisposable
{
    private readonly IHost _host;
    private readonly Envelope theEnvelope = ObjectMother.Envelope();
    private readonly TrackedSession theSession;

    public TrackedSessionTester()
    {
        _host = WolverineHost.Basic();

        theSession = new TrackedSession(_host);
    }

    public void Dispose()
    {
        _host?.Dispose();
    }

    [Fact]
    public async Task throw_if_any_exceptions_and_completed_sad_path_with_exceptions()
    {
        var guid = Guid.NewGuid();
        theSession.Record(MessageEventType.ExecutionStarted, theEnvelope, "", guid);
        theSession.Record(MessageEventType.MessageFailed, theEnvelope, "", guid, new DivideByZeroException());

        await Should.ThrowAsync<AggregateException>(async () =>
        {
            await theSession.TrackAsync();
        });
    }

    [Fact]
    public async Task the_exception_of_one_execution_attempt_is_not_an_exception_the_session_detected()
    {
        // GH-7033. An ExecutionFinished record carries the exception of a failed attempt, which a retry may still
        // recover from, or the caller of an invoke may have handled
        var guid = Guid.NewGuid();
        theSession.Record(MessageEventType.ExecutionStarted, theEnvelope, "", guid);
        theSession.Record(MessageEventType.ExecutionFinished, theEnvelope, "", guid, new DivideByZeroException());
        theSession.Record(MessageEventType.MessageSucceeded, theEnvelope, "", guid);

        await theSession.TrackAsync();

        theSession.AllExceptions().ShouldBeEmpty();
    }
}