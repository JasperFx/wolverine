using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Transports;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Runtime.Partitioning;

/// <summary>
/// GH-7126. A slot's listener starts reading as soon as it is built, before the catch-up begins, and a read that finished
/// before then doesn't count. Its next read was a whole polling interval away. Now the catch-up asks for one at once
/// </summary>
public class catch_up_asks_the_listener_to_read_again_7126 : IAsyncLifetime
{
    private IHost _host = null!;
    private ListeningAgent? _agent;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts => opts.Discovery.DisableConventionalDiscovery())
            .StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_agent != null) await _agent.DisposeAsync();
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task the_listener_is_asked_to_read_again_when_the_catch_up_begins()
    {
        var runtime = (WolverineRuntime)_host.Services.GetRequiredService<IWolverineRuntime>();

        var endpoint = new ReportingSlotEndpoint("slot7126-1")
        {
            IsListener = true,
            GlobalPartitionLocalQueueUri = new Uri("local://global-slot7126-1")
        };
        endpoint.Compile(runtime);

        _agent = new ListeningAgent(endpoint, runtime);
        await _agent.StartAsync();

        endpoint.Listener.CatchUp.ShouldNotBeNull();
        endpoint.Listener.CatchUp!.IsCaughtUp.ShouldBeFalse();

        // Before GH-7126 nobody asked
        endpoint.Listener.ReadAgainCount.ShouldBe(1);
    }

    private class ReportingSlotEndpoint : StubEndpoint
    {
        public ReportingSlotEndpoint(string name) : base(name, new StubTransport())
        {
            Listener = new ReportingListener(Uri);
        }

        public ReportingListener Listener { get; }

        public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
            => ValueTask.FromResult<IListener>(Listener);
    }

    private class ReportingListener(Uri address) : IListener, IReportGlobalPartitionReads
    {
        private int _readAgain;

        public int ReadAgainCount => Volatile.Read(ref _readAgain);

        public GlobalPartitionCatchUp? CatchUp { get; set; }

        // Something waits in the slot's queue, so the catch-up can't finish as the listener starts
        public Task<bool> QueueIsEmptyAsync(CancellationToken token) => Task.FromResult(false);

        public void ReadAgain() => Interlocked.Increment(ref _readAgain);

        public Uri Address { get; } = address;
        public IHandlerPipeline? Pipeline => null;
        public ValueTask CompleteAsync(Envelope envelope) => ValueTask.CompletedTask;
        public ValueTask DeferAsync(Envelope envelope) => ValueTask.CompletedTask;
        public ValueTask StopAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
