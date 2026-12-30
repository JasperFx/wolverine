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

// GH-7108. A global partition slot counts as caught up once a recovery pass found nothing to recover. The slot's catch-up
// outlives a stop and start of its listener, so a pass that began for the stopped listener must not report to the start
// after it: the messages handed back in between were not there yet when that pass looked
public class inbox_recovery_loop_reports_only_for_its_own_listener
{
    private readonly TaskCompletionSource _looking = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource<IReadOnlyList<Envelope>> _found =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _reported = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ListenerInboxRecoveryLoop _loop;

    public inbox_recovery_loop_reports_only_for_its_own_listener()
    {
        var store = Substitute.For<IMessageStore>();
        store.Uri.Returns(new Uri("wolverinedb://recovery7108"));
        store.LoadPageOfGloballyOwnedIncomingAsync(Arg.Any<Uri>(), Arg.Any<int>()).Returns(_ =>
        {
            _looking.TrySetResult();
            return _found.Task;
        });

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.DurabilitySettings.Returns(new DurabilitySettings { ScheduledJobPollingTime = 1.Hours() });
        var stores = new MessageStoreCollection(runtime, [store], []);
        runtime.Stores.Returns(stores);

        var circuit = Substitute.For<IListenerCircuit>();
        circuit.Status.Returns(ListeningStatus.Accepting);
        circuit.Endpoint.Returns(new LocalQueue("slot7108"));

        _loop = new ListenerInboxRecoveryLoop(runtime, circuit, NullLogger.Instance,
            foundNothing: () => _reported.TrySetResult());
    }

    [Fact]
    public async Task a_pass_that_finds_nothing_is_reported()
    {
        await _looking.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
        _found.SetResult([]);

        await _reported.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
        _loop.Dispose();
    }

    [Fact]
    public async Task a_pass_still_running_when_its_listener_stops_is_not_reported()
    {
        await _looking.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        _loop.Dispose();
        _found.SetResult([]);

        await Task.WhenAny(_reported.Task, Task.Delay(1.Seconds(), TestContext.Current.CancellationToken));
        _reported.Task.IsCompleted.ShouldBeFalse();
    }
}
