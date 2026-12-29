using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Http;

namespace ActorTests.Recipes;

// GH-6958, part 2, decided 12/29: a callback token is a recipe on request-then-continue (GH-6940), not a feature. An
// actor hands work to something outside Wolverine (a person approving, a payment provider's webhook), with a token
// nobody can guess; the token is recorded with the actor in the same transaction that sends it out; an HTTP endpoint
// completes it by asking the actor through its mailbox, which refuses a token it doesn't know, one that was used and one
// whose time is up; and the timeout is a one-time reminder, cancelled when the token is completed. The documentation's
// samples (docs/guide/durability/actors.md), run by the specifications in callback_tokens.cs

#region sample_actor_callback_token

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

#endregion

#region sample_actor_callback_messages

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

#endregion

#region sample_actor_callback_actor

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

#endregion
