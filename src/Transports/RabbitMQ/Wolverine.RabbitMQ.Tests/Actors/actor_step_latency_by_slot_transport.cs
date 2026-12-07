using System.Collections.Concurrent;
using System.Diagnostics;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport;
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace Wolverine.RabbitMQ.Tests.Actors;

// #6268 / GH-6259. The latency of a step an actor sends itself, with the same actor on three slot transports: Rabbit MQ
// queues, PostgreSQL queues with queue notifications, and plain PostgreSQL queues that are only polled (5s by default).
// Each run prints one ACTOR-STEP-LATENCY line
public class actor_step_latency_by_slot_transport
{
    [Theory]
    [InlineData("rabbitmq", 50)]
    [InlineData("postgresql-notifications", 50)]
    [InlineData("postgresql-polling", 6)]
    public async Task self_sent_step_latency(string transport, int steps)
    {
        var schema = "actors_latency_" + transport.Replace('-', '_');
        PingActor.Reset();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<PingActor>();
                opts.AddSagaType<PingActor>();

                var persistence = opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, schema);

                switch (transport)
                {
                    case "rabbitmq":
                        opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();
                        opts.UseActors(actors => actors.UseShardedRabbitQueues("actors-latency", 2));
                        break;

                    case "postgresql-notifications":
                        persistence.EnableMessageTransport(x => x.TransportSchemaName($"{schema}_queues").AutoProvision().AutoPurgeOnStartup()
                            .EnableQueueNotifications());
                        opts.UseActors(actors => actors.UseShardedTopology(o =>
                            new PartitionedMessageTopologyWithDatabaseQueues(o, PartitionSlots.Five, "latency", 2)));
                        break;

                    default:
                        persistence.EnableMessageTransport(x => x.TransportSchemaName($"{schema}_queues").AutoProvision().AutoPurgeOnStartup());
                        opts.UseActors(actors => actors.UseShardedTopology(o =>
                            new PartitionedMessageTopologyWithDatabaseQueues(o, PartitionSlots.Five, "latency", 2)));
                        break;
                }
            }).StartAsync(TestContext.Current.CancellationToken);

        await host.ResetResourceState(TestContext.Current.CancellationToken);

        var id = Guid.NewGuid();
        await host.MessageBus().SendAsync(new StartPing(id, steps));
        await Poll.UntilAsync(() => PingActor.Finished.ContainsKey(id), (steps * 6 + 30).Seconds());

        var times = PingActor.AppliedAt.Where(x => x.Id == id).Select(x => x.Timestamp).ToArray();
        var gaps = times.Zip(times.Skip(1), (a, b) => Stopwatch.GetElapsedTime(a, b).TotalMilliseconds)
            .OrderBy(x => x).ToArray();

        var report =
            $"ACTOR-STEP-LATENCY transport={transport} steps={gaps.Length} min={gaps.First():F1}ms median={gaps[gaps.Length / 2]:F1}ms p95={gaps[Math.Min(gaps.Length - 1, (int)(gaps.Length * 0.95))]:F1}ms max={gaps.Last():F1}ms avg={gaps.Average():F1}ms";
        Console.WriteLine(report);
        TestContext.Current.TestOutputHelper?.WriteLine(report);

        gaps.Length.ShouldBe(steps - 1);

        // Pushed (Rabbit MQ) or woken (notifications) slots pick up a step at once; a polled slot waits for its poll
        if (transport == "postgresql-polling")
        {
            gaps.Average().ShouldBeGreaterThan(1000);
        }
        else
        {
            gaps.Average().ShouldBeLessThan(500);
        }

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

public record StartPing(Guid Id, int Steps);

public record PingStep(Guid Id);

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("ping")]
public class PingActor : Actor
{
    public static readonly ConcurrentQueue<(Guid Id, int Step, long Timestamp)> AppliedAt = new();
    public static readonly ConcurrentDictionary<Guid, bool> Finished = new();

    public static void Reset()
    {
        AppliedAt.Clear();
        Finished.Clear();
    }

    public Guid Id { get; set; }
    public int Cursor { get; set; }
    public int Steps { get; set; }

    public static (PingActor, PingStep) Start(StartPing command) =>
        (new PingActor { Id = command.Id, Steps = command.Steps }, new PingStep(command.Id));

    public PingStep? Handle(PingStep step)
    {
        AppliedAt.Enqueue((Id, Cursor, Stopwatch.GetTimestamp()));
        Cursor++;

        if (Cursor < Steps) return new PingStep(Id);

        Finished[Id] = true;
        MarkCompleted();
        return null;
    }
}
