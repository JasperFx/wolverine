# Durable AI Agents

<!-- Jeremy to review -->
::: tip
There's no Wolverine package for this (yet). Everything on this page is built from
[Microsoft.Extensions.AI](https://learn.microsoft.com/en-us/dotnet/ai/microsoft-extensions-ai) and an ordinary
Wolverine saga, and it runs on the released packages today. The design discussion is
[GH-4226](https://github.com/JasperFx/wolverine/issues/4226), and the full, tested sample is
[HybridAgentLoop](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows/SagaWorkflows/HybridAgentLoop)
in the CritterStackSamples repository.
:::

[LLM Callouts](/guide/ai) cover the one shot case: ask a model a question, get an answer back as a message. An *agent*
is the multi-turn version. You ask the model something, it asks for some tools, you run them and hand back the
results, and around it goes until the model answers. Some of those tools only read. Others refund an order, ship a
package, or email a customer, and some of those need a person to say yes first.

Microsoft.Extensions.AI already has the loop. `FunctionInvokingChatClient` (FICC from here on) wraps any `IChatClient`,
invokes the `AIFunction` tools the model asks for, and keeps calling the model until it gets an answer. What it doesn't
have is durability. That's where Wolverine comes in.

## Why Not Run the Whole Loop in One Handler?

The obvious design is to put FICC inside a single Wolverine handler and make each side-effecting tool an `AIFunction`
that calls `IMessageBus.InvokeAsync()`. It works, right up until a model call fails *after* a side effect.

Say the model asks for a refund, the refund commits, and then the next model call comes back with a 429. Wolverine
retries the handler, which is what you want from a retry policy, but the loop starts over from the beginning. The
model is asked again, issues a brand new call id for what is the same refund, and the refund runs a second time.
Nothing recorded between the model calls, so nothing could tell the two apart. The sample has a test that does
exactly this and ends up with two refund rows.

The fix is to make each step that matters its own committed message, and keep the model loop for the steps that don't.

## The Hybrid Loop

FICC runs the loop *inside* a turn. A saga runs the loop *between* turns:

1. Starting the agent starts the saga, which sends a `TakeTurn` message with the conversation so far.
2. The `TakeTurn` handler calls FICC. Read-only tools are real `AIFunction`s, so FICC invokes them inline and keeps
   going. Side-effecting and long-running tools are declared to the model with `AsDeclarationOnly()`, so FICC can't
   invoke them. When the model asks for one, the turn ends with that call unresolved.
3. The saga appends whatever FICC returned to its transcript and sends each unresolved call as its own durable
   message, or asks a person first.
4. Each tool's result comes back to the saga as a message. When nothing is outstanding, the saga sends the next
   `TakeTurn`. When the model answers without asking for anything, the run is done.

The messages:

<!-- snippet: sample_hybrid_agent_messages -->
<a id='snippet-sample_hybrid_agent_messages'></a>
```cs
public record StartAgent(Guid HybridRunId, string Question, int MaxTurns);

// One model turn: FICC calls the model, runs the inline tools, and stops at the first unresolved call
public record TakeTurn(Guid HybridRunId, int Turn, List<ChatMessage> Conversation);

// The messages one turn added to the conversation, exactly as FICC returned them
public record TurnCompleted(Guid HybridRunId, int Turn, List<ChatMessage> Added);

// Durable tools. Each one is an ordinary message type, carrying the model's call id
public record IssueRefund(Guid HybridRunId, string CallId, string Order);
public record ShipReplacement(Guid HybridRunId, string CallId, string Order);
public record LookupOrder(Guid HybridRunId, string CallId, string Order);
public record CheckRefundPolicy(Guid HybridRunId, string CallId, string Order);

// A durable tool's result, on its way back to the saga
public record DurableToolFinished(Guid HybridRunId, string CallId, string Result);

// The warehouse answering a replacement request, possibly days later, from outside this process
public record ReplacementShipped(Guid HybridRunId, string CallId, string Tracking);

// Human in the loop. ApprovalId is the tool call id for a durable tool the saga gates, or FICC's approval request id
// for an inline tool wrapped in ApprovalRequiredAIFunction
public record ApprovalNeeded(Guid HybridRunId, string ApprovalId, string Tool, bool GatedByFicc);
public record Approve(Guid HybridRunId, string ApprovalId, bool Approved);
public record ApprovalTimedOut(Guid HybridRunId, string ApprovalId) : TimeoutMessage(1.Hours());

public record HybridAnswered(Guid HybridRunId, string Answer, int Turns);
public record HybridGaveUp(Guid HybridRunId, int Turns);

// The model asked for a tool with no durable form, and FICC handed the call back unresolved
public record HybridStuck(Guid HybridRunId, string Tool, string Reason);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/HybridAgentRun.cs#L15-L47' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_agent_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The tools are where the split happens:

<!-- snippet: sample_hybrid_agent_tools -->
<a id='snippet-sample_hybrid_agent_tools'></a>
```cs
// FICC's own limit is what bounds the loop inside a turn. The saga's MaxTurns only counts turns
Client = new FunctionInvokingChatClient(model) { MaximumIterationsPerRequest = MaximumIterationsPerTurn };

// Read-only: FICC invokes these inline, inside the turn
var lookup = AIFunctionFactory.Create((string order) => HybridTools.Lookup(ledger, order), "lookup_order", "Look up an order");
var policy = AIFunctionFactory.Create((string order) => HybridTools.Policy(ledger, order), "refund_policy", "The refund policy for an order");
InlineReadTools = [lookup, policy];

// Declared to the model, never invoked by FICC: the saga runs these as messages
var refund = AIFunctionFactory.Create((string order) => "", "issue_refund", "Refund an order in full").AsDeclarationOnly();
var ship = AIFunctionFactory.Create((string order) => "", "ship_replacement", "Ship a replacement").AsDeclarationOnly();

// Inline, but FICC asks for a person's yes first
var email = new ApprovalRequiredAIFunction(AIFunctionFactory.Create((string order) =>
{
    ledger.Record("send_email", order);
    return $"emailed the customer about order {order}";
}, "send_email", "Email the customer"));

var search = AIFunctionFactory.Create((string order) =>
{
    ledger.Record("search", order);
    return "nothing found";
}, "search", "Search everything");

Tools = [lookup, policy, refund, ship, email, search];
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/HybridAgentModel.cs#L73-L100' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_agent_tools' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A turn is just a handler that calls FICC and returns whatever it added to the conversation:

<!-- snippet: sample_hybrid_agent_turn_handler -->
<a id='snippet-sample_hybrid_agent_turn_handler'></a>
```cs
// The model call is a message on its own queue: retries, parallelism caps and rate limits apply to it
public static async Task<TurnCompleted> Handle(TakeTurn command, HybridAgentModel agent, CancellationToken cancellation)
{
    var response = await agent.Client.GetResponseAsync(command.Conversation,
        HybridAgentModel.Options(command.HybridRunId, agent.Tools), cancellation);

    return new TurnCompleted(command.HybridRunId, command.Turn, response.Messages.ToList());
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/HybridAgentModel.cs#L117-L126' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_agent_turn_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And the saga is the loop between turns. It stores the transcript as Microsoft.Extensions.AI `ChatMessage`s, so the
function calls, results and approval requests FICC produces go straight into Marten and come back out for the next
turn:

<!-- snippet: sample_hybrid_agent_saga -->
<a id='snippet-sample_hybrid_agent_saga'></a>
```cs
public class HybridRun : Saga, IRevisioned
{
    public Guid Id { get; set; }
    public int MaxTurns { get; set; }
    public int Turns { get; set; }
    public List<ChatMessage> Transcript { get; set; } = [];

    // Durable tool calls with no result yet, and approvals nobody has answered: approval id -> tool name
    public List<string> Pending { get; set; } = [];
    public Dictionary<string, string> AwaitingApproval { get; set; } = [];

    public static (HybridRun, TakeTurn) Start(StartAgent command)
    {
        var run = new HybridRun
        {
            Id = command.HybridRunId,
            MaxTurns = command.MaxTurns,
            Transcript = [new ChatMessage(ChatRole.User, command.Question)]
        };

        return (run, new TakeTurn(run.Id, 1, [..run.Transcript]));
    }

    public OutgoingMessages Handle(TurnCompleted completed)
    {
        // A turn redelivered after this saga already took it in
        if (completed.Turn != Turns + 1) return [];

        Turns = completed.Turn;
        Transcript.AddRange(completed.Added);

        var messages = new OutgoingMessages();
        var added = completed.Added.SelectMany(x => x.Contents).ToList();

        // Inline tools behind ApprovalRequiredAIFunction: FICC ended the turn with a request instead of a call
        foreach (var request in added.OfType<ToolApprovalRequestContent>())
        {
            var tool = (request.ToolCall as FunctionCallContent)?.Name ?? request.ToolCall.GetType().Name;
            AwaitingApproval[request.RequestId] = tool;
            messages.Add(new ApprovalNeeded(Id, request.RequestId, tool, GatedByFicc: true));
            messages.Add(new ApprovalTimedOut(Id, request.RequestId));
        }

        // Calls FICC left unresolved. Mostly the declaration-only (durable) tools, but when one response asks for an
        // inline tool and a declaration-only tool together, FICC invokes neither and returns both. So every tool needs
        // a durable form, and the saga runs whatever comes back unresolved as a message
        var resolved = resultIds();
        foreach (var call in added.OfType<FunctionCallContent>().Where(x => !x.InformationalOnly && !resolved.Contains(x.CallId)))
        {
            if (!HybridTools.Durable.TryGetValue(call.Name, out var tool))
            {
                MarkCompleted();
                return [new HybridStuck(Id, call.Name, "FICC returned the call unresolved and the tool has no durable form")];
            }

            if (tool.NeedsApproval)
            {
                AwaitingApproval[call.CallId] = call.Name;
                messages.Add(new ApprovalNeeded(Id, call.CallId, call.Name, GatedByFicc: false));
                messages.Add(new ApprovalTimedOut(Id, call.CallId));
            }
            else
            {
                Pending.Add(call.CallId);
                messages.Add(tool.Create(Id, call.CallId, call));
            }
        }

        if (messages.Count == 0)
        {
            MarkCompleted();
            var answer = completed.Added.LastOrDefault(x => x.Role == ChatRole.Assistant)?.Text ?? "";
            return [new HybridAnswered(Id, answer, Turns)];
        }

        if (Turns >= MaxTurns)
        {
            MarkCompleted();
            return [new HybridGaveUp(Id, Turns)];
        }

        return messages;
    }

    // A signal can arrive after the run is over: a second click on an approval, a tool result delivered twice, the
    // warehouse answering again. [DiscardIfSagaMissing] logs and drops it instead of an UnknownSagaException that
    // ends in the dead letter queue
    [DiscardIfSagaMissing]
    public object? Handle(Approve approval)
        => settle(approval.ApprovalId, approval.Approved, approval.Approved ? null : "The user declined this action");

    public object? Handle(ApprovalTimedOut timedOut) => settle(timedOut.ApprovalId, false, "Nobody approved this action in time");

    public static void NotFound(ApprovalTimedOut _) { }

    [DiscardIfSagaMissing]
    public TakeTurn? Handle(DurableToolFinished finished) => record(finished.CallId, finished.Result);

    [DiscardIfSagaMissing]
    public TakeTurn? Handle(ReplacementShipped shipped) => record(shipped.CallId, $"replacement shipped, tracking {shipped.Tracking}");

    private object? settle(string approvalId, bool approved, string? reason)
    {
        if (!AwaitingApproval.Remove(approvalId, out var tool)) return null;

        // Gated by FICC: answer its request. FICC invokes (or rejects) the call at the start of the next turn
        var request = Transcript.SelectMany(x => x.Contents).OfType<ToolApprovalRequestContent>()
            .FirstOrDefault(x => x.RequestId == approvalId);
        if (request is not null)
        {
            Transcript.Add(new ChatMessage(ChatRole.User, [request.CreateResponse(approved, reason)]));
            return nextTurn();
        }

        // Gated here: run the durable tool, or tell the model no
        if (approved)
        {
            var call = Transcript.SelectMany(x => x.Contents).OfType<FunctionCallContent>().First(x => x.CallId == approvalId);
            Pending.Add(approvalId);
            return HybridTools.Durable[tool].Create(Id, approvalId, call);
        }

        Transcript.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(approvalId, reason)]));
        return nextTurn();
    }

    private TakeTurn? record(string callId, string result)
    {
        // A duplicate, or a reply for a call this run no longer waits on
        if (!Pending.Remove(callId)) return null;

        Transcript.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, result)]));
        return nextTurn();
    }

    private TakeTurn? nextTurn()
        => Pending.Count == 0 && AwaitingApproval.Count == 0 ? new TakeTurn(Id, Turns + 1, [..Transcript]) : null;

    private HashSet<string> resultIds()
        => Transcript.SelectMany(x => x.Contents).OfType<FunctionResultContent>().Select(x => x.CallId).ToHashSet();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/HybridAgentRun.cs#L54-L196' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_agent_saga' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The configuration is ordinary Wolverine configuration:

<!-- snippet: sample_hybrid_agent_configuration -->
<a id='snippet-sample_hybrid_agent_configuration'></a>
```cs
// Load and save the saga in the same transaction as the messages it sends, and back every local queue with
// the durable inbox
opts.Policies.AutoApplyTransactions();
opts.Policies.UseDurableLocalQueues();

// A model turn is a message on its own queue, so retries, the parallelism cap and circuit breakers for model
// calls are ordinary endpoint configuration
opts.PublishMessage<TakeTurn>().ToLocalQueue("agent-turns").MaximumParallelMessages(5);

// Several durable tools from one turn report back at once: route their results through partitioned queues,
// grouped by the saga id, so one run's results are handled one at a time
opts.MessagePartitioning
    .UseInferredMessageGrouping()
    .PublishToPartitionedLocalMessaging("fan-in", 4, topology =>
    {
        topology.Message<DurableToolFinished>();
        topology.ConfigureQueues(queue => queue.UseDurableInbox());
    });

// HybridRun is IRevisioned, and ReplacementShipped, Approve and ApprovalTimedOut don't go through the fan-in
// queues, so one of them can race a fan-in reply for the same run. The loser runs again against the fresh saga
opts.OnException<ConcurrencyException>()
    .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds(), 500.Milliseconds());

// A failed model call (a 429, say) retries the turn, not the whole run
opts.OnException<HttpRequestException>().RetryWithCooldown(1.Seconds(), 5.Seconds(), 15.Seconds());

// The tools, FICC and your provider's IChatClient
opts.Services.AddHybridAgentLoop();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/HybridAgentModel.cs#L368-L400' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_agent_configuration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Because `TakeTurn` is a message on its own queue, a 429 from your provider is retried by an ordinary error policy, the
number of model calls in flight is capped by `MaximumParallelMessages`, and a model call that keeps failing ends up in
the dead letter queue like anything else. None of that needed new code.

With the same 429 after the refund, the hybrid loop retries only the failed turn. The refund was its own committed step
by then, so it runs once.

## Rules for Tools

### Inline means read-only or idempotent

The turn is the unit of durability for inline tools. If a model call fails partway through a turn, the retry runs the
whole turn again, including every inline tool that already ran in it. That's fine for a lookup. It is not fine for
anything you'd mind doing twice.

### Every tool needs a durable form

This one is a surprise. When a single model response asks for an inline tool *and* a declaration-only tool at the same
time, FICC (as of Microsoft.Extensions.AI 11.1.0) invokes neither of them. It hands both calls back unresolved. So the
saga can't assume that only declaration-only tools come back. It sends *whatever* comes back unresolved as a message,
and that means every tool, read-only ones included, needs a message form:

```csharp
// Every tool's durable form, by the name the model knows it by
public static readonly Dictionary<string, DurableTool> Durable = new()
{
    ["issue_refund"] = new("issue_refund", NeedsApproval: true, (run, id, call) => new IssueRefund(run, id, call.Arg("order"))),
    ["ship_replacement"] = new("ship_replacement", false, (run, id, call) => new ShipReplacement(run, id, call.Arg("order"))),
    ["lookup_order"] = new("lookup_order", false, (run, id, call) => new LookupOrder(run, id, call.Arg("order"))),
    ["refund_policy"] = new("refund_policy", false, (run, id, call) => new CheckRefundPolicy(run, id, call.Arg("order")))
};
```

That fits Wolverine rather nicely: a tool *is* a message type. Running it inline is `InvokeAsync()`, and running it
durably is sending it. A tool with no durable form ends the run with `HybridStuck` instead of hanging. That
includes an inline tool you left out of `Durable`: it works fine on its own, but the first time the model asks for it in
the same response as a durable tool, the run ends with `HybridStuck`.

### Side effects commit with the inbox, and external calls get a stable key

A durable tool is an ordinary handler, so a write to your own database commits in the same transaction as the inbox
mark and the result message going back to the saga. If the handler fails after the write and before the commit, the
write rolls back with it, and the retry writes it once.

A call to something outside your database can't join that transaction, so give it an idempotency key. The key has to
be stable across retries, and that's the real payoff of the saga: the model's call id was recorded in the saga
*before* the tool message was sent, so every redelivery carries the same one:

<!-- snippet: sample_hybrid_agent_durable_tool -->
<a id='snippet-sample_hybrid_agent_durable_tool'></a>
```cs
// A side effect in our own database plus one outside it. The refund row, the inbox mark and the outgoing
// DurableToolFinished commit together; the gateway call cannot, so it carries an idempotency key that is stable
// across redeliveries because the call id was recorded in the saga before this message was sent
public static DurableToolFinished Handle(IssueRefund command, IDocumentSession session, PaymentGateway gateway, Faults faults,
    ToolLedger ledger)
{
    ledger.Record("issue_refund", command.Order);
    gateway.Refund($"{command.HybridRunId}:{command.CallId}", command.Order);
    session.Store(new RefundIssued { Id = Guid.NewGuid(), Order = command.Order, RunId = command.HybridRunId, CallId = command.CallId });

    // Test hook: fail once here, after the effect and before the commit
    faults.ThrowIfScheduled($"issue_refund:{command.Order}");

    return new DurableToolFinished(command.HybridRunId, command.CallId, $"refunded order {command.Order}");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/HybridAgentModel.cs#L128-L144' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_agent_durable_tool' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the sample, a failure injected between the effect and the commit leaves exactly one refund row, while the external
payment gateway is called twice with the same key both times, which is what the key is for.

::: info
That test throws an exception before the commit, which takes the same redelivery path a crash does. The sample does
not kill a real process.
:::

### Read tool arguments either way

A tool argument doesn't come back as the same CLR type from every path. After a trip through Marten, it's a `string`.
After a trip through Wolverine's own serializer, which is what happens when a `TakeTurn` is recovered from the durable
inbox, it's a `JsonElement`. Anything that reads `FunctionCallContent.Arguments` needs to handle both:

<!-- snippet: sample_hybrid_agent_tool_arguments -->
<a id='snippet-sample_hybrid_agent_tool_arguments'></a>
```cs
public static string Arg(this FunctionCallContent call, string name)
{
    if (call.Arguments is null || !call.Arguments.TryGetValue(name, out var value))
        throw new ArgumentException($"Tool call {call.CallId} ({call.Name}) has no '{name}' argument");

    return Text(value);
}

public static string Text(object? value) => value switch
{
    null => "",
    string s => s,
    JsonElement { ValueKind: JsonValueKind.String } e => e.GetString()!,
    JsonElement e => e.GetRawText(),
    _ => value.ToString()!
};
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/HybridAgentModel.cs#L34-L51' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_agent_tool_arguments' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Approvals

There are two ways a tool ends up waiting for a person, and you'll probably use both:

* **An inline tool wrapped in `ApprovalRequiredAIFunction`.** FICC ends the turn with a `ToolApprovalRequestContent`
  instead of invoking the tool. The saga stores it in the transcript, sends `ApprovalNeeded`, and schedules a
  `TimeoutMessage`. When the answer comes, the saga adds `request.CreateResponse(approved, reason)` to the conversation
  and starts the next turn, and FICC invokes or rejects the call at the start of that turn. A rejection reaches the
  model as a tool result, so the model can tell the user it didn't happen.
* **A durable tool that the saga gates itself.** `ApprovalRequiredAIFunction` only wraps an invocable `AIFunction`, and
  a declaration-only tool isn't one, so the saga does the gating for durable tools. On a yes it sends the tool's
  message. On a no or a timeout it records the refusal as the tool's result.

The side-effecting tools that most need approval are the durable ones, so the saga's own path is the one you'll lean
on. Both paths go out as the same `ApprovalNeeded` message, so whatever shows a person the question doesn't need to
care which one it is.

An approved FICC-gated tool still runs *inside* the next turn, so the inline rule applies to it as well: if a later
model call in that turn fails (a 429, say), the retried `TakeTurn` invokes the tool again. Make it idempotent, or gate it
as a durable tool instead. The sample's `send_email` is not idempotent. It's there only to show the approval mechanics.

Whichever of the answer or the timeout arrives second finds the approval already gone from `AwaitingApproval` and does
nothing.

## Limits and Budgets

The saga's `MaxTurns` counts *turns*, and a turn can make a lot of model calls. FICC's own
`MaximumIterationsPerRequest` is what bounds the loop inside a turn. In the sample, a model that keeps asking for an
inline search tool makes seven model calls in a single turn (six with tools, then a last one without them, which has
to answer), and `MaxTurns` never sees any of them.

So a spending limit has to count model calls, not turns. Wrap the `IChatClient` you hand to FICC in a
`DelegatingChatClient` that counts calls or tokens per run. The budget middleware in [LLM Callouts](/guide/ai#budgets-and-failures)
applies to `LlmCallout` messages only, and doesn't reach the calls FICC makes inside a turn.

## What It Costs

Each durable tool is an extra message round trip and an extra saga load and save. In the sample, a question answered
with two lookups took 4 messages with the lookups inline and 10 with them durable. A one-off timing during the spike,
not something any test measures, put each durable step at roughly 1 to 2 milliseconds more against a local PostgreSQL.
Next to a model call that takes hundreds of milliseconds to seconds, that's noise, but it is why the read-only tools are
inline.

## Testing

Everything here can be tested without a model. The sample uses a scripted `IChatClient` that decides its next move
from the tool results already in the conversation, issues a fresh call id on every call the way a real model does, can
fail a given call with a 429, and records any request a real provider would refuse (a tool call without its result
right after it, or approval content leaking through to the model). Each step is a message, so
[tracked sessions](/guide/testing) can drive a run from start to finish, and `PlayScheduledMessagesAsync()` fires the
approval timeout without waiting an hour.

## What's Not Covered Yet

* **Streaming.** The saga deals in whole turns. Streaming the model's partial output to a UI happens outside it.
* **Follow-up questions.** The sample answers one question per run. A user who adds a message while a turn is in
  flight needs a rule of its own, either holding it for the next turn or abandoning the current one. `IRevisioned`,
  together with the `ConcurrencyException` retry in the configuration above, keeps the saga consistent either way, but
  the sample doesn't pick one.
* **Approving several calls at once.** Only single call approvals were exercised. There are known ordering defects in
  FICC's multi-call approvals ([dotnet/extensions#7834](https://github.com/dotnet/extensions/issues/7834),
  [dotnet/extensions#7916](https://github.com/dotnet/extensions/issues/7916)).
* **The transcript is copied into every `TakeTurn`.** That's fine for a conversation of reasonable length, but it
  grows with the conversation.

If you'd like a reusable version of the saga, the tool registry or the model call budget in Wolverine itself, say so on
[GH-4226](https://github.com/JasperFx/wolverine/issues/4226).
