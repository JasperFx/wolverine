using System.Collections.Concurrent;
using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.Tracking;

namespace StaleActorCopies;

// GH-7110. Two nodes own a slot for a while, each with its own copy of an actor. What the slower one does with its copy,
// after the other node changed or completed the actor, is the same for every store actors can be kept in. The file is
// linked into the test project of each store.
//
// The other node is played by InvokeAsync(), which runs a message outside the actor's mailbox against what is stored, and
// leaves the copy in memory as it was
public abstract class a_stale_copy_of_an_actor : IAsyncLifetime
{
    protected readonly string theTab = $"tab-{Guid.NewGuid():N}"[..16];
    protected IHost theHost = null!;

    /// <summary>A started application with one actor type that handles the tab's messages, and TabNotices</summary>
    protected abstract Task<IHost> startAsync();

    public virtual async ValueTask InitializeAsync()
    {
        theHost = await startAsync();
    }

    public virtual async ValueTask DisposeAsync()
    {
        if (theHost == null) return;
        await theHost.StopAsync();
        theHost.Dispose();
    }

    /// <summary>Handled in the actor's mailbox, by the copy this node keeps in memory</summary>
    protected Task handledHereAsync(object message) => theHost.TrackActivity().IncludeExternalTransports()
        .Timeout(30.Seconds()).DoNotAssertOnExceptionsDetected().SendMessageAndWaitAsync(message);

    private Task handledByTheOtherNodeAsync(object message) => theHost.TrackActivity().Timeout(30.Seconds())
        .InvokeMessageAndWaitAsync(message);

    protected async Task givenThisNodeHoldsATabOfAsync(int total)
    {
        await handledHereAsync(new OpenTab(theTab));
        await handledHereAsync(new AddToTab(theTab, total));
    }

    [Fact]
    public async Task completing_the_actor_from_a_stale_copy_does_not_lose_what_the_other_node_saved()
    {
        await givenThisNodeHoldsATabOfAsync(1);
        await handledByTheOtherNodeAsync(new AddToTab(theTab, 10));

        await handledHereAsync(new SettleTab(theTab));

        // A stale copy is refused, and the message runs again on the stored actor. An event store brings its copy up to
        // date before it hands it out
        TabLedger.For(theTab).SettledAt.Last().ShouldBe(11);
        TabLedger.For(theTab).Announced.ShouldBe([11]);
        await theTabShouldBeGoneAsync();
    }

    [Fact]
    public async Task saving_a_stale_copy_does_not_bring_back_an_actor_the_other_node_completed()
    {
        await givenThisNodeHoldsATabOfAsync(1);
        await handledByTheOtherNodeAsync(new SettleTab(theTab));

        await handledHereAsync(new AddToTab(theTab, 5));

        TabLedger.For(theTab).Missed.ShouldBe([nameof(AddToTab)]);
        await theTabShouldBeGoneAsync();
    }

    [Fact]
    public async Task completing_a_stale_copy_does_not_complete_an_actor_the_other_node_completed_again()
    {
        await givenThisNodeHoldsATabOfAsync(1);
        await handledByTheOtherNodeAsync(new SettleTab(theTab));

        await handledHereAsync(new SettleTab(theTab));

        TabLedger.For(theTab).Announced.ShouldBe([1]);
        TabLedger.For(theTab).Missed.ShouldBe([nameof(SettleTab)]);
        await theTabShouldBeGoneAsync();
    }

    [Fact]
    public async Task a_copy_that_is_up_to_date_is_saved_and_completed_without_a_retry()
    {
        await givenThisNodeHoldsATabOfAsync(1);
        await handledHereAsync(new AddToTab(theTab, 2));
        await handledHereAsync(new AddToTab(theTab, 3));

        await handledHereAsync(new SettleTab(theTab));

        TabLedger.For(theTab).AddedTo.ShouldBe([0, 1, 3]);
        TabLedger.For(theTab).SettledAt.ShouldBe([6]);
        TabLedger.For(theTab).Announced.ShouldBe([6]);
        await theTabShouldBeGoneAsync();
    }

    // Asked of what is stored, by a message no copy in memory answers
    protected async Task theTabShouldBeGoneAsync()
    {
        await handledByTheOtherNodeAsync(new LookForTab(theTab));
        TabLedger.For(theTab).Found.ShouldBe([false]);
    }
}

/// <summary>For an actor kept as a document or a row, which leaves nothing behind when it completes</summary>
public abstract class a_stale_copy_of_a_stored_actor : a_stale_copy_of_an_actor
{
    [Fact]
    public async Task an_actor_that_completed_can_be_started_again()
    {
        await givenThisNodeHoldsATabOfAsync(1);
        await handledHereAsync(new SettleTab(theTab));

        await givenThisNodeHoldsATabOfAsync(7);
        await handledHereAsync(new SettleTab(theTab));

        TabLedger.For(theTab).Announced.ShouldBe([1, 7]);
        await theTabShouldBeGoneAsync();
    }
}

public record OpenTab([property: SagaIdentity] string TabId);

public record AddToTab([property: SagaIdentity] string TabId, int Amount);

public record SettleTab([property: SagaIdentity] string TabId);

public record LookForTab([property: SagaIdentity] string TabId);

/// <summary>Sent by the message that settles a tab, when its transaction commits</summary>
public record TabSettled(string TabId, int Total);

/// <summary>What happened to one tab in this process, failed attempts included</summary>
public class TabLedger
{
    private static readonly ConcurrentDictionary<string, TabLedger> _all = new();

    public static TabLedger For(string tabId) => _all.GetOrAdd(tabId, _ => new TabLedger());

    /// <summary>The total each attempt to add to the tab found</summary>
    public ConcurrentQueue<int> AddedTo { get; } = new();

    /// <summary>The total each attempt to settle the tab found</summary>
    public ConcurrentQueue<int> SettledAt { get; } = new();

    /// <summary>The settlements that committed</summary>
    public ConcurrentQueue<int> Announced { get; } = new();

    /// <summary>The messages that found no tab</summary>
    public ConcurrentQueue<string> Missed { get; } = new();

    public ConcurrentQueue<bool> Found { get; } = new();
}

[WolverineIgnore]
public static class TabNotices
{
    public static void Handle(TabSettled settled) => TabLedger.For(settled.TabId).Announced.Enqueue(settled.Total);
}

/// <summary>A bar tab: amounts are added to it, and settling it completes the actor and announces the total</summary>
[WolverineIgnore]
[Actor("bar-tab")]
public class BarTab : Actor, IRevisioned
{
    public string Id { get; set; } = null!;
    public int Total { get; set; }

    public static BarTab Start(OpenTab command) => new() { Id = command.TabId };

    public void Handle(AddToTab command)
    {
        TabLedger.For(Id).AddedTo.Enqueue(Total);
        Total += command.Amount;
    }

    public TabSettled Handle(SettleTab command)
    {
        TabLedger.For(Id).SettledAt.Enqueue(Total);
        MarkCompleted();
        return new TabSettled(Id, Total);
    }

    public void Handle(LookForTab command) => TabLedger.For(Id).Found.Enqueue(true);

    public static void NotFound(AddToTab command) => TabLedger.For(command.TabId).Missed.Enqueue(nameof(AddToTab));

    public static void NotFound(SettleTab command) => TabLedger.For(command.TabId).Missed.Enqueue(nameof(SettleTab));

    public static void NotFound(LookForTab command) => TabLedger.For(command.TabId).Found.Enqueue(false);
}
