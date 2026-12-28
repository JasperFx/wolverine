using System.Data.Common;
using Marten;
using JasperFx;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;

namespace DurabilityChaosRig;

/// <summary>
///     GH-6937. The actor workload: <c>CHAOS_ACTORS=1</c> (Marten store only). The producer's batches go to a fixed
///     population of document actors instead of the work queue, each message to the actor its id maps to. The actors'
///     slots are sharded PostgreSQL queues (<c>CHAOS_TRANSPORT=pgqueue</c>) or RabbitMQ queues
///     (<c>CHAOS_TRANSPORT=rabbit</c>), and the workers share them in a Balanced cluster, so a fault that takes a worker
///     away moves its slots. <c>CHAOS_FENCE=1</c> turns the database queue fence on.
///     <para>
///         Every handler writes its ledger row in the actor's own transaction and counts what it applied, with an
///         order-free hash of the message ids, so the report can hold each actor's own state against the ledger as well
///         as look for lost, duplicated and stuck messages.
///     </para>
/// </summary>
public static class ChaosActors
{
    public static bool Enabled => Environment.GetEnvironmentVariable("CHAOS_ACTORS") == "1";

    public static int Population =>
        int.TryParse(Environment.GetEnvironmentVariable("CHAOS_ACTOR_COUNT"), out var count) ? count : 40;

    public static bool Fenced => Environment.GetEnvironmentVariable("CHAOS_FENCE") == "1";

    /// <summary>The actor a message goes to: a pure function of the message id, so the report can work it out again</summary>
    public static Guid ActorFor(Guid messageId)
    {
        var bucket = (int)((uint)messageId.GetHashCode() % (uint)Population);
        return ActorId(bucket);
    }

    public static Guid ActorId(int bucket) => new($"0000c4a0-0000-0000-0000-{bucket:D12}");

    /// <summary>Order-free: the XOR of a 64-bit hash of every applied message id</summary>
    public static long HashOf(Guid messageId) => BitConverter.ToInt64(messageId.ToByteArray(), 0);

    public static void Configure(WolverineOptions opts)
    {
        opts.Discovery.IncludeType<ChaosActor>();
        opts.Durability.FenceExclusiveDatabaseQueueListeners = Fenced;

        opts.UseActors(actors =>
        {
            actors.GlobalPartitioned(t =>
            {
                if (Node.Transport == "rabbit")
                {
                    t.UseShardedRabbitQueues("chaos-actors", 4);
                }
                else
                {
                    t.UseShardedPostgresqlQueues("chaos_actors", 4);
                }
            });
        });
    }

    /// <summary>
    ///     Each actor's applied count and hash against the ledger's. A difference means the actor's state and the ledger
    ///     committed apart, or a message was applied twice to one and once to the other
    /// </summary>
    public static async Task<List<string>> CompareWithLedgerAsync(DbConnection conn)
    {
        var problems = new List<string>();

        var ledger = new Dictionary<Guid, (long Count, long Hash)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"select distinct (data->>'MessageId')::uuid from {Db.ProcessedTable} where data->>'Stage' = 'work'";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var messageId = reader.GetGuid(0);
                var actor = ActorFor(messageId);
                var (count, hash) = ledger.GetValueOrDefault(actor);
                ledger[actor] = (count + 1, hash ^ HashOf(messageId));
            }
        }

        var states = new Dictionary<Guid, (long Count, long Hash)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                $"select id, (data->>'Applied')::bigint, (data->>'Hash')::bigint from {Db.Table("mt_doc_chaosactor")}";
            try
            {
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    states[reader.GetGuid(0)] = (reader.GetInt64(1), reader.GetInt64(2));
                }
            }
            catch (DbException e) when (Db.IsMissingTable(e))
            {
                // No actor has saved anything yet
            }
        }

        foreach (var actor in ledger.Keys.Union(states.Keys))
        {
            var expected = ledger.GetValueOrDefault(actor);
            var actual = states.GetValueOrDefault(actor);
            if (expected != actual)
            {
                problems.Add(
                    $"  actor {actor}: the ledger has {expected.Count} applied (hash {expected.Hash}), the actor says {actual.Count} (hash {actual.Hash})");
            }
        }

        return problems;
    }
}

public record ActorWork([property: SagaIdentity] Guid ActorId, Guid Id);

/// <summary>GH-6937. A document actor in Marten that applies numbered work and writes the ledger in its own transaction</summary>
[WolverineIgnore]
[Actor("chaos")]
public class ChaosActor : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public long Applied { get; set; }
    public long Hash { get; set; }

    public async Task StartOrHandle(ActorWork work, IDocumentSession session, Envelope envelope)
    {
        Id = work.ActorId;
        await Task.Delay(Node.HandlerDelay());

        session.Store(Ledger.Record(work.Id, "work", envelope));
        Applied++;
        Hash ^= ChaosActors.HashOf(work.Id);
    }
}
