using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Xunit;

namespace CoreTests.Persistence.Durability;

// GH-7126. A slot that catches up after a move counts as caught up only after an inbox recovery pass that found nothing.
// After a pass that recovered what the old owner handed back, the next pass was a whole polling interval away. While the
// slot catches up it now follows soon. The pass is the same, so what counts as caught up is the same
public class catching_up_slot_recovers_again_soon_7126
{
    private readonly TaskCompletionSource _reported = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _passes;

    private ListenerInboxRecoveryLoop startLoop(Func<bool>? catchingUp)
    {
        var store = Substitute.For<IMessageStore>();
        store.Uri.Returns(new Uri("wolverinedb://recovery7126"));

        // The first pass finds what the old owner handed back, every later one finds nothing
        store.LoadPageOfGloballyOwnedIncomingAsync(Arg.Any<Uri>(), Arg.Any<int>()).Returns(_ =>
            Interlocked.Increment(ref _passes) == 1
                ? Task.FromResult<IReadOnlyList<Envelope>>([new Envelope(new object()) { Id = Guid.NewGuid() }])
                : Task.FromResult<IReadOnlyList<Envelope>>([]));
        store.TryClaimIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>())
            .Returns(x => Task.FromResult(x.ArgAt<IReadOnlyList<Envelope>>(1)));

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.DurabilitySettings.Returns(new DurabilitySettings { ScheduledJobPollingTime = 1.Hours() });
        var stores = new MessageStoreCollection(runtime, [store], []);
        runtime.Stores.Returns(stores);

        var circuit = Substitute.For<IListenerCircuit>();
        circuit.Status.Returns(ListeningStatus.Accepting);
        circuit.Endpoint.Returns(new LocalQueue("slot7126"));

        return new ListenerInboxRecoveryLoop(runtime, circuit, NullLogger.Instance,
            foundNothing: () => _reported.TrySetResult(), catchingUp: catchingUp);
    }

    [Fact]
    public async Task while_catching_up_the_pass_after_one_that_recovered_follows_soon()
    {
        using var loop = startLoop(() => true);

        // Before GH-7126 the second pass was an hour away
        await _reported.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
        Volatile.Read(ref _passes).ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task otherwise_the_next_pass_waits_the_polling_interval_as_before()
    {
        using var loop = startLoop(() => false);

        await Task.WhenAny(_reported.Task, Task.Delay(1.Seconds(), TestContext.Current.CancellationToken));
        _reported.Task.IsCompleted.ShouldBeFalse();
    }
}
