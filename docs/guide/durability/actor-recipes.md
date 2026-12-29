# Actor Recipes <Badge type="tip" text="7.5" />

<!-- Jeremy to review -->
Two things people ask of [actors](/guide/durability/actors) need no feature of their own, because Wolverine already has
the pieces:

* [Following an actor from a browser](#following-an-actor-from-a-browser) or a mobile app without polling, including
  the progress of a long-running step
* [Callback tokens](#callback-tokens), for when an actor hands work to something outside Wolverine, such as a person
  who has to approve something or a payment provider's webhook, and needs the answer later

Both are recipes. Everything on this page is ordinary application code built from things you can already use, there's
no new API behind any of it, and you can change any part to suit your application. The samples are real code that runs:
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
* Nothing puts the reports of one step in order on their way to the client. Keep the highest `processed` you've seen, and
  treat `Completed`, `Failed`, `Cancelled` and `Interrupted` as the last word until a new `Started`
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
[Request, then continue](/guide/durability/actors#request-then-continue) covers an actor that asks a Wolverine handler
for something and carries on when the reply comes. Sometimes the other side isn't a Wolverine handler at all. A manager
has to approve an expense by clicking a link in an email. A payment provider calls your webhook when the money has
moved. The shape is the same, the actor sends something out and continues when the answer comes back or when it has
waited long enough, but the answer arrives over HTTP from somebody you can't trust to say which actor it's for.

A callback token is what you hand out instead of an id. It has to be impossible to guess, it has to be remembered by
the actor in the same transaction that sends it out, and it has to work exactly once and only for so long. Here's a
token that names its actor, so the endpoint can find the actor without a table of its own, with 256 random bits behind
it:

<!-- snippet: sample_actor_callback_token -->
<a id='snippet-sample_actor_callback_token'></a>
```cs
public static class CallbackToken
{
    // The actor's id, so the endpoint finds the actor without a lookup table, and 256 random bits nobody can guess
    public static string New(Guid actorId) =>
        $"{actorId:N}.{Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32))}";

    public static bool TryReadActorId(string token, out Guid actorId)
    {
        actorId = Guid.Empty;
        var dot = token.IndexOf('.');
        return dot > 0 && Guid.TryParseExact(token[..dot], "N", out actorId);
    }

    // What the actor keeps: enough to recognise the token, not enough to use it
    public static string HashOf(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Recipes/CallbackTokens.cs#L18-L37' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_callback_token' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The messages. `AskForApproval` is the one that leaves, and `CompleteApproval` is what the endpoint asks the actor when
the answer comes in:

<!-- snippet: sample_actor_callback_messages -->
<a id='snippet-sample_actor_callback_messages'></a>
```cs
public record SubmitExpense(Guid ExpenseId, decimal Amount, string Approver);

// Handed to whatever reaches the approver: an email with a link, a chat message, another company's system
public record AskForApproval(Guid ExpenseId, decimal Amount, string Approver, string Token);

// Asked of the expense by the callback endpoint
public record CompleteApproval(Guid ExpenseId, string Token, bool Approved);

// The timeout's reminder. A reminder goes to the actor that scheduled it, so it carries no id
public record ApprovalTimedOut;

public enum CallbackOutcome
{
    Accepted,
    Unknown,
    AlreadyUsed,
    Expired
}

public record CallbackAnswer(CallbackOutcome Outcome);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Recipes/CallbackTokens.cs#L39-L62' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_callback_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The actor creates the token, keeps its hash, sets a [one-time reminder](/guide/durability/actors#reminders) as the
timeout, and cascades the request. All of that is saved and sent together, or not at all if the message fails. Note
that the actor doesn't call `Request()`. `Request()` is for a Wolverine handler on the other side, and its timeout is
only cancelled by a reply from that handler, so here the actor schedules and cancels the reminder itself:

<!-- snippet: sample_actor_callback_actor -->
<a id='snippet-sample_actor_callback_actor'></a>
```cs
[Actor("expense")]
public class Expense : Actor
{
    public static readonly TimeSpan TimeToAnswer = TimeSpan.FromDays(3);

    public Guid Id { get; set; }
    public string Status { get; set; } = "waiting for approval";
    public string TokenHash { get; set; } = "";
    public DateTimeOffset AnswerBy { get; set; }

    public static (Expense, AskForApproval) Start(SubmitExpense command, TimeProvider time)
    {
        var token = CallbackToken.New(command.ExpenseId);
        var expense = new Expense
        {
            Id = command.ExpenseId,
            TokenHash = CallbackToken.HashOf(token),
            AnswerBy = time.GetUtcNow().Add(TimeToAnswer)
        };

        // The timeout: a one-time reminder, written in the same transaction as the expense and its token
        expense.ScheduleReminder("approval-timeout", new ApprovalTimedOut(), expense.AnswerBy);

        // Cascaded, so the token only leaves if the expense that remembers it was saved
        return (expense, new AskForApproval(command.ExpenseId, command.Amount, command.Approver, token));
    }

    // Asked through this expense's mailbox, one message at a time, so two answers can never both be accepted
    public CallbackAnswer Handle(CompleteApproval command, TimeProvider time)
    {
        if (TokenHash != CallbackToken.HashOf(command.Token)) return new(CallbackOutcome.Unknown);
        if (Status is "approved" or "rejected") return new(CallbackOutcome.AlreadyUsed);

        // Past its time, whether or not the timeout's reminder has been handled yet
        if (Status == "timed out" || time.GetUtcNow() >= AnswerBy) return new(CallbackOutcome.Expired);

        Status = command.Approved ? "approved" : "rejected";

        // Saved with the new status, so the expense handles either the answer or the timeout, never both
        CancelReminder("approval-timeout");
        return new(CallbackOutcome.Accepted);
    }

    public void Handle(ApprovalTimedOut timeout)
    {
        if (Status == "waiting for approval") Status = "timed out";
    }

    // A token that names an expense nobody submitted
    public static CallbackAnswer NotFound(CompleteApproval command) => new(CallbackOutcome.Unknown);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Recipes/CallbackTokens.cs#L64-L118' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_callback_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And the way out and the way back in. The handler of `AskForApproval` does whatever reaches the approver, and the
[Wolverine.Http](/guide/http/) endpoint completes the token by
[asking the actor through its mailbox](/guide/durability/actors#asking-an-actor-through-its-mailbox):

<!-- snippet: sample_actor_callback_endpoint -->
<a id='snippet-sample_actor_callback_endpoint'></a>
```cs
public static class AskForApprovalHandler
{
    // The work that leaves Wolverine. Whoever gets the link answers by posting to it
    public static Task Handle(AskForApproval ask, IApproverNotifier notifier) =>
        notifier.NotifyAsync(ask.Approver,
            $"Expense of {ask.Amount} to approve: POST /expenses/approvals/{ask.Token}");
}

// The body of the callback
public record ApprovalDecision(bool Approved);

public static class ApprovalCallbackEndpoint
{
    [WolverinePost("/expenses/approvals/{token}")]
    public static async Task<IResult> Post(string token, ApprovalDecision decision, IMessageBus bus)
    {
        // Garbage is turned away before anything is read
        if (!CallbackToken.TryReadActorId(token, out var expenseId)) return Results.NotFound();

        // An ask, so the expense itself decides, in its mailbox, and this request learns what it decided
        var answer = await bus.AskActorAsync<CallbackAnswer>(new CompleteApproval(expenseId, token, decision.Approved));

        return answer.Outcome switch
        {
            CallbackOutcome.Accepted => Results.NoContent(),
            CallbackOutcome.AlreadyUsed => Results.Problem("This approval was already answered", statusCode: 409),
            CallbackOutcome.Expired => Results.Problem("The time to answer this approval is up", statusCode: 410),
            _ => Results.NotFound()
        };
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Recipes/CallbackTokens.cs#L126-L160' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_callback_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

What to know about it:

* **The actor decides, not the endpoint.** The endpoint asks instead of sending, so the answer is handled in the actor's
  mailbox, one message at a time, and the request is told what the actor decided. Two answers that arrive at the same
  moment can't both be accepted: the second one gets a `409`
* **A caller that retries sees `409`.** A webhook that didn't hear your `204` will try again and be told the token was
  already used. If the provider needs a success for a repeat of the same answer, keep the decision with the token and
  answer `204` when the repeat matches it
* **The timeout is a reminder, and completing the token cancels it.** `CancelReminder()` is saved with the actor's new
  status, so the actor handles the answer or the timeout, never both. The handler checks the clock as well, because an
  answer can arrive after the time is up and before the reminder has been delivered
* **Keep the hash.** Anything that can read the actor's state, a `[ActorState]` endpoint for instance, would otherwise
  hand out a working token
* **The token is not signed.** Something that isn't a token is turned away before anything is read, and a token that
  parses costs one ask to refuse. If you expect a flood of made-up tokens, add an HMAC over the token and check it in
  the endpoint first
* **Authorize the endpoint the way its caller can prove itself.** The token says which approval is being answered. It
  doesn't say who is answering, so put the provider's signature check or your own `[Authorize]` on the endpoint as well
  where you can
* An ask can still be refused or time out, when the actor is paused or the node that owns it is busy. Those are the
  ask's own exceptions, and the sample lets them become a `500` that the caller retries. See
  [the outcomes of an ask](/guide/durability/actors#asking-an-actor-through-its-mailbox)
* More than one callback for an actor at a time works the same way: keep a hash, a deadline and a reminder name for
  each one, in a list or a dictionary in the actor's state
* An [event-sourced actor](/guide/durability/actors#event-sourced-actors) keeps the token's hash in an event, like the
  rest of its state

::: tip
When the other side *is* a Wolverine handler, you don't need any of this. `Request()` sends the request, addresses the
reply to the actor that asked, and sets and cancels the timeout for you. See
[Request, Then Continue](/guide/durability/actors#request-then-continue).
:::

::: details The specifications
<!-- spec: Callback tokens -->
**Rule: A token is recorded with the actor, and its timeout set, in the same transaction that hands the token out**

*the token leaves with the saved expense*

- **Given** the application's clock reads `09:00`
- **When** `SubmitExpense(ExpenseId: #theExpense, Amount: 120, Approver: "the approver")` is received
- **Then** the approver was sent a link with a token for the expense `#theExpense`
- **And** the expense `#theExpense` has saved the token's hash, and not the token
- **And** the expense `#theExpense` is `waiting for approval`
- **And** the `Expense` `#theExpense` has a `approval-timeout` reminder due in `3 days`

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
