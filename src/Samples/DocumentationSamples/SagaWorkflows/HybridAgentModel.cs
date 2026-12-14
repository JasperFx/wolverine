using Marten;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using JasperFx;
using JasperFx.Core;
using Wolverine;
using Wolverine.ErrorHandling;

namespace SagaWorkflows.HybridAgentLoop;

/// <summary>A tool that runs as a durable message: how to build that message from the model's call</summary>
public record DurableTool(string Name, bool NeedsApproval, Func<Guid, string, FunctionCallContent, object> Create);

public static class HybridTools
{
    /// <summary>
    /// Every tool's durable form, by the name the model knows it by. The read-only tools are here too, because FICC
    /// hands back an inline call unresolved when the same response also asks for a declaration-only tool
    /// </summary>
    public static readonly Dictionary<string, DurableTool> Durable = new()
    {
        ["issue_refund"] = new("issue_refund", NeedsApproval: true, (run, id, call) => new IssueRefund(run, id, call.Arg("order"))),
        ["ship_replacement"] = new("ship_replacement", false, (run, id, call) => new ShipReplacement(run, id, call.Arg("order"))),
        ["lookup_order"] = new("lookup_order", false, (run, id, call) => new LookupOrder(run, id, call.Arg("order"))),
        ["refund_policy"] = new("refund_policy", false, (run, id, call) => new CheckRefundPolicy(run, id, call.Arg("order")))
    };

    // A tool argument comes back as a string after a trip through Marten, and as a JsonElement after a trip through
    // Wolverine's own serializer (a TakeTurn recovered from the durable inbox), so read it either way
#region sample_hybrid_agent_tool_arguments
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
#endregion

    public static string Lookup(ToolLedger ledger, string order)
    {
        ledger.Record("lookup_order", order);
        return $"order {order}: 1 kettle, $40, delivered broken";
    }

    public static string Policy(ToolLedger ledger, string order)
    {
        ledger.Record("refund_policy", order);
        return "damaged goods are refunded in full";
    }
}

/// <summary>FICC over whatever IChatClient is registered, and the tools the agent offers the model</summary>
public class HybridAgentModel
{
    public const int MaximumIterationsPerTurn = 6;

    public HybridAgentModel(IChatClient model, ToolLedger ledger)
    {
#region sample_hybrid_agent_tools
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
#endregion
    }

    public FunctionInvokingChatClient Client { get; }
    public AITool[] InlineReadTools { get; }
    public IList<AITool> Tools { get; }

    // The run id rides along so the scripted model can tell runs apart; a real model does not need it
    public static ChatOptions Options(Guid runId, IList<AITool> tools) => new()
    {
        Tools = tools,
        AdditionalProperties = new AdditionalPropertiesDictionary { ["run_id"] = runId.ToString() }
    };
}

public static class HybridAgentHandler
{
#region sample_hybrid_agent_turn_handler
    // The model call is a message on its own queue: retries, parallelism caps and rate limits apply to it
    public static async Task<TurnCompleted> Handle(TakeTurn command, HybridAgentModel agent, CancellationToken cancellation)
    {
        var response = await agent.Client.GetResponseAsync(command.Conversation,
            HybridAgentModel.Options(command.HybridRunId, agent.Tools), cancellation);

        return new TurnCompleted(command.HybridRunId, command.Turn, response.Messages.ToList());
    }
#endregion

#region sample_hybrid_agent_durable_tool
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
#endregion

    // Long-running: this only places the request. The answer arrives later as ReplacementShipped
    public static void Handle(ShipReplacement command, Warehouse warehouse, ToolLedger ledger)
    {
        ledger.Record("ship_replacement", command.Order);
        warehouse.Requests.Enqueue(command);
    }

    public static DurableToolFinished Handle(LookupOrder command, ToolLedger ledger)
        => new(command.HybridRunId, command.CallId, HybridTools.Lookup(ledger, command.Order));

    public static DurableToolFinished Handle(CheckRefundPolicy command, ToolLedger ledger)
        => new(command.HybridRunId, command.CallId, HybridTools.Policy(ledger, command.Order));

    public static void Handle(ApprovalNeeded request, ApprovalInbox inbox) => inbox.Requests.Enqueue(request);

    public static void Handle(HybridAnswered _) { }
    public static void Handle(HybridGaveUp _) { }
    public static void Handle(HybridStuck _) { }
}

public static class HybridAgentLoopRegistration
{
    public static IServiceCollection AddHybridAgentLoop(this IServiceCollection services)
    {
        // Swap the scripted model for a real provider's IChatClient
        services.AddSingleton<ScriptedChatClient>();
        services.AddSingleton<IChatClient>(s => s.GetRequiredService<ScriptedChatClient>());

        services.AddSingleton<HybridAgentModel>();
        services.AddSingleton<ToolLedger>();
        services.AddSingleton<PaymentGateway>();
        services.AddSingleton<Faults>();
        services.AddSingleton<Warehouse>();
        services.AddSingleton<ApprovalInbox>();
        return services;
    }
}

/// <summary>
/// A scripted stand-in for an LLM behind Microsoft.Extensions.AI's IChatClient. It picks its next move from the tool
/// results already in the conversation, issues a fresh call id on every call (as a real model does when it is asked
/// again), can fail a given call with a 429 once, and checks every request against the rules a real provider enforces
/// </summary>
public class ScriptedChatClient : IChatClient
{
    private readonly ConcurrentDictionary<string, int> _calls = new();
    private readonly ConcurrentDictionary<string, int> _failOnCall = new();

    /// <summary>Requests a real provider would have refused: "run id: problem"</summary>
    public ConcurrentBag<string> Violations { get; } = [];

    public int CallsFor(Guid runId) => _calls.GetValueOrDefault(runId.ToString());
    public string[] ViolationsFor(Guid runId) => Violations.Where(x => x.StartsWith(runId.ToString())).ToArray();

    /// <summary>The model call with this number (1-based, counted across the whole run) fails once with a 429</summary>
    public void FailCallOnce(Guid runId, int callNumber) => _failOnCall[runId.ToString()] = callNumber;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var run = options?.AdditionalProperties?.TryGetValue("run_id", out var value) == true ? value?.ToString() ?? "none" : "none";
        var number = _calls.AddOrUpdate(run, 1, (_, count) => count + 1);

        if (_failOnCall.TryGetValue(run, out var failing) && failing == number && _failOnCall.TryRemove(run, out _))
        {
            throw new HttpRequestException("429 Too Many Requests", null, HttpStatusCode.TooManyRequests);
        }

        var history = messages.ToList();
        checkProviderRules(run, history);

        var question = history.First(x => x.Role == ChatRole.User).Text;
        var order = question.Split(' ')[^1];
        var results = ToolResults(history);
        var toolsOffered = options?.Tools?.Select(x => x.Name).ToHashSet() ?? [];

        var reply = question.Split(' ')[0] switch
        {
            "refund" when !results.ContainsKey("lookup_order") || !results.ContainsKey("refund_policy")
                => calls(("lookup_order", order), ("refund_policy", order)),
            "refund" when !results.ContainsKey("issue_refund") => calls(("issue_refund", order)),
            "refund" => text($"Done. {results["issue_refund"]}"),

            "research" when !results.ContainsKey("lookup_order") || !results.ContainsKey("refund_policy")
                => calls(("lookup_order", order), ("refund_policy", order)),
            "research" => text($"Order {order}: {results["lookup_order"]}; {results["refund_policy"]}"),

            // One response asking for an inline tool and a long-running durable tool at the same time
            "replace" when !results.ContainsKey("lookup_order") || !results.ContainsKey("ship_replacement")
                => calls(("lookup_order", order), ("ship_replacement", order)),
            "replace" => text($"Replacement on its way: {results["ship_replacement"]}"),

            "email" when !results.ContainsKey("send_email") => calls(("send_email", order)),
            "email" => text($"Emailed: {results["send_email"]}"),

            // Keeps searching as long as it is offered the search tool; answers once it isn't
            "find" when toolsOffered.Contains("search") => calls(("search", order)),
            "find" => text("I could not find it"),

            _ => text("I don't know how to help with that")
        };

        return Task.FromResult(new ChatResponse(reply));
    }

    /// <summary>The latest result per tool name, matched through the call ids in the conversation</summary>
    public static Dictionary<string, string> ToolResults(IEnumerable<ChatMessage> history)
    {
        var contents = history.SelectMany(x => x.Contents).ToList();
        var names = new Dictionary<string, string>();
        foreach (var call in contents.OfType<FunctionCallContent>()) names[call.CallId] = call.Name;

        var results = new Dictionary<string, string>();
        foreach (var result in contents.OfType<FunctionResultContent>())
        {
            if (names.TryGetValue(result.CallId, out var name)) results[name] = HybridTools.Text(result.Result);
        }

        return results;
    }

    private static ChatMessage calls(params (string Tool, string Order)[] requested)
        => new(ChatRole.Assistant, requested
            .Select(x => (AIContent)new FunctionCallContent($"call_{Guid.NewGuid():N}"[..13], x.Tool,
                new Dictionary<string, object?> { ["order"] = x.Order }))
            .ToList());

    private static ChatMessage text(string answer) => new(ChatRole.Assistant, answer);

    // What OpenAI and Anthropic refuse: approval content (FICC's own bookkeeping) reaching the model, and a tool call
    // without its result in the tool messages that immediately follow it
    private void checkProviderRules(string run, List<ChatMessage> history)
    {
        for (var i = 0; i < history.Count; i++)
        {
            var contents = history[i].Contents;
            if (contents.Any(x => x is ToolApprovalRequestContent or ToolApprovalResponseContent))
            {
                Violations.Add($"{run}: message {i} sends approval content to the model");
            }

            var callIds = contents.OfType<FunctionCallContent>().Where(x => !x.InformationalOnly).Select(x => x.CallId).ToList();
            if (callIds.Count == 0) continue;

            var answered = history.Skip(i + 1).TakeWhile(x => x.Role == ChatRole.Tool)
                .SelectMany(x => x.Contents).OfType<FunctionResultContent>().Select(x => x.CallId).ToHashSet();
            foreach (var missing in callIds.Where(x => !answered.Contains(x)))
            {
                Violations.Add($"{run}: call {missing} in message {i} has no result right after it");
            }
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates()) yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }
}

/// <summary>Counts every tool invocation, by "tool:order", wherever it ran</summary>
public class ToolLedger
{
    public ConcurrentDictionary<string, int> Invocations { get; } = new();
    public int Count(string tool, string order) => Invocations.GetValueOrDefault($"{tool}:{order}");
    public void Record(string tool, string order) => Invocations.AddOrUpdate($"{tool}:{order}", 1, (_, n) => n + 1);
}

/// <summary>An external payment API that is not in our database. It dedupes on the idempotency key it is given</summary>
public class PaymentGateway
{
    public ConcurrentBag<string> Calls { get; } = [];
    public ConcurrentDictionary<string, string> Refunds { get; } = new();

    public void Refund(string idempotencyKey, string order)
    {
        Calls.Add(idempotencyKey);
        Refunds.TryAdd(idempotencyKey, order);
    }
}

/// <summary>Faults injected into tool handlers: the key fails once, after the tool's effect and before the commit</summary>
public class Faults
{
    private readonly ConcurrentDictionary<string, bool> _once = new();
    public void FailOnce(string key) => _once[key] = true;

    public void ThrowIfScheduled(string key)
    {
        if (_once.TryRemove(key, out _)) throw new InvalidOperationException($"Simulated crash in {key} after its effect, before the commit");
    }
}

public class Warehouse
{
    public ConcurrentQueue<ShipReplacement> Requests { get; } = new();
}

public class ApprovalInbox
{
    public ConcurrentQueue<ApprovalNeeded> Requests { get; } = new();
}

/// <summary>Refunds are rows in our own database, written in the same transaction as the handler's inbox mark</summary>
public class RefundIssued
{
    public Guid Id { get; set; }
    public string Order { get; set; } = "";
    public Guid RunId { get; set; }
    public string? CallId { get; set; }
}

public static class HybridAgentConfiguration
{
    public static void Configure(WolverineOptions opts)
    {
        #region sample_hybrid_agent_configuration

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

        #endregion
    }
}
