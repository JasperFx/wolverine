using Microsoft.AspNetCore.Http;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Http;

namespace ActorTests.Recipes;

// GH-6958, part 2: an actor hands work to something outside Wolverine (a person approving, a payment provider's webhook)
// and gets the answer over HTTP. The token, its hash, its one use and its timeout are Request() with a reply token
// (GH-7088). What is left for the application, and is the recipe, is the message that carries the token out, the endpoint
// the answer comes in through, and its status codes. The documentation's samples (docs/guide/durability/actor-recipes.md),
// run by the specifications in callback_tokens.cs

#region sample_actor_callback_messages

public record SubmitExpense(Guid ExpenseId, decimal Amount, string Approver);

// The request. Handed to whatever reaches the approver: an email with a link, a chat message, another company's system
public record AskForApproval(Guid ExpenseId, decimal Amount, string Approver, string Token);

// The reply, and the body of the callback. It doesn't say which expense it's for, because the token does
public record ApprovalDecision(bool Approved);

#endregion

#region sample_actor_callback_actor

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

#endregion

/// <summary>Whatever reaches an approver. The application's own</summary>
public interface IApproverNotifier
{
    Task NotifyAsync(string approver, string message);
}

#region sample_actor_callback_endpoint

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

#endregion
