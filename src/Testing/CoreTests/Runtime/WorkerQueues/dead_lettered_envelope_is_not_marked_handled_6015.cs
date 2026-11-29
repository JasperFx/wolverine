using JasperFx.Core;
using NSubstitute;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Runtime;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Runtime.WorkerQueues;

/// <summary>
/// GH-6015. Moving an envelope to dead letter storage deletes its inbox row, and MoveToErrorQueue then completes the
/// envelope. That completion marked the row handled by id and received_at, through the coalescer or its retry block, so
/// on a loaded database it could land seconds later -- after the dead letter was replayed into a new inbox row with the
/// same id and received_at -- and mark the replay handled before it ever ran. Nothing is left in the inbox to complete
/// once the dead letter is written, so the completion must not touch the inbox at all
/// </summary>
public class dead_lettered_envelope_is_not_marked_handled_6015 : IAsyncLifetime
{
    private readonly Envelope theEnvelope = ObjectMother.Envelope();
    private readonly MockWolverineRuntime theRuntime = new();
    private DurableReceiver theReceiver = null!;

    public ValueTask InitializeAsync()
    {
        theReceiver = new DurableReceiver(new StubEndpoint("one", new StubTransport()), theRuntime,
            Substitute.For<IHandlerPipeline>());

        theEnvelope.Status = EnvelopeStatus.Incoming;
        theEnvelope.OwnerId = theRuntime.DurabilitySettings.AssignedNodeNumber;
        theEnvelope.WasPersistedInInbox = true;

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        theReceiver.SafeDispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task completing_after_the_dead_letter_move_leaves_the_inbox_alone()
    {
        await theReceiver.MoveToErrorsAsync(theEnvelope, new DivideByZeroException());
        await theRuntime.Storage.Inbox.Received(1)
            .MoveToDeadLetterStorageAsync(theEnvelope, Arg.Any<Exception?>());

        await theReceiver.CompleteAsync(theEnvelope);
        await theReceiver.DrainAsync();

        await theRuntime.Storage.Inbox.DidNotReceive().MarkIncomingEnvelopeAsHandledAsync(Arg.Any<Envelope>());
        await theRuntime.Storage.Inbox.DidNotReceive()
            .MarkIncomingEnvelopeAsHandledAsync(Arg.Any<IReadOnlyList<Envelope>>());
    }
}
