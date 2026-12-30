using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;

namespace StaleActorCopies;

public record TabOpened(string TabId);

public record AmountAdded(int Amount);

public record TabClosed;

public record TabLookedAt;

/// <summary>The bar tab as an event-sourced actor. The stream's version is its fence</summary>
[WolverineIgnore]
[Actor("event-sourced-bar-tab")]
public class EventSourcedBarTab : EventSourcedActor
{
    public string Id { get; set; } = null!;
    public int Total { get; set; }

    public static TabOpened Start(OpenTab command) => new(command.TabId);

    public AmountAdded Handle(AddToTab command)
    {
        TabLedger.For(Id).AddedTo.Enqueue(Total);
        return new AmountAdded(command.Amount);
    }

    public (TabClosed, OutgoingMessages) Handle(SettleTab command)
    {
        TabLedger.For(Id).SettledAt.Enqueue(Total);
        MarkCompleted();
        return (new TabClosed(), [new TabSettled(Id, Total)]);
    }

    public TabLookedAt Handle(LookForTab command)
    {
        TabLedger.For(Id).Found.Enqueue(true);
        return new TabLookedAt();
    }

    public static void NotFound(AddToTab command) => TabLedger.For(command.TabId).Missed.Enqueue(nameof(AddToTab));

    public static void NotFound(SettleTab command) => TabLedger.For(command.TabId).Missed.Enqueue(nameof(SettleTab));

    public static void NotFound(LookForTab command) => TabLedger.For(command.TabId).Found.Enqueue(false);

    public void Apply(TabOpened e) => Id = e.TabId;

    public void Apply(AmountAdded e) => Total += e.Amount;

    public void Apply(TabClosed e)
    {
    }

    public void Apply(TabLookedAt e)
    {
    }
}
