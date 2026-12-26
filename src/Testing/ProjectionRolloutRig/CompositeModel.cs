using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Wolverine;

namespace ProjectionRolloutRig;

/// <summary>
///     The same work, counted by a composite projection of twelve members in four stages (ROLLOUT_COMPOSITE=1). It has the
///     name of the single projection, so that everything around it stays the same.
/// </summary>
/// <remarks>
///     Three members have side effects, in stage 1, 2 and 4. Each has them for every event, so an event whose side
///     effects come from one version for one member and from the other version for another member is found out.
///     A composite that starts from nothing replays what is there already without side effects, as every composite does. So
///     the ones of the history are not expected here.
/// </remarks>
public static class CompositeModel
{
    public static readonly bool IsUsed = Topology.Number("ROLLOUT_COMPOSITE", 0) == 1;

    /// <summary>Members that publish a message for each event, besides the one that appends an event too</summary>
    public static readonly string[] Announcing = ["WorkLogs", "Detail", "Ledger"];

    /// <summary>The tables with a document for each stream that counts its events</summary>
    public static readonly string[] CountingTables = ["worklog", "workdetail", "worksearch"];

    /// <summary>The tables with one document for each tenant that counts all of its events, through two or three stages</summary>
    public static readonly string[] OverviewTables = ["tensoverview", "hundredsoverview", "remainderoverview"];

    public static void Add(StoreOptions m, Release release)
    {
        m.Policies.AllDocumentsAreMultiTenanted();

        m.Projections.CompositeProjectionFor(WorkLogProjection.ProjectionName, p =>
        {
            p.Version = release.Version;
            p.Options.BatchSize = Topology.BatchSize;
            if (release.Held) p.Options.StartWhenReleased();

            p.Add(new WorkLogProjection());
            p.Add(new GroupProjection<ByTens>("ByTens", x => $"tens-{x / 10 % 50}"));
            p.Add(new GroupProjection<ByHundreds>("ByHundreds", x => $"hundreds-{x / 100 % 50}"));
            p.Add(new GroupProjection<ByRemainder>("ByRemainder", x => $"remainder-{x % 7}"));

            p.Add(new WorkDetailProjection(), 2);
            p.Add(new RollUpProjection<ByTens, TensTotal>("TensTotal", x => $"part-{x[^1]}"), 2);
            p.Add(new RollUpProjection<ByHundreds, HundredsTotal>("HundredsTotal", x => $"part-{x[^1]}"), 2);

            p.Add(new RollUpProjection<TensTotal, TensOverview>("TensOverview", _ => "all"), 3);
            p.Add(new RollUpProjection<HundredsTotal, HundredsOverview>("HundredsOverview", _ => "all"), 3);
            p.Add(new RollUpProjection<ByRemainder, RemainderOverview>("RemainderOverview", _ => "all"), 3);

            p.Add(new WorkSearchProjection(), 4);
            p.Add(new LedgerProjection(), 4);

            if (Topology.KeepsWhicheverIsServed) p.KeepPriorVersion();
            else if (release.Prior is { } prior) p.KeepPriorVersion(prior);
        });
    }

    internal static void Announce<TDoc>(IEventSlice<TDoc> slice, string member)
    {
        foreach (var e in slice.Events().OfType<IEvent<WorkLogged>>().ToArray())
        {
            slice.PublishMessage(new AnnounceWork(slice.TenantId, e.Data.Number, Guid.NewGuid(), Node.Name, member));
        }
    }
}

public interface ICountsWork
{
    int Count { get; }
}

/// <summary>A document for each stream, made from the one of the stage before</summary>
public class WorkDetail : ICountsWork
{
    public Guid Id { get; set; }
    public int Count { get; set; }
}

public partial class WorkDetailProjection : MultiStreamProjection<WorkDetail, Guid>
{
    public WorkDetailProjection()
    {
        Name = "Detail";
        Identity<Updated<WorkLog>>(x => x.Entity.Id);
        Identity<IEvent<WorkLogged>>(x => x.StreamId);
    }

    public override (WorkDetail?, ActionType) DetermineAction(WorkDetail? snapshot, Guid identity, IReadOnlyList<IEvent> events)
    {
        snapshot ??= new WorkDetail { Id = identity };
        foreach (var log in events.Select(x => x.Data).OfType<Updated<WorkLog>>()) snapshot.Count = log.Entity.Count;
        return (snapshot, ActionType.Store);
    }

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<WorkDetail> slice)
    {
        CompositeModel.Announce(slice, "Detail");
        return ValueTask.CompletedTask;
    }
}

public class WorkSearch : ICountsWork
{
    public Guid Id { get; set; }
    public int Count { get; set; }
}

public partial class WorkSearchProjection : MultiStreamProjection<WorkSearch, Guid>
{
    public WorkSearchProjection()
    {
        Name = "Search";
        Identity<Updated<WorkDetail>>(x => x.Entity.Id);
    }

    public override (WorkSearch?, ActionType) DetermineAction(WorkSearch? snapshot, Guid identity, IReadOnlyList<IEvent> events)
    {
        snapshot ??= new WorkSearch { Id = identity };
        foreach (var detail in events.Select(x => x.Data).OfType<Updated<WorkDetail>>()) snapshot.Count = detail.Entity.Count;
        return (snapshot, ActionType.Store);
    }
}

/// <summary>Everything of a tenant in one document, in the last stage and with side effects</summary>
public class Ledger
{
    public string Id { get; set; } = "";
    public int Count { get; set; }
    public int Tens { get; set; }
}

public partial class LedgerProjection : MultiStreamProjection<Ledger, string>
{
    public LedgerProjection()
    {
        Name = "Ledger";
        Identity<Updated<TensOverview>>(_ => "ledger");
        Identity<WorkLogged>(_ => "ledger");
    }

    public override (Ledger?, ActionType) DetermineAction(Ledger? snapshot, string identity, IReadOnlyList<IEvent> events)
    {
        snapshot ??= new Ledger { Id = identity };
        foreach (var e in events)
        {
            if (e.Data is WorkLogged) snapshot.Count++;
            if (e.Data is Updated<TensOverview> tens) snapshot.Tens = tens.Entity.Count;
        }

        return (snapshot, ActionType.Store);
    }

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<Ledger> slice)
    {
        CompositeModel.Announce(slice, "Ledger");
        return ValueTask.CompletedTask;
    }
}

/// <summary>Counts for a part of the work, and what a later stage makes of those counts</summary>
public abstract class WorkGroup : ICountsWork
{
    public string Id { get; set; } = "";
    public int Count { get; set; }
    public Dictionary<string, int> Parts { get; set; } = new();
}

public class ByTens : WorkGroup;
public class ByHundreds : WorkGroup;
public class ByRemainder : WorkGroup;
public class TensTotal : WorkGroup;
public class HundredsTotal : WorkGroup;
public class TensOverview : WorkGroup;
public class HundredsOverview : WorkGroup;
public class RemainderOverview : WorkGroup;

public partial class GroupProjection<T> : MultiStreamProjection<T, string> where T : WorkGroup, new()
{
    public GroupProjection(string name, Func<int, string> key)
    {
        Name = name;
        Identity<WorkLogged>(x => key(x.Number));
        Identity<WorkImported>(x => key(x.Number));
    }

    public override (T?, ActionType) DetermineAction(T? snapshot, string identity, IReadOnlyList<IEvent> events)
    {
        snapshot ??= new T { Id = identity };
        snapshot.Count += events.Count(x => x.Data is WorkLogged or WorkImported);
        return (snapshot, ActionType.Store);
    }
}

public partial class RollUpProjection<TPart, T> : MultiStreamProjection<T, string>
    where TPart : WorkGroup where T : WorkGroup, new()
{
    public RollUpProjection(string name, Func<string, string> key)
    {
        Name = name;
        Identity<Updated<TPart>>(x => key(x.Entity.Id));
    }

    public override (T?, ActionType) DetermineAction(T? snapshot, string identity, IReadOnlyList<IEvent> events)
    {
        snapshot ??= new T { Id = identity };
        foreach (var part in events.Select(x => x.Data).OfType<Updated<TPart>>()) snapshot.Parts[part.Entity.Id] = part.Entity.Count;
        snapshot.Count = snapshot.Parts.Values.Sum();
        return (snapshot, ActionType.Store);
    }
}
