using JasperFx.Events;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Npgsql;
using Wolverine;

namespace ProjectionRolloutRig;

/// <summary>Number is unique in its tenant, so every side effect can be traced back to one event</summary>
public record WorkLogged(int Number);

/// <summary>Counts as well, but has no side effect. Most of the history is made of these, so that seeding it is quick</summary>
public record WorkImported(int Number);

/// <summary>
///     The event that the projection appends as a side effect. EffectId is new every time the projection raises the side
///     effect, so a message that is merely delivered twice is not mistaken for a side effect that happened twice.
/// </summary>
public record WorkAnnounced(int Number, Guid EffectId, string Node);

/// <summary>Member is the projection that raised it, for a composite in which several of them do</summary>
public record AnnounceWork(string Tenant, int Number, Guid EffectId, string Node, string Member);

public class WorkLog : ICountsWork
{
    public Guid Id { get; set; }
    public int Count { get; set; }
    public string WrittenBy { get; set; } = "";
}

public partial class WorkLogProjection : SingleStreamProjection<WorkLog, Guid>
{
    public const string ProjectionName = "WorkLog";

    // A build that takes a while without needing millions of events
    private static readonly int ReplayDelay = Topology.Number("ROLLOUT_BATCH_DELAY_MS", 0);

    /// <summary>As a member of <see cref="CompositeModel" />, which has the version</summary>
    public WorkLogProjection() => Name = CompositeModel.Announcing[0];

    public WorkLogProjection(Release release)
    {
        Name = ProjectionName;
        Version = release.Version;
        if (Topology.KeepsWhicheverIsServed) KeepPriorVersion();
        else if (release.Prior is { } prior) KeepPriorVersion(prior);
        if (release.Held) Options.StartWhenReleased();
        Options.BatchSize = Topology.BatchSize;
    }

    public override WorkLog Evolve(WorkLog? snapshot, Guid id, IEvent e)
    {
        snapshot ??= new WorkLog { Id = id };
        if (e.Data is WorkLogged or WorkImported) snapshot.Count++;
        snapshot.WrittenBy = Node.Name;
        return snapshot;
    }

    public override async Task EnrichEventsAsync(SliceGroup<WorkLog, Guid> group, IQuerySession querySession,
        CancellationToken cancellation)
    {
        // Only a full page, which is what a shard that is catching up works through
        if (ReplayDelay > 0 && group.Slices.Sum(x => x.Events().Count) >= Topology.BatchSize / 2)
        {
            // A slow query and not a delay, because a real build has its connections in use
            await using var query = new NpgsqlCommand("select pg_sleep($1)") { Parameters = { new() { Value = ReplayDelay / 1000.0 } } };
            await using var reader = await querySession.ExecuteReaderAsync(query, cancellation);
        }
    }

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<WorkLog> slice)
    {
        foreach (var e in slice.Events().OfType<IEvent<WorkLogged>>().ToArray())
        {
            slice.AppendEvent(new WorkAnnounced(e.Data.Number, Guid.NewGuid(), Node.Name));
            slice.PublishMessage(new AnnounceWork(slice.TenantId, e.Data.Number, Guid.NewGuid(), Node.Name, CompositeModel.Announcing[0]));
        }

        return ValueTask.CompletedTask;
    }
}

public static class AnnounceWorkHandler
{
    private static readonly NpgsqlDataSource Main = NpgsqlDataSource.Create(Topology.ConnectionTo(Topology.Main));

    public static async Task Handle(AnnounceWork message)
    {
        await using var command = Main.CreateCommand(
            "insert into messages (tenant, number, effect_id, node, member) values ($1, $2, $3, $4, $5) on conflict do nothing");
        command.Parameters.AddWithValue(message.Tenant);
        command.Parameters.AddWithValue(message.Number);
        command.Parameters.AddWithValue(message.EffectId);
        command.Parameters.AddWithValue(message.Node);
        command.Parameters.AddWithValue(message.Member);
        await command.ExecuteNonQueryAsync();
    }
}
