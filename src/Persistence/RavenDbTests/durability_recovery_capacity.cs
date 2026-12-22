using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.RavenDb;
using Wolverine.RavenDb.Internals;
using Wolverine.RavenDb.Internals.Durability;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace RavenDbTests;

[Collection("raven")]
public class durability_recovery_capacity(DatabaseFixture fixture)
{
    [Theory]
    [InlineData(9, 0, 100)] // One slot of headroom
    [InlineData(10, 0, 100)] // Negative allowance
    [InlineData(6, 4, 100)] // Exact fit is allowed, matching relational recovery
    [InlineData(7, 0, 100)] // GH-6860: room for 2 is not room for a page of 4, so recovery waits for the restart limit
    [InlineData(4, 4, 100)] // GH-6779 / GH-6860: a pass goes on a full page at a time, but takes no sliver of 1 after it
    [InlineData(4, 4, 1)] // GH-6779: InboxRecoveryMaxPagesPerPass = 1, the 6.x one page per pass
    public async Task recovery_respects_capacity_and_resumes(int depth, int expected, int maxPagesPerPass)
    {
        var store = fixture.StartRavenStore();
        var gate = new RecoveryCapacityGate();
        using var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Services.AddSingleton<IDocumentStore>(store);
            opts.Services.AddSingleton(gate);
            opts.UseRavenDbPersistence();
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.RecoveryBatchSize = 4;
            opts.Durability.InboxRecoveryMaxPagesPerPass = maxPagesPerPass;

            // GH-6779. A pass waits up to the polling time for a full listener to come down to its restart limit
            opts.Durability.ScheduledJobPollingTime = TimeSpan.FromSeconds(1);
            opts.Durability.ScheduledJobFirstExecution = TimeSpan.FromHours(1);
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RecoveryCapacityHandler));
            opts.LocalQueue("capacity-a").UseDurableInbox().Sequential();
            opts.LocalQueue("capacity-b").UseDurableInbox().Sequential();
        }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var inbox = (RavenDbMessageStore)host.Services.GetRequiredService<IMessageStore>();
        var a = new Uri("local://capacity-a/");
        var b = new Uri("local://capacity-b/");
        var circuit = runtime.Endpoints.FindListenerCircuit(a)!;
        try
        {
            // A running handler plus queued messages are held until all ownership assertions finish.
            for (var i = 0; i < depth; i++)
                await host.MessageBus().EndpointFor(a).SendAsync(new RecoveryCapacityMessage(true));
            await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            await waitUntil(() => circuit.QueueCount == depth);
            circuit.Endpoint.BufferingLimits = new BufferingLimits(10, 5);
            circuit.Status.ShouldBe(ListeningStatus.Accepting);

            var ids = new List<string>();
            for (var i = 0; i < 8; i++)
            {
                var envelope = new Envelope
                {
                    Destination = a, Status = EnvelopeStatus.Incoming,
                    OwnerId = TransportConstants.AnyNode,
                    MessageType = typeof(RecoveryCapacityMessage).FullName!,
                    ContentType = "application/json",
                    Data = JsonSerializer.SerializeToUtf8Bytes(new RecoveryCapacityMessage(true))
                };
                await inbox.StoreIncomingAsync(envelope);
                ids.Add(inbox.IdentityFor(envelope));
            }
            var available = new Envelope
            {
                Destination = b, Status = EnvelopeStatus.Incoming, OwnerId = TransportConstants.AnyNode,
                MessageType = typeof(RecoveryCapacityMessage).FullName!, ContentType = "application/json",
                Data = JsonSerializer.SerializeToUtf8Bytes(new RecoveryCapacityMessage(false))
            };
            await inbox.StoreIncomingAsync(available);

            async Task sweep()
            {
                using var session = store.OpenAsyncSession();
                await session.Query<IncomingMessage>().Customize(x => x.WaitForNonStaleResults())
                    .Where(x => x.OwnerId == TransportConstants.AnyNode && x.Status == EnvelopeStatus.Incoming)
                    .Select(x => new { x.ReceivedAt }).Distinct().ToListAsync(TestContext.Current.CancellationToken);
                var agent = inbox.BuildAgent(runtime);
                var method = typeof(RavenDbDurabilityAgent).GetMethod("tryRecoverIncomingMessages",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                await ((Task)method.Invoke(agent, null)!).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

                // GH-5587. The sweep starts each listener's recovery on its own lane and returns
                var lanes = typeof(RavenDbDurabilityAgent).GetMethod("WaitForRecoveryLanesAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                await ((Task)lanes.Invoke(agent, null)!).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            }

            await sweep();
            await gate.Available.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            circuit.Status.ShouldBe(ListeningStatus.Accepting);
            using (var session = store.OpenAsyncSession())
            {
                var rows = (await session.LoadAsync<IncomingMessage>(ids, TestContext.Current.CancellationToken)).Values.ToArray();
                rows.Count(x => x.OwnerId == runtime.DurabilitySettings.AssignedNodeNumber).ShouldBe(expected);
                rows.Count(x => x.OwnerId == TransportConstants.AnyNode).ShouldBe(8 - expected);
                rows.ShouldAllBe(x => x.Status == EnvelopeStatus.Incoming && x.ReceivedAt == a);
            }

            gate.Release.TrySetResult();
            await waitUntil(() => circuit.QueueCount == 0);
            await sweep();
            await waitUntil(() => circuit.QueueCount == 0);
            await sweep();
            await waitUntil(() => Volatile.Read(ref gate.Completed) == depth + 8);
        }
        finally
        {
            gate.Release.TrySetResult();
            await host.StopAsync(CancellationToken.None);
        }
    }

    private static async Task waitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }
}

public record RecoveryCapacityMessage(bool Gated);
public class RecoveryCapacityGate
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Available { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Completed;
}
public static class RecoveryCapacityHandler
{
    public static async Task Handle(RecoveryCapacityMessage message, RecoveryCapacityGate gate)
    {
        if (!message.Gated)
        {
            gate.Available.TrySetResult();
            return;
        }
        gate.Started.TrySetResult();
        await gate.Release.Task;
        Interlocked.Increment(ref gate.Completed);
    }
}
