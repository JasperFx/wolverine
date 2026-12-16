using Wolverine;
using Wolverine.Attributes;

namespace CoreTests.Persistence.Sagas.ChildSagas;

// GH-5669. Three generations: an Expedition starts Legs, each Leg starts Checkpoints. A Leg is a child and a parent

public record StartExpedition(Guid ExpeditionId, int Legs, int CheckpointsPerLeg);
public record ExpeditionFinished(Guid ExpeditionId, int LegsCompleted, int LegsFailed);
public record CallOffExpedition(Guid ExpeditionId, string Reason);

[WolverineIgnore]
public class Expedition : Saga
{
    public Guid Id { get; set; }
    public int LegsCompleted { get; set; }
    public int LegsFailed { get; set; }

    public static (Expedition, OutgoingMessages) Start(StartExpedition command)
    {
        var expedition = new Expedition { Id = command.ExpeditionId };
        var legs = new OutgoingMessages();
        for (var i = 0; i < command.Legs; i++)
        {
            legs.Add(expedition.StartChild<Leg>(new StartLeg(Guid.NewGuid(), command.CheckpointsPerLeg)));
        }

        return (expedition, legs);
    }

    public ExpeditionFinished? Handle(ChildSagaCompleted<Leg> leg)
    {
        LegsCompleted++;
        return finishWhenAllAreBack();
    }

    public ExpeditionFinished? Handle(ChildSagaFailed<Leg> leg)
    {
        LegsFailed++;
        return finishWhenAllAreBack();
    }

    public OutgoingMessages Handle(CallOffExpedition command)
    {
        MarkCompleted();
        return CancelChildren(command.Reason);
    }

    private ExpeditionFinished? finishWhenAllAreBack()
    {
        if (HasRunningChildren()) return null;

        MarkCompleted();
        return new ExpeditionFinished(Id, LegsCompleted, LegsFailed);
    }
}

public record StartLeg(Guid LegId, int Checkpoints);

[WolverineIgnore]
public class Leg : Saga
{
    public Guid Id { get; set; }
    public int Reached { get; set; }
    public string? CancelledBecause { get; set; }

    public static (Leg, OutgoingMessages) Start(StartLeg command)
    {
        var leg = new Leg { Id = command.LegId };
        var checkpoints = new OutgoingMessages();
        for (var i = 0; i < command.Checkpoints; i++)
        {
            checkpoints.Add(leg.StartChild<Checkpoint>(new StartCheckpoint(Guid.NewGuid())));
        }

        return (leg, checkpoints);
    }

    public void Handle(ChildSagaCompleted<Checkpoint> checkpoint)
    {
        Reached++;
        if (!HasRunningChildren()) MarkCompleted();
    }

    // One missed checkpoint fails the leg. Completing it cancels the checkpoints still running
    public void Handle(ChildSagaFailed<Checkpoint> checkpoint) => MarkFailed($"Missed checkpoint {checkpoint.ChildId}");

    // The leg decides what its expedition's cancellation means: it keeps why, and completes. Its own running
    // checkpoints are then cancelled by Wolverine
    public void Handle(CancelChildSaga<Leg> cancel)
    {
        CancelledBecause = cancel.Reason;
        LegLog.Cancelled[Id] = cancel.Reason;
        MarkCompleted();
    }
}

public record StartCheckpoint(Guid CheckpointId);
public record ReachCheckpoint(Guid CheckpointId);
public record MissCheckpoint(Guid CheckpointId);

[WolverineIgnore]
public class Checkpoint : Saga
{
    public Guid Id { get; set; }

    public static Checkpoint Start(StartCheckpoint command) => new() { Id = command.CheckpointId };

    public void Handle(ReachCheckpoint _) => MarkCompleted();

    public void Handle(MissCheckpoint _) => MarkFailed("Missed");
}

[WolverineIgnore]
public static class LegLog
{
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string?> Cancelled = new();

    public static void Handle(ExpeditionFinished finished) { }
}
