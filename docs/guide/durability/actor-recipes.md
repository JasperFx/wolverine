# Actor Recipes <Badge type="tip" text="7.5" />

<!-- Jeremy to review -->
Two things people ask of [actors](/guide/durability/actors) are a matter of putting the pieces Wolverine already has
together:

* [Following an actor from a browser](#following-an-actor-from-a-browser) or a mobile app without polling, including
  the progress of a long-running step
* [Callback tokens](#callback-tokens), for when an actor hands work to something outside Wolverine, such as a person
  who has to approve something or a payment provider's webhook, and needs the answer later

Both are recipes. The code on this page is ordinary application code built on documented features, and you can change
any part to suit your application. The samples are real code that runs:
the specifications at the end of each section are run against them.

## Following an Actor from a Browser {#following-an-actor-from-a-browser}

<!-- Jeremy to review -->
Let's say a customer has an order page open and you want the page to change when the order ships. Without this, the
page has to keep asking. With Wolverine's [SignalR transport](/guide/messaging/transports/signalr), the order can tell
the page instead:

1. The actor publishes its change as a [cascaded message](/guide/handlers/cascading), addressed to a SignalR group named
   for the actor. A cascaded message is only sent once the actor's state was saved
2. A client joins the actor's group by calling a method on your SignalR hub, and that method checks that this user may
   see this actor before it lets the connection in
3. A long-running step reports its progress to an `IActorProgressObserver`, which sends it to the same kind of group

The actor first. The group is named by the actor's identity, so nothing has to keep a list of group names:

<!-- snippet: sample_actor_push_order -->
<a id='snippet-sample_actor_push_order'></a>
```cs
public record PlaceOrder(Guid OrderId, string CustomerId);

public record ShipOrder(Guid OrderId);

// Pushed to every client following the order
public record OrderStatusChanged(Guid OrderId, string Status) : WebSocketMessage;

[Actor("order")]
public class Order : Actor
{
    public Guid Id { get; set; }
    public string CustomerId { get; set; } = "";
    public string Status { get; set; } = "placed";

    // One SignalR group for each actor, named by the actor's identity: actor://order/{id}
    public static string GroupFor(Guid orderId) => ActorIdentity.UriFor("order", orderId).ToString();

    public static Order Start(PlaceOrder command) => new() { Id = command.OrderId, CustomerId = command.CustomerId };

    public SignalRMessage<OrderStatusChanged> Handle(ShipOrder command)
    {
        Status = "shipped";

        // Cascaded, so it is sent only once the order's new state was saved
        return new OrderStatusChanged(Id, Status).ToWebSocketGroup(GroupFor(Id));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Recipes/ClientPush.cs#L20-L50' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_push_order' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Then tell Wolverine to send every `WebSocketMessage` through SignalR, and to use a hub of your own. The hub is where the
methods that join a client to a group go:

<!-- snippet: sample_actor_push_configuration -->
<a id='snippet-sample_actor_push_configuration'></a>
```cs
// A hub of the application's own, for the methods that join a client to an actor's group
opts.UseSignalR<UpdatesHub>();

// Every WebSocketMessage goes out through SignalR
opts.Publish(x =>
{
    x.MessagesImplementing<WebSocketMessage>();
    x.ToSignalR();
});

// Hears the progress of every long-running step
opts.Services.AddSingleton<IActorProgressObserver, PushImportProgress>();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Recipes/pushing_an_actors_changes_to_clients.cs#L100-L115' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_push_configuration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Map the hub as you would any [custom hub](/guide/messaging/transports/signalr#custom-hubs), with
`app.MapWolverineSignalRHub<UpdatesHub>("/updates")`.

The hub itself is a `WolverineHub` with a method for each kind of actor a client can follow:

<!-- snippet: sample_actor_push_hub -->
<a id='snippet-sample_actor_push_hub'></a>
```cs
// The hub the clients connect to. It is still a WolverineHub, so messages sent over the connection reach their
// Wolverine handlers as before
[Authorize]
public class UpdatesHub(SignalRTransport endpoint, IActorRegistry registry) : WolverineHub(endpoint)
{
    // Called by the client: connection.invoke("WatchOrder", orderId)
    public async Task<OrderStatusChanged> WatchOrder(Guid orderId)
    {
        // The application's own rule: customers follow only their own orders. An order that isn't there is refused in
        // the same words, so guessing ids tells nobody anything
        var order = await registry.StateAsync<Order>(orderId);
        if (order == null || order.CustomerId != Context.UserIdentifier)
        {
            throw new HubException("You can't follow this order");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, Order.GroupFor(orderId));

        // Read again now that the connection is in the group, and answer with where the order stands. A change saved
        // between the first read and the join would otherwise be missed
        order = await registry.StateAsync<Order>(orderId);
        return new OrderStatusChanged(orderId, order?.Status ?? "gone");
    }

    public Task StopWatchingOrder(Guid orderId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, Order.GroupFor(orderId));

    // The same for an import: only the user who started it follows its progress
    public async Task WatchImport(Guid importId)
    {
        var import = await registry.StateAsync<CsvImport>(importId);
        if (import == null || import.StartedBy != Context.UserIdentifier)
        {
            throw new HubException("You can't follow this import");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, CsvImport.GroupFor(importId));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Recipes/ClientPush.cs#L52-L94' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_push_hub' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the browser that's a few lines with the
[SignalR JavaScript client](https://learn.microsoft.com/en-us/aspnet/core/signalr/javascript-client). Wolverine sends
each message as a raw JSON string with the message's name in `type` and the message in `data`, as described in
[Interacting with the Server from the Browser](/guide/messaging/transports/signalr#interacting-with-the-server-from-the-browser):

```js
const connection = new signalR.HubConnectionBuilder().withUrl("/updates").withAutomaticReconnect().build();

connection.on("ReceiveMessage", json => {
    const message = JSON.parse(json);
    if (message.type === "order_status_changed") showStatus(message.data.status);
});

// Follow the order, and start from where it stands right now
const follow = async () => showStatus((await connection.invoke("WatchOrder", orderId)).status);

// A new connection is in no groups, so follow again after every reconnect
connection.onreconnected(follow);

await connection.start();
await follow();
```

What to know about it:

* **Do the check.** Anybody who is signed in can call `WatchOrder` with any id, so the hub method is the only thing
  between a user and somebody else's order. The sample compares the order's customer to the connection's user. Refuse
  an actor that doesn't exist in the same words as one the user may not see, or the answer tells a caller which ids
  are real
* **The check can be in an ordinary handler.** The sample uses a hub method because it answers its caller directly. A
  message handler can find out who sent it a message over SignalR by taking a
  [`SignalRCaller?`](/guide/messaging/transports/signalr#reading-the-caller) parameter
* **Join first, then read.** The hub method adds the connection to the group and only then reads the state it answers
  with. The other way round, a change saved between the read and the join is never seen. Doing it in this order means
  the client can be pushed a change it already has, so make what you push safe to apply twice: send the new state, not
  a difference
* **Delivery is best effort.** The SignalR endpoint is never durable. A push goes to whoever is connected to the group
  at that moment and is kept for nobody, and if a node dies between saving the actor and sending the message, that push
  is gone. That's fine as long as the client treats the actor's saved state as the truth and pushes as a hint that it
  changed, which is why the hub method answers with the state and the client calls it again after a reconnect
* **The actor knows nothing about who is watching.** Group membership lives in SignalR, not in the actor's state, so
  following an actor never changes it and never wakes it. `StateAsync()` reads the
  [saved state](/guide/durability/actors#reading-an-actor-s-state) without going through the mailbox
* **More than one node needs a backplane.** An actor runs on the one node that owns it, and a client is connected to
  whichever node the load balancer picked. SignalR only reaches the connections of other nodes through a backplane:
  [Azure SignalR](/guide/messaging/transports/signalr#configuring-the-server) with `UseAzureSignalR()`, or SignalR's
  own Redis backplane
* **A message from a handler that fails is never sent.** That's how cascading works everywhere in Wolverine, and it's
  what "once the actor's state was saved" rests on
* An [event-sourced actor](/guide/durability/actors#event-sourced-actors) can't be read with `StateAsync()`. Check and
  answer from a projection or the stream instead

### The Progress of a Long-Running Step {#the-progress-of-a-long-running-step}

<!-- Jeremy to review -->
An HTTP endpoint that starts a [long-running step](/guide/durability/actors#long-running-work) answers `202 Accepted`
with the `Location` of a status endpoint, and the client is expected to
[poll it](/guide/durability/actors#polling-a-step-over-http). The same group per actor lets the client that started the
work watch it instead. Here's an import that remembers who started it:

<!-- snippet: sample_actor_push_import -->
<a id='snippet-sample_actor_push_import'></a>
```cs
// The body of POST /imports
public record StartImport(Guid Id, int Rows);

public record StartCsvImport(Guid Id, string StartedBy, int Rows);

public record RunCsvImport(Guid Id);

// Pushed to the clients following the import
public record ImportProgressed(Guid ImportId, string State, long Processed, long? Total) : WebSocketMessage;

public static class ImportEndpoints
{
    // Answers 202 Accepted with the Location of the status endpoint Wolverine generates. The cascaded starting message
    // starts the import in its own slot
    [Authorize]
    [WolverinePost("/imports")]
    public static (AcceptedOperation<CsvImport>, StartCsvImport) Start(StartImport request, ClaimsPrincipal user) =>
        (new AcceptedOperation<CsvImport>(request.Id),
            new StartCsvImport(request.Id, user.FindFirstValue(ClaimTypes.NameIdentifier)!, request.Rows));
}

[Actor("csv-import")]
public class CsvImport : Actor
{
    public Guid Id { get; set; }
    public string StartedBy { get; set; } = "";
    public int Rows { get; set; }

    public static string GroupFor(Guid importId) => ActorIdentity.UriFor("csv-import", importId).ToString();

    public static (CsvImport, RunCsvImport) Start(StartCsvImport command) =>
        (new CsvImport { Id = command.Id, StartedBy = command.StartedBy, Rows = command.Rows }, new RunCsvImport(command.Id));

    // One long-running step. What it reports is what the clients are pushed
    public async Task Handle(RunCsvImport command, ActorStep step, IImportSource source)
    {
        var imported = 0;
        await foreach (var _ in source.ReadRowsAsync(Id, Rows, step.Cancellation))
        {
            // Import the row...
            step.Report(++imported, Rows);
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Recipes/ClientPush.cs#L96-L143' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_push_import' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Every step's progress goes to the `IActorProgressObserver`s registered in the container. This one turns an import's
progress into a message of the application's own and sends it to the import's group. The `ActorProgress` carries the
actor's identity, which is the group's name:

<!-- snippet: sample_actor_push_progress -->
<a id='snippet-sample_actor_push_progress'></a>
```cs
// Registered in the container: services.AddSingleton<IActorProgressObserver, PushImportProgress>()
public class PushImportProgress(IWolverineRuntime runtime) : IActorProgressObserver
{
    public ValueTask OnProgressAsync(ActorProgress progress)
    {
        // The steps of every actor type are reported here. Only the imports are pushed
        if (!ActorIdentity.TryParse(new Uri(progress.ActorUri), out var alias, out _, out var id) || alias != "csv-import")
        {
            return ValueTask.CompletedTask;
        }

        // A message of the application's own: an ActorProgress also carries the node and the text of a failure
        var message = new ImportProgressed(Guid.Parse(id), progress.Transition.ToString(), progress.Processed, progress.Total);

        // The group is named by the actor's identity, which is what the progress carries. This isn't a handler, so
        // there is no transaction to wait for: the message is sent right away
        return new MessageBus(runtime).PublishAsync(message.ToWebSocketGroup(progress.ActorUri));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Recipes/ClientPush.cs#L151-L173' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_push_progress' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`WatchImport` on the hub above lets in only the user who started the import. The client's side goes like this:

1. `POST /imports`, and keep the `Location` from the `202 Accepted`
2. `GET` that location until it answers. The import is created by its starting message, just after the `202`, and
   until then both the status endpoint and `WatchImport` say it isn't there
3. Call `WatchImport`, then `GET` the status once more, for the same reason as "join first, then read" above
4. From here on, take what's pushed. After a reconnect, go back to step 3

A few more things:

* Progress is throttled to about two reports a second. A step that reports faster than that has the reports in between
  dropped in favour of the latest one. The start and the end of a step are always reported
* The reports of one step are pushed in the order the step made them, so a client can show each one as it comes. Only a
  push that failed and was sent again, or a step running again after a retry or on another node, can arrive out of turn,
  so once you've seen `Completed`, `Failed`, `Cancelled` or `Interrupted`, ignore everything until a new `Started`
* An observer hears the steps of every actor type, on the node that runs the step. Filter by the actor's alias, as the
  sample does
* Don't push the `ActorProgress` itself. It carries the node number and the text of a failure, which a browser has no
  business seeing
* The status endpoint stays the truth. It takes the [authorization](/guide/http/operation-status#authorization) of the
  endpoint that starts the operation

::: details The specifications
<!-- spec: Pushing an actor's changes to clients -->
**Rule: What an actor publishes to its group reaches every client following that actor, once the actor's state is saved**

*a client following an order hears that it shipped*

- **Given** `alice` has placed the order `#theOrder`
- **And** `alice`'s client is connected and following the order `#theOrder`
- **When** `ShipOrder(OrderId: #theOrder)` is received
- **Then** the order `#theOrder` is saved as `shipped`
- **And** `alice`'s client is pushed that the order `#theOrder` is `shipped`

*a client following another order hears nothing*

- **Given** `alice` has placed the order `#theOrder`
- **And** `bob` has placed the order `#anotherOrder`
- **And** `alice`'s client is connected and following the order `#theOrder`
- **And** `bob`'s client is connected and following the order `#anotherOrder`
- **When** `ShipOrder(OrderId: #theOrder)` is received
- **Then** `alice`'s client is pushed that the order `#theOrder` is `shipped`
- **And** `bob`'s client is pushed nothing

**Rule: A client follows an actor only when the application's own check allows it**

*a client follows its own order and is answered with where it stands*

- **Given** `alice` has placed the order `#theOrder`
- **When** `alice`'s client asks to follow the order `#theOrder`
- **Then** the client is answered with the order's status, `placed`

*a client cannot follow somebody elses order*

- **Given** `alice` has placed the order `#theOrder`
- **When** `bob`'s client asks to follow the order `#theOrder`
- **Then** the client is refused: `You can't follow this order`

*a client that was refused hears nothing*

- **Given** `alice` has placed the order `#theOrder`
- **And** `bob`'s client has asked to follow the order `#theOrder`, and was refused
- **When** `ShipOrder(OrderId: #theOrder)` is received
- **Then** the order `#theOrder` is saved as `shipped`
- **And** `bob`'s client is pushed nothing

*an order that does not exist is refused in the same words*

- **When** `bob`'s client asks to follow the order `#theOrder`
- **Then** the client is refused: `You can't follow this order`

**Rule: Delivery is best effort and nothing is kept for a client that is away: one that reconnects starts from the actor's saved state**

*a client that reconnects starts from the saved state*

- **Given** `alice` has placed the order `#theOrder`
- **And** `alice`'s client is connected and following the order `#theOrder`
- **And** `alice`'s client has lost its connection
- **And** `ShipOrder(OrderId: #theOrder)` has already been received
- **When** `alice`'s client connects again and asks to follow the order `#theOrder`
- **Then** the client is answered with the order's status, `shipped`
- **And** `alice`'s client is pushed nothing

**Rule: The progress of a long-running step is pushed to the client that started it**

*the client that started an import follows its progress*

- **Given** `alice` has started the import `#theImport` of `4` rows with POST /imports, and was answered 202 Accepted
- **And** `alice`'s client is connected and following the import `#theImport`
- **When** the import's rows are read to the end
- **Then** `alice`'s client is pushed the progress of the import `#theImport`, ending `Completed` at `4` of `4`

*another user cannot follow the import*

- **Given** `alice` has started the import `#theImport` of `4` rows with POST /imports, and was answered 202 Accepted
- **When** `bob`'s client asks to follow the import `#theImport`
- **Then** the client is refused: `You can't follow this import`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Recipes/pushing_an_actors_changes_to_clients.cs' title='Specification source'>pushing_an_actors_changes_to_clients.cs</a></sup>
<!-- endSpec -->
:::

## Callback Tokens {#callback-tokens}

<!-- Jeremy to review -->
A manager has to approve an expense by clicking a link in an email. A payment provider calls your webhook when the money
has moved. In both cases an actor sends something out and continues when the answer comes back, or when it has waited
long enough, and the answer arrives over HTTP from somebody you can't trust to say which actor it's for. A callback
token is what you hand out instead of an id.

The token itself is built in. [Request, then continue](/guide/durability/actors#request-then-continue) can give a
request a [reply token](/guide/durability/actors#answering-a-request-from-outside-wolverine): Wolverine makes a token
nobody can guess, keeps only its hash, saves it in the transaction that sends the request, accepts it once, and tells
the actor when nobody used it in time. What's left for your application, and what this recipe shows, is the message that
carries the token out, the endpoint the answer comes in through, and what that endpoint tells its caller.

The messages. `AskForApproval` is the one that leaves, and `ApprovalDecision` is the answer:

<!-- snippet: sample_actor_callback_messages -->
<a id='snippet-sample_actor_callback_messages'></a>
```cs
public record SubmitExpense(Guid ExpenseId, decimal Amount, string Approver);

// The request. Handed to whatever reaches the approver: an email with a link, a chat message, another company's system
public record AskForApproval(Guid ExpenseId, decimal Amount, string Approver, string Token);

// The reply, and the body of the callback. It doesn't say which expense it's for, because the token does
public record ApprovalDecision(bool Approved);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Recipes/CallbackTokens.cs#L14-L24' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_callback_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The actor makes the request, and handles either the decision or the news that none came. It has no token, hash or
deadline of its own to look after:

<!-- snippet: sample_actor_callback_actor -->
<a id='snippet-sample_actor_callback_actor'></a>
```cs
[Actor("expense")]
public class Expense : Actor
{
    public static readonly TimeSpan TimeToAnswer = TimeSpan.FromDays(3);

    public Guid Id { get; set; }
    public string Status { get; set; } = "waiting for approval";

    public static Expense Start(SubmitExpense command)
    {
        var expense = new Expense { Id = command.ExpenseId };

        // AskForApproval goes out with a token that is good for one ApprovalDecision, in the next three days
        expense.Request<AskForApproval, ApprovalDecision>(
            token => new AskForApproval(command.ExpenseId, command.Amount, command.Approver, token), TimeToAnswer);

        return expense;
    }

    // In time, and the only answer
    public void Handle(ApprovalDecision decision) => Status = decision.Approved ? "approved" : "rejected";

    // Nobody answered in three days
    public void Handle(RequestTimedOut<AskForApproval> timedOut) => Status = "timed out";
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Recipes/CallbackTokens.cs#L26-L54' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_callback_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

An ordinary message handler sends the token to the approver, and a [Wolverine.Http](/guide/http/) endpoint takes the
answer and gives it to the actor with `IActorRegistry.ReplyToRequestAsync()`:

<!-- snippet: sample_actor_callback_endpoint -->
<a id='snippet-sample_actor_callback_endpoint'></a>
```cs
public static class AskForApprovalHandler
{
    // The work that leaves Wolverine. Whoever gets the link answers by posting to it
    public static Task Handle(AskForApproval ask, IApproverNotifier notifier) =>
        notifier.NotifyAsync(ask.Approver,
            $"Expense {ask.ExpenseId} of {ask.Amount} to approve: POST /expenses/approvals/{ask.Token}");
}

public static class ApprovalCallbackEndpoint
{
    [WolverinePost("/expenses/approvals/{token}")]
    public static async Task<IResult> Post(string token, ApprovalDecision decision, IActorRegistry registry)
    {
        // The expense handles the decision in its own mailbox, and this request learns what came of it
        var reply = await registry.ReplyToRequestAsync(token, decision);

        return reply.Outcome switch
        {
            ActorReplyOutcome.Accepted => Results.NoContent(),
            ActorReplyOutcome.AlreadyAnswered => Results.Problem("This approval was already answered", statusCode: 409),
            ActorReplyOutcome.TimedOut => Results.Problem("The time to answer this approval is up", statusCode: 410),
            _ => Results.NotFound()
        };
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Recipes/CallbackTokens.cs#L62-L90' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_callback_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

What to know about it:

* **The caller learns what the actor did.** `ReplyToRequestAsync()` answers once the actor handled the decision and its
  state was saved, so a `204` means it's done. Two answers that arrive at the same moment can't both be accepted: the
  second one gets a `409`
* **A caller that retries sees `409`.** A webhook that didn't hear your `204` will try again and be told the approval was
  already answered. If the provider needs a success for a repeat, answer `AlreadyAnswered` with a `204` too, or keep the
  decision in the actor's state and compare
* **The token is in the message that carries it out.** Wolverine stores only a hash with the actor, but `AskForApproval`
  has to hold the token itself, so it's in the message store until that message is handled, and in whatever your handler
  writes it to. Keep it out of your logs
* **The token isn't proof of who is answering.** It says which approval is being answered. Put the provider's signature
  check or your own `[Authorize]` on the endpoint as well where you can
* **An approval that isn't accepted can be tried again.** When the expense is paused, its handler fails, or the node that
  owns it is busy, `ReplyToRequestAsync()` throws, and the sample lets that become a `500` that the caller retries with
  the same token. See [the outcomes](/guide/durability/actors#answering-a-request-from-outside-wolverine)
* **A link in an email is a `GET`.** Mail scanners follow links, so send the approver to a page with a button that posts,
  and don't complete the token when the page is opened

::: details The specifications
<!-- spec: Callback tokens -->
**Rule: A token is recorded with the actor, and its timeout set, in the same transaction that hands the token out**

*the token leaves with the saved expense*

- **Given** the application's clock reads `09:00`
- **When** `SubmitExpense(ExpenseId: #theExpense, Amount: 120, Approver: "the approver")` is received
- **Then** the approver was sent a link with a token for the expense `#theExpense`
- **And** the expense `#theExpense` is `waiting for approval`
- **And** the timeout of the expense `#theExpense`'s request is due in `3 days`, and does not hold the token

**Rule: Completing a token over HTTP hands the answer to the actor through its own mailbox**

*the approver answers with the token*

- **Given** the expense `#theExpense` was submitted, and its approver was sent a link with a token
- **When** the approver posts `approved` to the link for the expense `#theExpense`
- **Then** the response status is `204`
- **And** the expense `#theExpense` is `approved`

**Rule: A token can be completed once. A token that is unknown, used or past its time is refused**

*a second answer with the same token is refused*

- **Given** the expense `#theExpense` was submitted, and its approver was sent a link with a token
- **And** the approver has posted `approved` to the link for the expense `#theExpense`
- **When** the approver posts `rejected` to the link for the expense `#theExpense`
- **Then** the response status is `409`
- **And** the expense `#theExpense` is `approved`

*a token that was never handed out is refused*

- **Given** the expense `#theExpense` was submitted, and its approver was sent a link with a token
- **When** `approved` is posted with a token for the expense `#theExpense` that was never handed out
- **Then** the response status is `404`
- **And** the expense `#theExpense` is `waiting for approval`

*a token for an expense nobody submitted is refused*

- **When** `approved` is posted with a token for the expense `#theExpense` that was never handed out
- **Then** the response status is `404`
- **And** the `Expense` `#theExpense` is not in the registry

*something that is not a token is refused*

- **When** `approved` is posted to /expenses/approvals/`not-a-token`
- **Then** the response status is `404`

*a token answered after its time is up is refused*

- **Given** the application's clock reads `09:00`
- **And** the expense `#theExpense` was submitted, and its approver was sent a link with a token
- **And** `4 days` have passed, and the timeout's reminder is still to be delivered
- **When** the approver posts `approved` to the link for the expense `#theExpense`
- **Then** the response status is `410`
- **And** the expense `#theExpense` is `waiting for approval`

**Rule: A token nobody completes in time tells the actor so, once**

*the expense is told when nobody answered in time*

- **Given** the application's clock reads `09:00`
- **And** the expense `#theExpense` was submitted, and its approver was sent a link with a token
- **When** `3 days` pass
- **Then** the expense `#theExpense` is `timed out`
- **And** the `Expense` `#theExpense` has no reminders

*an answer after the timeout was handled is refused*

- **Given** the application's clock reads `09:00`
- **And** the expense `#theExpense` was submitted, and its approver was sent a link with a token
- **And** `3 days` have passed, and the timeout's reminder was handled
- **When** the approver posts `approved` to the link for the expense `#theExpense`
- **Then** the response status is `410`
- **And** the expense `#theExpense` is `timed out`

**Rule: Completing a token cancels its timeout**

*completing a token cancels its timeout*

- **Given** the expense `#theExpense` was submitted, and its approver was sent a link with a token
- **When** the approver posts `approved` to the link for the expense `#theExpense`
- **Then** the response status is `204`
- **And** the `Expense` `#theExpense` has no reminders

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Recipes/callback_tokens.cs' title='Specification source'>callback_tokens.cs</a></sup>
<!-- endSpec -->
:::
