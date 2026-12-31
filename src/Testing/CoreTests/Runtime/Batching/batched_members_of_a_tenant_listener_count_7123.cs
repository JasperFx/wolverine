using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Batching;
using Wolverine.Transports;
using Wolverine.Transports.Stub;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Runtime.Batching;

/// <summary>
/// GH-7123. A database queue with a database per tenant has one listening agent at the queue's address, and one listener
/// per database underneath it that stamps its own address ("postgresql://queue/database") onto what it receives. Batched
/// members were counted under that address, and QueueCount asks for the queue's, so back pressure counted 0 while the
/// batches grew. The transport's TryResolveListenerAddress says which listening agent a listener's address belongs to.
/// </summary>
public class batched_members_of_a_tenant_listener_count_7123 : IAsyncLifetime
{
    private readonly LimitedBatches7118 theBatches = new();
    private readonly TenantedTransport7123 theTransport = new();
    private ListeningAgent? _agent;
    private IHost _host = null!;
    private WolverineRuntime theRuntime = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        theBatches.Gate.TrySetResult();
        if (_agent != null) await _agent.DisposeAsync();
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task members_received_by_a_tenant_listener_count_for_the_queue_listener()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddSingleton(theBatches);
                opts.Discovery.DisableConventionalDiscovery().IncludeType<LimitedBatches7118Handler>();
                opts.Durability.DrainTimeout = 5.Seconds();
                opts.Transports.Add(theTransport);

                opts.BatchMessagesOf<LimitedItem7118>(x =>
                {
                    x.BatchSize = 5;
                    x.TriggerTime = 50.Milliseconds();
                });
            }).StartAsync(TestContext.Current.CancellationToken);

        theRuntime = (WolverineRuntime)_host.Services.GetRequiredService<IWolverineRuntime>();

        var endpoint = new TenantedQueueEndpoint7123("queue-" + Guid.NewGuid().ToString("N"))
        {
            IsListener = true, Mode = EndpointMode.BufferedInMemory, BufferingLimits = new BufferingLimits(10, 5),
            MaxDegreeOfParallelism = 5
        };
        endpoint.Compile(theRuntime);

        // The database's listener, as a MultiTenantedQueueListener builds one, with an address of its own
        var tenantListener = new TenantDatabaseListener7123(new Uri($"stub7123://{endpoint.EndpointName}/tenant_one"));
        theTransport.QueueAddresses[tenantListener.Address] = endpoint.Uri;

        _agent = new ListeningAgent(endpoint, theRuntime);
        await _agent.StartAsync();

        // Stop back pressure from pausing the listener while we count
        _agent.BackPressure!.Dispose();

        for (var i = 0; i < 30; i++)
        {
            var envelope = new Envelope(new LimitedItem7118(i)) { MessageType = typeof(LimitedItem7118).ToMessageTypeName() };
            _ = Task.Run(async () => await endpoint.Receiver!.ReceivedAsync(tenantListener, envelope),
                TestContext.Current.CancellationToken);
        }

        // Before the fix: 0, the members were all counted under the tenant listener's address. Waited for, because the 30 are
        // in the receiver's queue first: QueueCount, which counts both, reaches 30 before any of them is in a batch
        await waitUntil(() => theRuntime.BatchingPendingCounts.PendingFor(endpoint.Uri) == 30);
        _agent.QueueCount.ShouldBe(30);

        theBatches.Gate.SetResult();
        await waitUntil(() => theBatches.Handled.Count == 30);
        await waitUntil(() => theRuntime.BatchingPendingCounts.PendingFor(endpoint.Uri) == 0);
    }

    private static async Task waitUntil(Func<bool> condition,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? what = null)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > 10.Seconds()) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(10);
        }
    }

    private class TenantedTransport7123 : TransportBase<Endpoint>
    {
        public TenantedTransport7123() : base("stub7123", "Tenanted test transport", ["stub7123"])
        {
        }

        public Dictionary<Uri, Uri> QueueAddresses { get; } = new();

        public override Uri? TryResolveListenerAddress(Uri receivedAt)
            => QueueAddresses.TryGetValue(receivedAt, out var queue) ? queue : null;

        protected override IEnumerable<Endpoint> endpoints() => [];

        protected override Endpoint findEndpointByUri(Uri uri) => throw new NotSupportedException();
    }

    private class TenantedQueueEndpoint7123 : StubEndpoint
    {
        public TenantedQueueEndpoint7123(string name) : base(name, new StubTransport())
        {
        }

        public IReceiver? Receiver { get; private set; }

        public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
        {
            Receiver = receiver;

            // Stands in for the MultiTenantedQueueListener at the queue's own address
            return ValueTask.FromResult<IListener>(new TenantDatabaseListener7123(Uri));
        }
    }

    private class TenantDatabaseListener7123(Uri address) : IListener
    {
        public Uri Address { get; } = address;
        public IHandlerPipeline? Pipeline => null;

        public ValueTask CompleteAsync(Envelope envelope) => ValueTask.CompletedTask;
        public ValueTask DeferAsync(Envelope envelope) => ValueTask.CompletedTask;
        public ValueTask StopAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
