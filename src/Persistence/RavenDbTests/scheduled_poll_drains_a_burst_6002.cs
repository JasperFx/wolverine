using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.RavenDb;
using Wolverine.RavenDb.Internals;
using Wolverine.RavenDb.Internals.Durability;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace RavenDbTests;

/// <summary>
///     GH-6002. The RavenDB twin of <c>MessageStoreCompliance.one_scheduled_poll_drains_a_burst_larger_than_one_batch</c>,
///     which this store skips because it is not an <c>IMessageDatabase</c>. One scheduled job pass of the durability
///     agent used to promote one batch of <see cref="DurabilitySettings.RecoveryBatchSize" /> and leave the rest for
///     the next tick
/// </summary>
[Collection("raven")]
public class scheduled_poll_drains_a_burst_6002(DatabaseFixture fixture)
{
    [Fact]
    public async Task one_scheduled_pass_drains_a_burst_larger_than_one_batch()
    {
        var store = fixture.StartRavenStore();
        using var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Services.AddSingleton<IDocumentStore>(store);
            opts.UseRavenDbPersistence();
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.RecoveryBatchSize = 10;

            // Only the pass this test runs promotes anything
            opts.Durability.ScheduledJobFirstExecution = TimeSpan.FromHours(1);

            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ScheduledBurstHandler));
        }).StartAsync(TestContext.Current.CancellationToken);

        try
        {
            var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
            var inbox = (RavenDbMessageStore)host.Services.GetRequiredService<IMessageStore>();

            // Three and a half batches, all due now
            const int burst = 35;
            for (var i = 0; i < burst; i++)
            {
                await inbox.StoreIncomingAsync(new Envelope
                {
                    Destination = new Uri("local://durable/"),
                    Status = EnvelopeStatus.Scheduled,
                    ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(-1),
                    OwnerId = TransportConstants.AnyNode,
                    MessageType = typeof(ScheduledBurstMessage).FullName!,
                    ContentType = "application/json",
                    Data = JsonSerializer.SerializeToUtf8Bytes(new ScheduledBurstMessage(i))
                });
            }

            (await scheduledCountAsync(store)).ShouldBe(burst);

            var agent = inbox.BuildAgent(runtime);
            var method = typeof(RavenDbDurabilityAgent).GetMethod("runScheduledJobs",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            await ((Task)method.Invoke(agent, null)!).WaitAsync(TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken);

            (await scheduledCountAsync(store)).ShouldBe(0,
                "One scheduled job pass should promote every due message, not one batch of 10. See GH-6002.");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<int> scheduledCountAsync(IDocumentStore store)
    {
        using var session = store.OpenAsyncSession();
        return await session.Query<IncomingMessage>()
            .Customize(x => x.WaitForNonStaleResults())
            .Where(x => x.Status == EnvelopeStatus.Scheduled)
            .CountAsync(TestContext.Current.CancellationToken);
    }
}

public record ScheduledBurstMessage(int Number);

public static class ScheduledBurstHandler
{
    public static void Handle(ScheduledBurstMessage message)
    {
    }
}
