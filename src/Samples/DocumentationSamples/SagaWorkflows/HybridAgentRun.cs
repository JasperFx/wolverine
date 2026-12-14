using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.AI;
using Wolverine;
using Wolverine.Persistence.Sagas;

namespace SagaWorkflows.HybridAgentLoop;

// An LLM agent built on Microsoft.Extensions.AI, with Wolverine for durability. FunctionInvokingChatClient (FICC) runs
// the model loop for one turn and invokes the fast, read-only tools inline. Every tool that has a side effect, takes a
// long time or needs a person is declared to the model but never invoked by FICC: the turn ends with that call
// unresolved, and the HybridRun saga takes over. It runs the tool as a durable message, waits for its result or for a
// person, and starts the next turn once nothing is outstanding.

#region sample_hybrid_agent_messages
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
#endregion

/// <summary>
/// The conversation. FICC owns the loop inside a turn; this saga owns the loop between turns. It stores the transcript
/// as Microsoft.Extensions.AI ChatMessages, so whatever FICC returned (function calls, results, approval requests)
/// goes through Marten and comes back for the next turn
/// </summary>
#region sample_hybrid_agent_saga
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
#endregion
