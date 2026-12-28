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
///     away moves its slots. <c>CHAOS_FENCE</c> sets the database queue fence, and <c>CHAOS_RABBIT_SAC=1</c> gives the
///     RabbitMQ slot queues a single active consumer.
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

    /// <summary>
    ///     <c>CHAOS_FENCE=1</c> turns the database queue fence on, <c>CHAOS_FENCE=0</c> turns it off, and unset leaves
    ///     Wolverine's default: since 7.5 (GH-7056) that is on for actor slots on PostgreSQL queues in a Balanced cluster
    /// </summary>
    public static bool? Fenced => Environment.GetEnvironmentVariable("CHAOS_FENCE") switch
    {
        "1" => true,
        "0" => false,
        _ => null
    };

    /// <summary>
    ///     GH-7057. <c>CHAOS_RABBIT_SAC=1</c> declares the RabbitMQ slot queues with a single active consumer, so the
    ///     broker hands a slot's messages to one node at a time, and <c>0</c> without one; unset leaves Wolverine's default,
    ///     which since 7.5 is a single active consumer for actor slot queues. The driver deletes the slot queues before
    ///     each run, since RabbitMQ refuses to declare an existing queue again with other arguments
    /// </summary>
    public static bool? SingleActiveConsumer => Environment.GetEnvironmentVariable("CHAOS_RABBIT_SAC") switch
    {
        "1" => true,
        "0" => false,
        _ => null
    };

    public const string RabbitSlotBaseName = "chaos-actors";
    public const int SlotCount = 4;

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
        if (Fenced is { } fenced) opts.Durability.FenceExclusiveDatabaseQueueListeners = fenced;

        opts.UseActors(actors =>
        {
            actors.GlobalPartitioned(t =>
            {
                if (Node.Transport == "rabbit")
                {
                    t.UseShardedRabbitQueues(RabbitSlotBaseName, SlotCount, queues =>
                    {
                        if (SingleActiveConsumer == true) queues.SingleActiveConsumer();
                        if (SingleActiveConsumer == false) queues.WithoutSingleActiveConsumer();
                    });
                }
                else
                {
                    t.UseShardedPostgresqlQueues("chaos_actors", SlotCount);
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

    // ---- GH-6937: overlapping handler runs and time without an owner ----------------------------------------

    /// <summary>
    ///     One row per handler run of an actor, written on a connection of its own, outside the actor's transaction, so
    ///     a run whose save then loses its version check is counted too
    /// </summary>
    public static string RunsTable => Db.Table("chaos_actor_runs");

    /// <summary>Called by the driver after the reset, before any node starts</summary>
    public static async Task CreateRunsTableAsync()
    {
        await using var conn = Db.Open(Db.NodeConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"create schema if not exists {Node.Schema}; " +
                          $"create table if not exists {RunsTable} (actor uuid not null, message_id uuid not null, " +
                          "node text not null, started timestamptz not null, ended timestamptz not null)";
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task RecordRunAsync(Guid actor, Guid messageId, DateTimeOffset started)
    {
        try
        {
            await using var conn = Db.Open(Db.NodeConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"insert into {RunsTable} (actor, message_id, node, started, ended) values (@a, @m, @n, @s, @e)";
            add(cmd, "a", actor);
            add(cmd, "m", messageId);
            add(cmd, "n", Node.Name);
            add(cmd, "s", started.UtcDateTime);
            add(cmd, "e", DateTime.UtcNow);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception)
        {
            // A database fault: this run goes uncounted, which only makes the overlap count a lower bound
        }

        static void add(DbCommand cmd, string name, object value)
        {
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            cmd.Parameters.Add(parameter);
        }
    }

    /// <summary>
    ///     What the runs and the ledger say about two nodes holding one actor and about handovers: handler runs of one
    ///     actor on two nodes whose times overlapped, and, for every time an actor's committed messages moved from one
    ///     node to another, how long it was from the last on the old node to the first on the new one
    /// </summary>
    public static async Task<string> MeasureAsync(DbConnection conn)
    {
        long overlaps = 0, overlappingActors = 0, runs = 0;
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"select (select count(*) from {RunsTable}), count(*), count(distinct a.actor) from {RunsTable} a " +
                $"join {RunsTable} b on a.actor = b.actor and a.node < b.node and a.started < b.ended and b.started < a.ended";
            await using var reader = await cmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                runs = reader.GetInt64(0);
                overlaps = reader.GetInt64(1);
                overlappingActors = reader.GetInt64(2);
            }
        }
        catch (DbException e) when (Db.IsMissingTable(e))
        {
        }

        var handled = new List<(Guid Actor, string Node, DateTimeOffset At)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                $"select (data->>'MessageId')::uuid, data->>'Node', (data->>'At')::timestamptz from {Db.ProcessedTable} " +
                "where data->>'Stage' = 'work'";
            try
            {
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    handled.Add((ActorFor(reader.GetGuid(0)), reader.GetString(1), await reader.GetFieldValueAsync<DateTimeOffset>(2)));
                }
            }
            catch (DbException e) when (Db.IsMissingTable(e))
            {
            }
        }

        var gaps = new List<double>();
        foreach (var actor in handled.GroupBy(x => x.Actor))
        {
            var ordered = actor.OrderBy(x => x.At).ToArray();
            for (var i = 1; i < ordered.Length; i++)
            {
                if (ordered[i].Node != ordered[i - 1].Node)
                {
                    gaps.Add((ordered[i].At - ordered[i - 1].At).TotalSeconds);
                }
            }
        }

        gaps.Sort();
        string at(double share) => gaps.Count == 0 ? "-" : $"{gaps[Math.Min(gaps.Count - 1, (int)(share * gaps.Count))]:F1}s";

        return $"actor runs {runs}, overlapping on two nodes {overlaps} (actors {overlappingActors}); " +
               $"handovers {gaps.Count}, time without an owner p50 {at(0.5)}, p95 {at(0.95)}, max {(gaps.Count == 0 ? "-" : $"{gaps[^1]:F1}s")}";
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
        var started = DateTimeOffset.UtcNow;
        Id = work.ActorId;
        await Task.Delay(Node.HandlerDelay());

        session.Store(Ledger.Record(work.Id, "work", envelope));
        Applied++;
        Hash ^= ChaosActors.HashOf(work.Id);

        // Before the commit, outside its transaction: a run that then loses its version check is counted too
        await ChaosActors.RecordRunAsync(work.ActorId, work.Id, started);
    }
}
