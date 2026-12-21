# Actors: One Thing at a Time <Badge type="tip" text="7.0" />

Some things in a system get hit by many messages at the same time: an auction in its last minute, a device sending
readings, a shopping cart open in two browser tabs. Each of those messages reads some state, decides something and
writes the state back, and two of them doing that at once is a race.

An [actor](/guide/durability/actors) is Wolverine's answer for that case. It's a [saga](/guide/durability/sagas) that
lives in memory on exactly one node of your cluster and handles its messages strictly one at a time, in the order they
arrived. You write no locks and no retry policies just for concurrency errors, and one busy actor never holds up another.

::: tip
The big difference between an actor and a saga in Wolverine is that an actor instance stays in memory so that it's ready
to quickly handle any new requests without having to be loaded from storage on every request like a saga does. One of the 
use cases that inspired our actor feature was a system that needed to process a stream of messages to keep a live score
and status of an ongoing sports event (similar to ESPN's "Gamecast" feature that Jeremy loves to use even when watching
a game live).
:::

In this tutorial we'll build an auction as an actor, with a reminder that closes it when its time is up, and test both.
If you're coming from Microsoft Orleans or Akka.NET, read
[Wolverine for Orleans and Akka.NET Users](/introduction/from-orleans-and-akka) alongside this page.

## The Problem

An auction takes bids. A bid wins if it's higher than the current high bid:

1. Read the auction's high bid
2. Compare the new bid to it
3. Save the new high bid

Two bids that arrive together both read the same high bid at step 1, and both can win. The usual fixes are in the
[concurrency tutorial](/tutorials/concurrency): optimistic concurrency with retries, a lock on the row, or a queue that
handles one message at a time. They all work. With fifty bidders in the last minute, though, optimistic concurrency
means most bids lose the race and are retried, a row lock means fifty open transactions waiting on each other, and one
queue for every auction means a busy auction holds up all of the others.

What we want is one queue *per auction* and not have to incur the cost of loading information about the auction for every action while it's ongoing. That's an actor.

## Turning Actors On

Actors ship in their own NuGet package:

```bash
dotnet add package WolverineFx.Actors
```

They're opt in. `UseActors()` turns them on and says where they live:

<!-- snippet: sample_auction_bootstrapping -->
<a id='snippet-sample_auction_bootstrapping'></a>
```cs
builder.UseWolverine(opts =>
{
    // The actors' state, the registry of actors and their reminders all live
    // in the database, and in this application so do the slot queues
    opts.PersistMessagesWithPostgresql(connectionString, "auctions")
        .EnableMessageTransport(x => x.AutoProvision());

    opts.UseActors(actors =>
    {
        // Four slots. Each slot is owned by exactly one node at a time,
        // and every auction lives in one slot
        actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("auctions", 4));
    });
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Actors/actors_tutorial.cs#L32-L49' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_auction_bootstrapping' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Actors are built on [global partitioning](/guide/messaging/partitioning). The topology you give them is a fixed number
of *slots*. Every actor belongs to one slot, worked out from its identity, and every slot is owned by exactly one node
at a time. This sample puts its slots on PostgreSQL queues so that it needs nothing but a database. Rabbit MQ, Azure
Service Bus, Amazon SQS, Kafka and the other transports work the same way through their own `UseSharded...()` methods.

::: tip
Actors need nodes to own their slots, so Wolverine refuses them in the `MediatorOnly`, `Serverless` and
`ServerlessWithOutbox` durability modes. And an actor type in an application that never calls `UseActors()` stops
the application at startup. Wolverine won't quietly turn actors on for you.
:::

## Writing the Actor

Here are the messages:

<!-- snippet: sample_auction_messages -->
<a id='snippet-sample_auction_messages'></a>
```cs
public record OpenAuction(Guid AuctionId, string Item, decimal StartingPrice, DateTimeOffset ClosesAt);

public record PlaceBid(Guid AuctionId, string Bidder, decimal Amount);

// Number is this bid's place in line: the 1st, 2nd, 3rd... bid the auction handled
public record BidAccepted(Guid AuctionId, int Number, string Bidder, decimal Amount);
public record BidRejected(Guid AuctionId, string Bidder, decimal Amount, string Reason);

public record AuctionWon(Guid AuctionId, string Item, string Winner, decimal Amount);
public record AuctionExpired(Guid AuctionId, string Item);

// A reminder's message is always for the actor whose reminder it is, so it needs no id of its own
public record AuctionClosing;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Actors/Auction.cs#L8-L24' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_auction_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And the actor:

<!-- snippet: sample_auction_actor -->
<a id='snippet-sample_auction_actor'></a>
```cs
// The name is part of every auction's identity, actor://auction/{id}, so it's
// spelled out here and doesn't change when the class is renamed
[Actor("auction")]
public class Auction : Actor
{
    public Guid Id { get; set; }

    public string Item { get; set; } = "";
    public decimal HighBid { get; set; }
    public string? HighBidder { get; set; }
    public int Bids { get; set; }

    // Declares the reminder this method schedules, so saga-flow and describe-event-model can see it
    [Schedules(typeof(AuctionClosing), Reminder = "close")]
    public static Auction Start(OpenAuction command)
    {
        var auction = new Auction
        {
            Id = command.AuctionId,
            Item = command.Item,
            HighBid = command.StartingPrice
        };

        // Wake this auction up when it's over. The reminder is saved in the
        // same transaction as the auction itself
        auction.ScheduleReminder("close", new AuctionClosing(), command.ClosesAt);

        return auction;
    }

    // Bids for one auction run strictly one at a time, in the order they arrived,
    // so there's no race between "read the high bid" and "write the new one"
    public object Handle(PlaceBid bid)
    {
        Bids++;

        if (bid.Amount <= HighBid)
        {
            return new BidRejected(Id, bid.Bidder, bid.Amount, $"The high bid is {HighBid:N2}");
        }

        HighBid = bid.Amount;
        HighBidder = bid.Bidder;

        return new BidAccepted(Id, Bids, bid.Bidder, bid.Amount);
    }

    public object Handle(AuctionClosing closing)
    {
        // The auction is over. Completing an actor removes its reminders too
        MarkCompleted();

        return HighBidder is null
            ? new AuctionExpired(Id, Item)
            : new AuctionWon(Id, Item, HighBidder, HighBid);
    }

    // A bid for an auction that's already over, or never existed
    public static BidRejected NotFound(PlaceBid bid)
        => new(bid.AuctionId, bid.Bidder, bid.Amount, "The auction is closed");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Actors/Auction.cs#L26-L90' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_auction_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
This actor is stored in Wolverine's own saga tables for PostgreSQL, which always check the saga's version when they
save. An actor stored as a Marten, Polecat or Fisher document has to implement `JasperFx.IRevisioned` to get the same
check, and Wolverine refuses to start with one that doesn't. There's one in [Actors and Tenants](#actors-and-tenants)
below.
:::

If you've written a Wolverine saga, you already know all of this:

* **It's a saga.** `Start` creates it, `Handle` methods take the messages, `NotFound` takes a message for an auction
  that isn't there, and `MarkCompleted()` ends it. The messages find their auction by the saga conventions: the saga is
  called `Auction`, so Wolverine looks for an `AuctionId` on each message.
* **`[Actor("auction")]` names it.** Every actor has an identity like `actor://auction/{id}`. Give the type a name of
  its own, because renaming the class later would otherwise orphan every auction you've already stored.
* **No concurrency code.** `Handle(PlaceBid)` reads `HighBid` and writes it, with nothing around it. Only one message
  for this auction runs at a time, so nothing else can change `HighBid` in between.
* **The state is still saved every time.** After each message the auction is written to the database, in the same
  transaction as the messages it sends. The copy in memory saves the *load*, so the next bid doesn't read the database
  first. If the node dies, another node takes over the slot and loads the auction from the database.
* **The reminder closes it.** `ScheduleReminder("close", ...)` in `Start` puts a durable reminder in the database for
  the closing time. When it comes due, Wolverine puts an `AuctionClosing` message in this auction's own mailbox, so
  closing is in line with the bids and can't race the last one.

Sending a message to an actor is just sending a message:

```cs
await bus.SendAsync(new PlaceBid(auctionId, "Marge", 25m));
```

Wolverine works out which auction the bid is for, and sends it to the slot that owns that auction. On the node that
owns the slot the message never leaves the process.

The answer comes back the same way. `BidAccepted` and `BidRejected` are
[cascading messages](/guide/handlers/cascading), so they're published like anything else a handler returns, to whatever
handles or subscribes to them: a handler that pushes them to the bidder's browser over
[SignalR](/guide/messaging/transports/signalr), say. The tests below use a handler that does nothing but receive them.

::: warning
Send or publish messages to an actor. `InvokeAsync()` on a message for an actor still works, but it runs right there
and then, outside the actor's mailbox, so it isn't in line with the actor's other messages.
:::

## Fifty Bids at Once

Let's prove it. This test opens an auction and sends fifty bids at the same moment:

<!-- snippet: sample_bidding_all_at_once -->
<a id='snippet-sample_bidding_all_at_once'></a>
```cs
// Fifty bidders at the same moment
var session = await theHost.TrackActivity()
    .IncludeExternalTransports()
    .Timeout(30.Seconds())
    .ExecuteAndWaitAsync((IMessageContext context) =>
    {
        var bids = Enumerable.Range(1, 50)
            .Select(i => context.SendAsync(new PlaceBid(auctionId, $"bidder-{i}", 10m + i)).AsTask());

        return Task.WhenAll(bids);
    });

// Every bid got an answer, with no retries and no locks
var accepted = session.Executed.MessagesOf<BidAccepted>().OrderBy(x => x.Number).ToArray();
var rejected = session.Executed.MessagesOf<BidRejected>().ToArray();
(accepted.Length + rejected.Length).ShouldBe(50);

// No two bids were ever handled at the same time: each accepted bid has its
// own place in line, and beat the accepted bid before it
accepted.Select(x => x.Number).ShouldBeUnique();
accepted.Select(x => x.Amount).ShouldBe(accepted.Select(x => x.Amount).Order());
accepted.Select(x => x.Amount).ShouldBeUnique();

// And the highest bid is the last one accepted
accepted.Last().ShouldBe(accepted.Last() with { Bidder = "bidder-50", Amount = 60m });
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Actors/actors_tutorial.cs#L81-L109' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bidding_all_at_once' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Every bid gets one answer, accepted or rejected, and no bid is retried, because no bid ever lost a race. The
`Number` on each `BidAccepted` is the auction's own count of the bids it has handled. If two bids had ever run at the
same time they would have read the same count and the same high bid, and the test would see a number twice or an
accepted bid that didn't beat the one before it.

How many of the fifty are accepted changes from run to run. A bid of 30 is accepted if it arrives before the bid of
40 and rejected if it arrives after. An actor gives you *one at a time*, in the order the messages reached the
mailbox. It doesn't decide which of two bidders who clicked together got there first.

## Letting Time Pass

The reminder is an hour away, and a test shouldn't wait an hour. A
[tracked session](/guide/testing#letting-time-pass) can play the reminders and scheduled messages that come due in a
window of time:

<!-- snippet: sample_closing_an_auction_by_letting_time_pass -->
<a id='snippet-sample_closing_an_auction_by_letting_time_pass'></a>
```cs
[Fact]
public async Task the_auction_closes_itself_when_its_time_is_up()
{
    var auctionId = Guid.NewGuid();
    await sendAsync(new OpenAuction(auctionId, "Kettle", 10m, Noon.AddHours(1)));
    var session = await sendAsync(new PlaceBid(auctionId, "Marge", 25m));

    // 59 minutes later, nothing has happened
    session = await session.PlayScheduledMessagesAsync(advanceBy: 59.Minutes());
    session.Executed.MessagesOf<AuctionWon>().ShouldBeEmpty();

    // And on the hour the reminder fires
    session = await session.PlayScheduledMessagesAsync(advanceBy: 1.Minutes());
    session.Executed.SingleMessage<AuctionWon>()
        .ShouldBe(new AuctionWon(auctionId, "Kettle", "Marge", 25m));

    // A late bid finds no auction
    session = await sendAsync(new PlaceBid(auctionId, "Homer", 30m));
    session.Executed.SingleMessage<BidRejected>().Reason.ShouldBe("The auction is closed");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Actors/actors_tutorial.cs#L149-L172' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_closing_an_auction_by_letting_time_pass' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For this to work the test registers a `FakeTimeProvider` as the application's `TimeProvider`. Reminders run on that
clock, and `PlayScheduledMessagesAsync()` moves it. See
[Reminders](/guide/durability/actors#reminders) for recurring and cron reminders, and for the reminders you can
declare on the actor type with `[ActorReminder]`.

## Finding Your Actors

Wolverine keeps a registry of every actor in the `wolverine_actors` table. `IActorRegistry` reads it, and is also how
code outside the actors starts, stops and inspects them:

<!-- snippet: sample_auction_registry -->
<a id='snippet-sample_auction_registry'></a>
```cs
var registry = theHost.Services.GetRequiredService<IActorRegistry>();

// Open an auction through its own slot, and get its identity back
var auction = await registry.StartAsync(
    new OpenAuction(auctionId, "Teapot", 5m, Noon.AddDays(1)), token: token);

// actor://auction/{auctionId}
var snapshot = await registry.FindAsync(auction, token);

// Every open auction, a page at a time
var open = await registry.QueryAsync(new ActorQuery { Alias = "auction", Status = ActorStatus.Active }, token);

// What is this auction waiting for?
var reminders = await registry.RemindersAsync(auction, token);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Actors/actors_tutorial.cs#L118-L135' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_auction_registry' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The registry can also stop an actor, drop an idle one from memory, pause and resume one, and cancel, reschedule or fire
its reminders. All of those go through the actor's own mailbox, so an operator's action is in line with the actor's
own work like any other message. See [The Registry](/guide/durability/actors#the-registry).

## Actors and Tenants

In a multi-tenanted system the tenant is part of an actor's identity: `actor://{name}/{tenant}/{id}`. The same id in
two tenants is two different actors, each with its own state and its own mailbox.

Say the application runs auctions for several auction houses, and every house numbers its own lots. This time the
actor is a Marten document, in a store where every document belongs to a tenant:

<!-- snippet: sample_tenanted_actors_bootstrapping -->
<a id='snippet-sample_tenanted_actors_bootstrapping'></a>
```cs
builder.Services.AddMarten(m =>
{
    m.Connection(connectionString);
    m.DatabaseSchemaName = "lots";

    // Every auction house's lots in one table, told apart by their tenant id
    m.Policies.AllDocumentsAreMultiTenanted();
}).IntegrateWithWolverine(x => x.TransportSchemaName = "lots_queues");

builder.UseWolverine(opts =>
{
    opts.UseActors(actors =>
    {
        actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("lots", 4));
    });
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Actors/Tenants/tenanted_actors_tutorial.cs#L38-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tenanted_actors_bootstrapping' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The actor itself has nothing about tenants in it:

<!-- snippet: sample_tenanted_lot_actor -->
<a id='snippet-sample_tenanted_lot_actor'></a>
```cs
public record OpenLot(string LotId, decimal StartingPrice);

public record BidOnLot(string LotId, string Bidder, decimal Amount);

// Every auction house numbers its own lots, so "lot-1" exists in each of them.
// IRevisioned turns on Marten's version check for the Version every saga already
// has. Wolverine refuses a Marten, Polecat or Fisher document actor without it
[Actor("lot")]
public class Lot : Actor, IRevisioned
{
    public string Id { get; set; } = "";

    public decimal HighBid { get; set; }
    public string? HighBidder { get; set; }

    public static Lot Start(OpenLot command)
        => new() { Id = command.LotId, HighBid = command.StartingPrice };

    public void Handle(BidOnLot bid)
    {
        if (bid.Amount <= HighBid) return;

        HighBid = bid.Amount;
        HighBidder = bid.Bidder;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Actors/Tenants/Lot.cs#L7-L36' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tenanted_lot_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A message for a tenant's actor carries the tenant id, like any other
[message for a tenant](/tutorials/multi-tenancy):

<!-- snippet: sample_sending_to_a_tenants_actor -->
<a id='snippet-sample_sending_to_a_tenants_actor'></a>
```cs
private Task sendAsync(object message, string tenantId) => theHost.TrackActivity()
    .IncludeExternalTransports()
    .Timeout(30.Seconds())
    .ExecuteAndWaitAsync(context =>
        context.SendAsync(message, new DeliveryOptions { TenantId = tenantId }).AsTask());
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Actors/Tenants/tenanted_actors_tutorial.cs#L72-L80' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_sending_to_a_tenants_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A message handled *for* a tenant passes its tenant id on to the messages it sends, and Wolverine.HTTP's
[tenant detection](/guide/http/multi-tenancy) sets it for a request, so application code rarely writes
`DeliveryOptions` by hand like this test does.

Both houses can now have a `lot-1`:

<!-- snippet: sample_same_actor_id_in_two_tenants -->
<a id='snippet-sample_same_actor_id_in_two_tenants'></a>
```cs
// Both houses have a "lot-1"
await sendAsync(new OpenLot("lot-1", 100m), "eastside");
await sendAsync(new OpenLot("lot-1", 5m), "westside");

// A bid goes to the lot of the tenant it was sent for
await sendAsync(new BidOnLot("lot-1", "Marge", 150m), "eastside");
await sendAsync(new BidOnLot("lot-1", "Homer", 20m), "westside");

var store = theHost.Services.GetRequiredService<IDocumentStore>();

await using var eastside = store.QuerySession("eastside");
(await eastside.LoadAsync<Lot>("lot-1", token))!.HighBidder.ShouldBe("Marge");

await using var westside = store.QuerySession("westside");
(await westside.LoadAsync<Lot>("lot-1", token))!.HighBidder.ShouldBe("Homer");

// The tenant is part of the actor's identity: actor://{name}/{tenant}/{id}
var registry = theHost.Services.GetRequiredService<IActorRegistry>();
var snapshot = await registry.FindAsync(new Uri("actor://lot/eastside/lot-1"), token);

// One auction house's lots
var lots = await registry.QueryAsync(new ActorQuery { Alias = "lot", TenantId = "eastside" }, token);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Actors/Tenants/tenanted_actors_tutorial.cs#L87-L112' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_same_actor_id_in_two_tenants' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A tenant's actors are spread over all of the slots, like everyone else's. If you'd rather keep one tenant's actors
together on one node, each still with its own mailbox, use `[Actor("lot", TenantPlacement = true)]`. See
[Identity and Placement](/guide/durability/actors#identity-and-placement).

## What Happens Across Nodes

Nothing in the code above knows how many nodes there are. With one node, it owns all four slots. Start a second node
and Wolverine moves some of the slots over to it:

1. The old owner stops taking messages for the slot and lets the messages already running finish
2. It forgets every actor in that slot
3. The new owner starts listening to the slot's queue, and loads each actor from the database when its next message
   arrives

A message sent from any node goes to the queue of the slot that owns the actor, so senders never need to know where an
actor is. If a node dies outright, its slots are reassigned by the same
[agent assignment](/tutorials/leader-election) that Wolverine uses for everything else, and the messages waiting in the
slot's durable queue are handled by the new owner.

The guarantee underneath all of this is the saga's version check. If two nodes ever did hold the same auction for a
moment, the second one to save would fail that check, throw its copy away and run the message again against the saved
state. That's why Wolverine refuses an actor whose storage has no such check.

## When to Use an Actor

| You have | Use |
|---|---|
| Many messages for the *same* thing at the same time, and each must see the last one's result | An actor |
| A workflow that mostly waits: for a reply, a person or a timeout | A plain [saga](/guide/durability/saga-tutorial) |
| A saga that many replies come back to at once | An actor, see [fan-in](/guide/durability/saga-fan-in) |
| An occasional clash between two users editing one record | [Optimistic concurrency](/tutorials/concurrency) and a retry |
| Messages that only need to be in order per customer or per tenant, with no state kept between them | [Partitioned queues](/guide/messaging/partitioning) |
| Long work for one thing that reports progress and can be cancelled | An actor with [steps](/guide/durability/actors#long-running-work) |

An actor costs something a saga doesn't: slots that nodes have to own, and memory for every actor that's awake. For a
workflow that handles a message a day, a plain saga is simpler and just as correct.

## Next Steps

* [Actors](/guide/durability/actors) is the reference for everything here, plus idle timeouts, tenants,
  [event-sourced actors](/guide/durability/actors#event-sourced-actors) and actors in EF Core
* [Long-Running Work](/guide/durability/actors#long-running-work) covers imports and backfills as actors, with progress
  and cancellation
* [Building Sagas](/guide/durability/saga-tutorial) covers the conventions an actor shares with every saga
* [Dealing with Concurrency](/tutorials/concurrency) covers the other tools, for when an actor is more than you need
