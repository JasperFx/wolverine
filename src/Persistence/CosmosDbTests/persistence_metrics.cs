using System.Diagnostics.Metrics;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.CosmosDb.Internals;
using Wolverine.Runtime;

namespace CosmosDbTests;

public class persistence_metrics
{
    [Fact]
    public async Task queue_depth_measurements_include_the_cosmos_database_name()
    {
        // The agent registers the gauges at startup. No emulator or database polling is needed to read the tags.
        using var host = Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery();
            opts.Durability.DurabilityMetricsEnabled = false;
            opts.Durability.ScheduledJobFirstExecution = TimeSpan.FromHours(1);
        }).Build();

        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        const string databaseName = "orders";
        await using var store = new CosmosDbMessageStore(Substitute.For<CosmosClient>(), databaseName,
            Substitute.For<Container>(), runtime.Options);
        var agent = store.BuildAgent(runtime);

        await agent.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            string[] gauges = [MetricsConstants.InboxCount, MetricsConstants.OutboxCount, MetricsConstants.ScheduledCount];
            var measurements = new Dictionary<string, IReadOnlyDictionary<string, object?>>();

            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, meterListener) =>
                {
                    if (instrument.Meter == runtime.Meter && gauges.Contains(instrument.Name))
                        meterListener.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<int>((instrument, _, tags, _) =>
                measurements.Add(instrument.Name, tags.ToArray().ToDictionary()));
            listener.Start();
            listener.RecordObservableInstruments();

            foreach (var gauge in gauges)
            {
                measurements[gauge].ShouldContainKeyAndValue(MetricsConstants.SourceKey, runtime.Options.ServiceName);
                measurements[gauge].ShouldContainKeyAndValue(MetricsConstants.DatabaseKey, databaseName);
            }
        }
        finally
        {
            await agent.StopAsync(CancellationToken.None);
        }
    }
}
