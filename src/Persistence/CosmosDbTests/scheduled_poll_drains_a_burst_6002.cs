using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Azure.Cosmos;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.CosmosDb;
using Wolverine.CosmosDb.Internals;
using Wolverine.CosmosDb.Internals.Durability;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace CosmosDbTests;

/// <summary>
///     GH-6002. The Cosmos DB twin of <c>MessageStoreCompliance.one_scheduled_poll_drains_a_burst_larger_than_one_batch</c>,
///     which this store skips because it is not an <c>IMessageDatabase</c>. One scheduled job pass of the durability
///     agent used to promote one batch of <see cref="DurabilitySettings.RecoveryBatchSize" /> and leave the rest for
///     the next tick
/// </summary>
[Collection("cosmosdb")]
public class scheduled_poll_drains_a_burst_6002(AppFixture fixture)
{
    [Fact]
    public async Task one_scheduled_pass_drains_a_burst_larger_than_one_batch()
    {
        await fixture.ClearAll();
        using var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Services.AddSingleton(fixture.Client);
            opts.UseCosmosDbPersistence(AppFixture.DatabaseName);
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.RecoveryBatchSize = 10;

            // Only the pass this test runs promotes anything
            opts.Durability.ScheduledJobFirstExecution = TimeSpan.FromHours(1);

            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ScheduledBurstHandler));
        }).StartAsync(TestContext.Current.CancellationToken);

        try
        {
            var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
            var inbox = (CosmosDbMessageStore)host.Services.GetRequiredService<IMessageStore>();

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

            (await scheduledCountAsync()).ShouldBe(burst);

            var agent = inbox.BuildAgent(runtime);
            var method = typeof(CosmosDbDurabilityAgent).GetMethod("runScheduledJobs",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            await ((Task)method.Invoke(agent, null)!).WaitAsync(TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken);

            (await scheduledCountAsync()).ShouldBe(0,
                "One scheduled job pass should promote every due message, not one batch of 10. See GH-6002.");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private async Task<int> scheduledCountAsync()
    {
        var query = new QueryDefinition(
                "SELECT VALUE COUNT(1) FROM c WHERE c.docType = @docType AND c.status = @status")
            .WithParameter("@docType", DocumentTypes.Incoming)
            .WithParameter("@status", EnvelopeStatus.Scheduled);

        var count = 0;
        using var iterator = fixture.Container.GetItemQueryIterator<int>(query);
        while (iterator.HasMoreResults)
        {
            foreach (var value in await iterator.ReadNextAsync(TestContext.Current.CancellationToken))
            {
                count += value;
            }
        }

        return count;
    }
}

public record ScheduledBurstMessage(int Number);

public static class ScheduledBurstHandler
{
    public static void Handle(ScheduledBurstMessage message)
    {
    }
}
