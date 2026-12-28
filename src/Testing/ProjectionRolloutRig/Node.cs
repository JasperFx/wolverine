using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Events;
using Marten.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using System.Diagnostics;
using System.Text.Json;
using Wolverine;
using Wolverine.Marten;

namespace ProjectionRolloutRig;

/// <summary>One node of the application, in a process of its own</summary>
public static class Node
{
    public static string Name { get; } = Environment.GetEnvironmentVariable("ROLLOUT_NODE") ?? "?";

    public static void ConfigureStore(StoreOptions m, Release? release)
    {
        m.DisableNpgsqlLogging = true;
        m.DatabaseSchemaName = Topology.Schema;
        m.MultiTenantedWithShardedDatabases(x =>
        {
            x.ConnectionString = Topology.ConnectionTo(Topology.Main);
            x.SchemaName = "tenancy";
            x.PartitionSchemaName = "tenants";
            foreach (var database in Topology.AllDatabases)
            {
                x.AddDatabase(Topology.DatabaseName(database), Topology.ConnectionTo(database));
            }

            x.UseExplicitAssignment();
        });

        m.Events.StreamIdentity = StreamIdentity.AsGuid;
        m.Events.TenancyStyle = TenancyStyle.Conjoined;
        m.Events.AppendMode = EventAppendMode.Quick;
        m.Events.UseTenantPartitionedEvents = true;
        m.Events.AddEventTypes([typeof(WorkLogged), typeof(WorkImported), typeof(WorkAnnounced)]);

        m.Schema.For<WorkLog>().MultiTenanted();

        // Every release here is the same build, and what is served changes with a release
        if (release != null && Topology.KeepsWhicheverIsServed) m.Projections.ReleaseName = release.ToString();

        if (release != null && CompositeModel.IsUsed) CompositeModel.Add(m, release);
        else if (release != null) m.Projections.Add(new WorkLogProjection(release), ProjectionLifecycle.Async);
        m.Projections.MaxConcurrentSideEffectGateWarmupsPerDatabase = Topology.Number("ROLLOUT_WARMUPS", 0);
        m.Projections.MaxConcurrentBuildsPerDatabaseServer = Topology.Number("ROLLOUT_BUILDS_PER_SERVER", 0);
    }

    public static async Task<int> RunAsync(string[] args)
    {
        var release = Release.Parse(Environment.GetEnvironmentVariable("ROLLOUT_RELEASE") ?? "52");

        var builder = Host.CreateDefaultBuilder(args)
            .ConfigureLogging(x =>
            {
                x.ClearProviders();
                x.AddSimpleConsole(c =>
                {
                    c.SingleLine = true;
                    c.TimestampFormat = "HH:mm:ss.fff ";
                    c.ColorBehavior = Microsoft.Extensions.Logging.Console.LoggerColorBehavior.Disabled;
                });
                x.SetMinimumLevel(LogLevel.Information);
                x.AddFilter("Npgsql", LogLevel.Warning);
                x.AddFilter("Wolverine.Runtime.Handlers", LogLevel.Warning);
                x.AddFilter("ProjectionRolloutRig", LogLevel.Warning);
            })
            .UseWolverine(opts =>
            {
                opts.ServiceName = "rollout";

                // Short enough for a run of minutes. What matters is that they keep the proportions of the defaults
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.FirstHealthCheckExecution = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 2.Seconds();
                opts.Durability.StaleNodeTimeout = 8.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.ScheduledJobPollingTime = 1.Seconds();
                opts.Durability.OrphanedMessageSweepPollingTime = 1.Seconds();
                opts.Durability.AssignmentSettlePeriod = Topology.Number("ROLLOUT_SETTLE_SECONDS", 0).Seconds();

                if (Topology.Number("ROLLOUT_HAND_OVER", 0) == 1)
                {
                    opts.Durability.HandOverAgentsOnShutdown = true;
                    opts.Durability.LeaderSuccession = LeaderSuccession.NewestFirst;
                }

                opts.Services.AddMarten(m => ConfigureStore(m, release))
                    .IntegrateWithWolverine(m =>
                    {
                        m.UseWolverineManagedEventSubscriptionDistribution = true;
                        m.MessageStorageSchemaName = Topology.WolverineSchema;
                        m.MainDatabaseConnectionString = Topology.ConnectionTo(Topology.Main);
                    });

                opts.Policies.UseDurableLocalQueues();
                opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
                opts.Services.CritterStackDefaults(x => x.Production.GeneratedCodeMode = TypeLoadMode.Dynamic);
                opts.Services.AddHostedService<Reader>();
            });

        using var host = builder.Build();
        await host.StartAsync();
        Console.WriteLine("READY");
        await host.WaitForShutdownAsync();
        Console.WriteLine("STOPPED");
        return 0;
    }
}

/// <summary>
///     Reads documents the way a request would, for as long as the node serves, and compares each with the events that it
///     should have counted. Writes a line for every read that did not see an event of more than the grace period ago.
/// </summary>
public class Reader(IDocumentStore store, IHostApplicationLifetime lifetime) : BackgroundService
{
    private static readonly int GraceSeconds = Topology.Number("ROLLOUT_GRACE_SECONDS", 5);
    private static readonly bool MeasuresHeap = Topology.Number("ROLLOUT_HEAP", 0) == 1;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource();
        lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await started.Task;

        var name = Environment.GetEnvironmentVariable("ROLLOUT_NODE");
        await using var file = new StreamWriter(Path.Combine(Topology.RunDirectory, $"reads-{name}.jsonl"));
        file.AutoFlush = true;
        var reads = 0;
        var oldest = 0.0;
        var slowest = TimeSpan.Zero;
        var heap = 0L;
        var seconds = 0;
        var clock = Stopwatch.StartNew();

        while (!stoppingToken.IsCancellationRequested && !lifetime.ApplicationStopping.IsCancellationRequested)
        {
            var tenant = Topology.AllTenants[Random.Shared.Next(Topology.AllTenants.Length)];
            var stream = Topology.StreamOf(tenant, Random.Shared.Next(Topology.StreamsPerTenant));

            var reading = Stopwatch.StartNew();
            try
            {
                // The events first, so that the document can only be ahead of them
                var events = await eventsAsync(tenant, stream, stoppingToken);

                await using var session = store.QuerySession(tenant);
                ICountsWork?[] documents = CompositeModel.IsUsed
                    ?
                    [
                        await session.LoadAsync<WorkLog>(stream, stoppingToken),
                        await session.LoadAsync<WorkDetail>(stream, stoppingToken),
                        await session.LoadAsync<WorkSearch>(stream, stoppingToken)
                    ]
                    : [await session.LoadAsync<WorkLog>(stream, stoppingToken)];
                reads++;
                if (reading.Elapsed > slowest) slowest = reading.Elapsed;

                // How long ago the first event happened that this read did not see
                var found = documents.Min(x => x?.Count ?? 0);
                if (found < events.Count) oldest = Math.Max(oldest, events[found]);
                if (found < events.Count && events[found] > GraceSeconds)
                {
                    await writeAsync(new
                    {
                        at = DateTimeOffset.UtcNow, kind = "incomplete", tenant, stream, expected = events.Count, found,
                        age = events[found]
                    });
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                await writeAsync(new { at = DateTimeOffset.UtcNow, kind = "error", tenant, error = e.Message });
            }

            if (clock.Elapsed > TimeSpan.FromSeconds(1))
            {
                // What is still in use, which takes a full collection to know
                if (MeasuresHeap && ++seconds % 5 == 0) heap = GC.GetTotalMemory(true) / 1024 / 1024;
                await writeAsync(new { at = DateTimeOffset.UtcNow, kind = "reads", count = reads, age = oldest, slowest = slowest.TotalMilliseconds,
                    memory = Environment.WorkingSet / 1024 / 1024, heap });
                reads = 0;
                oldest = 0;
                slowest = TimeSpan.Zero;
                clock.Restart();
            }

            await Task.Delay(10, CancellationToken.None);
        }

        Task writeAsync(object line) => file.WriteLineAsync(JsonSerializer.Serialize(line));
    }

    /// <summary>The age in seconds of every event that the document has to count, oldest first</summary>
    private static async Task<List<double>> eventsAsync(string tenant, Guid stream, CancellationToken token)
    {
        await using var conn = new NpgsqlConnection(Topology.ConnectionTo(Topology.DatabaseOf(tenant)));
        await conn.OpenAsync(token);
        await using var command = conn.CreateCommand();
        command.CommandText =
            $"select extract(epoch from now() - timestamp)::float8 from {Topology.Schema}.mt_events where tenant_id = $1 and stream_id = $2 and type in ('work_logged', 'work_imported') order by version";
        command.Parameters.AddWithValue(tenant);
        command.Parameters.AddWithValue(stream);

        var ages = new List<double>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) ages.Add(reader.GetDouble(0));
        return ages;
    }
}
