using System.Collections.Concurrent;
using ActorTests.Backends;
using ActorTests.Specs;
using Alba;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using Bobcat.Xunit;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Http;
using Wolverine.RDBMS;

namespace ActorTests.Recipes;

/// <summary>What the approvers were sent, kept where a specification can read the token out of it</summary>
public class RecordingNotifier : IApproverNotifier
{
    private readonly ConcurrentQueue<string> _messages = new();

    public Task NotifyAsync(string approver, string message)
    {
        _messages.Enqueue(message);
        return Task.CompletedTask;
    }

    /// <summary>The token in the link an approver was sent for an expense, or null when nobody was sent one</summary>
    public string? TokenFor(Guid expense)
    {
        var marker = $"/expenses/approvals/{expense:N}.";
        var message = _messages.LastOrDefault(x => x.Contains(marker));
        return message?[(message.IndexOf(marker, StringComparison.Ordinal) + "/expenses/approvals/".Length)..];
    }
}

/// <summary>
///     The callback token recipe (CallbackTokens.cs) on one node, behind Wolverine.Http: the Expense actor, the handler
///     that reaches the approver, and the endpoint the approver answers through
/// </summary>
public class CallbackSpecHost : IAsyncLifetime
{
    private const string Schema = "actor_recipes_callbacks";
    private static readonly PostgresqlActors Backend = new();

    public IAlbaHost Host { get; private set; } = null!;

    public RecordingNotifier Notifier { get; } = new();

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.ApplicationAssembly = typeof(Expense).Assembly;
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType<Expense>()
                .IncludeType(typeof(AskForApprovalHandler));
            opts.AddSagaType(typeof(Expense));

            // The specifications move the application's clock themselves
            opts.Services.ShareClock();
            opts.Services.CaptureLogs();
            opts.Services.AddSingleton<IApproverNotifier>(Notifier);

            Backend.PersistMessages(opts, Schema);

            opts.UseActors(actors =>
            {
                actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "callbacks", 2));

                // Only a specification's own "time passes" step delivers a reminder
                actors.ReminderPollingTime = 1.Hours();
            });

            opts.Services.AddResourceSetupOnStartup();
        });

        builder.Services.AddWolverineHttp();

        Host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the callback endpoint", t => t != typeof(ApprovalCallbackEndpoint));
                q.Includes.WithCondition("The callback endpoint", t => t == typeof(ApprovalCallbackEndpoint));
            })));

        await Host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        BobcatClock.Reset();
        await Host.DisposeAsync();
    }
}

// GH-6958, part 2, decided 12/29: callback tokens are a recipe on request-then-continue (GH-6940), with no API of their
// own. These specifications run the recipe's sample (CallbackTokens.cs).
//
// From the Pending specifications (Planned/client_push_and_callbacks_6958.cs, now gone):
// - "a callback created by a failed message does not exist" is not here. The token is in the actor's state and its
//   request is a cascaded message, so both are saved and sent together or not at all, which is Wolverine's own behaviour
//   and specified where it belongs (request_then_continue.cs: "a failed message sends no request and sets no timeout").
//   What the recipe adds is stated the other way round: the token leaves with the saved expense
// - "an answer given on another node reaches the actor" and "a pending callback survives a handover" are not here. The
//   completion is an ordinary ask through the actor's mailbox, and the pending token is the actor's saved state and one
//   reminder, so nothing of a callback is held in memory. Asks across nodes and reminders across a handover belong to
//   the specifications of those features (ask_through_the_mailbox.cs, a_slot_changes_owner.cs)
// - "a caller the application does not authorize is refused" is not here: the endpoint is the application's own
//   Wolverine.Http endpoint, and what authorizes its callers is ASP.NET Core's, not the recipe's
// - CHANGED: the pending token is kept in the actor's state, as a hash, and the token carries the actor's id, so the
//   endpoint needs no table of its own. The token is not signed. A refusal is the endpoint's answer (404, 409, 410)
//   because the endpoint asks the actor instead of sending to it
[BobcatFeature("Callback tokens")]
public class callback_tokens(CallbackSpecHost app) : ActorVocabulary(app.Host), IClassFixture<CallbackSpecHost>
{
    private readonly Guid theExpense = Guid.NewGuid();
    private IScenarioResult? _response;

    [BobcatSpec(Rule = "A token is recorded with the actor, and its timeout set, in the same transaction that hands the token out")]
    public async Task the_token_leaves_with_the_saved_expense()
    {
        GivenTheClockReads("09:00");

        await WhenReceived(new SubmitExpense(theExpense, 120m, "the approver"));

        ThenTheApproverWasSentAToken(theExpense);
        await ThenTheExpenseKeepsOnlyTheHash(theExpense);
        await ThenTheExpenseIs(theExpense, "waiting for approval");
        await ThenReminderDueIn(typeof(Expense), theExpense, "approval-timeout", "3 days");
    }

    [BobcatSpec(Rule = "Completing a token over HTTP hands the answer to the actor through its own mailbox")]
    public async Task the_approver_answers_with_the_token()
    {
        await GivenSubmitted(theExpense);

        await WhenTheApproverPosts("approved", theExpense);

        ThenTheStatusIs(204);
        await ThenTheExpenseIs(theExpense, "approved");
    }

    [BobcatSpec(Rule = "A token can be completed once. A token that is unknown, used or past its time is refused")]
    public async Task a_second_answer_with_the_same_token_is_refused()
    {
        await GivenSubmitted(theExpense);
        await GivenTheApproverPosted("approved", theExpense);

        await WhenTheApproverPosts("rejected", theExpense);

        ThenTheStatusIs(409);
        await ThenTheExpenseIs(theExpense, "approved");
    }

    [BobcatSpec(Rule = "A token can be completed once. A token that is unknown, used or past its time is refused")]
    public async Task a_token_that_was_never_handed_out_is_refused()
    {
        await GivenSubmitted(theExpense);

        await WhenPostedWithATokenNeverHandedOut("approved", theExpense);

        ThenTheStatusIs(404);
        await ThenTheExpenseIs(theExpense, "waiting for approval");
    }

    [BobcatSpec(Rule = "A token can be completed once. A token that is unknown, used or past its time is refused")]
    public async Task a_token_for_an_expense_nobody_submitted_is_refused()
    {
        await WhenPostedWithATokenNeverHandedOut("approved", theExpense);

        ThenTheStatusIs(404);
        await ThenNotRegistered(typeof(Expense), theExpense);
    }

    [BobcatSpec(Rule = "A token can be completed once. A token that is unknown, used or past its time is refused")]
    public async Task something_that_is_not_a_token_is_refused()
    {
        await WhenPostedWith("approved", "not-a-token");

        ThenTheStatusIs(404);
    }

    [BobcatSpec(Rule = "A token can be completed once. A token that is unknown, used or past its time is refused")]
    public async Task a_token_answered_after_its_time_is_up_is_refused()
    {
        GivenTheClockReads("09:00");
        await GivenSubmitted(theExpense);
        GivenTimeHasPassedWithoutTheReminder("4 days");

        await WhenTheApproverPosts("approved", theExpense);

        ThenTheStatusIs(410);
        await ThenTheExpenseIs(theExpense, "waiting for approval");
    }

    [BobcatSpec(Rule = "A token nobody completes in time tells the actor so, once")]
    public async Task the_expense_is_told_when_nobody_answered_in_time()
    {
        GivenTheClockReads("09:00");
        await GivenSubmitted(theExpense);

        await WhenElapsed("3 days");

        await ThenTheExpenseIs(theExpense, "timed out");
        await ThenNoReminders(typeof(Expense), theExpense);
    }

    [BobcatSpec(Rule = "A token nobody completes in time tells the actor so, once")]
    public async Task an_answer_after_the_timeout_was_handled_is_refused()
    {
        GivenTheClockReads("09:00");
        await GivenSubmitted(theExpense);
        await GivenTimeHasPassed("3 days");

        await WhenTheApproverPosts("approved", theExpense);

        ThenTheStatusIs(410);
        await ThenTheExpenseIs(theExpense, "timed out");
    }

    [BobcatSpec(Rule = "Completing a token cancels its timeout")]
    public async Task completing_a_token_cancels_its_timeout()
    {
        await GivenSubmitted(theExpense);

        await WhenTheApproverPosts("approved", theExpense);

        // Read before any time passes: a timeout that was only left to come due would still be there
        ThenTheStatusIs(204);
        await ThenNoReminders(typeof(Expense), theExpense);
    }

    // ---- arrange ---------------------------------------------------------------------------

    [Given("the expense {expense} was submitted, and its approver was sent a link with a token")]
    public async Task GivenSubmitted(Guid expense)
    {
        await GivenReceived(new SubmitExpense(expense, 120m, "the approver"));
        SpecAssert.Fact(app.Notifier.TokenFor(expense) != null, "the approver was sent a token");
    }

    [Given("the approver has posted {decision} to the link for the expense {expense}")]
    public async Task GivenTheApproverPosted(string decision, Guid expense)
    {
        var response = await postAsync(tokenOf(expense), decision);
        SpecAssert.Check("status", response.Context.Response.StatusCode, 204);
    }

    [Given("{time} have passed, and the timeout's reminder was handled")]
    public Task GivenTimeHasPassed(string time) => letTimePassAsync(Elapsed.Parse(time));

    [Given("{time} have passed, and the timeout's reminder is still to be delivered")]
    public void GivenTimeHasPassedWithoutTheReminder(string time) => moveTheClock(Elapsed.Parse(time));

    // ---- act -------------------------------------------------------------------------------

    [When("the approver posts {decision} to the link for the expense {expense}")]
    public async Task WhenTheApproverPosts(string decision, Guid expense) =>
        _response = await postAsync(tokenOf(expense), decision);

    [When("{decision} is posted with a token for the expense {expense} that was never handed out")]
    public async Task WhenPostedWithATokenNeverHandedOut(string decision, Guid expense) =>
        _response = await postAsync(CallbackToken.New(expense), decision);

    [When("{decision} is posted to /expenses/approvals/{token}")]
    public async Task WhenPostedWith(string decision, string token) => _response = await postAsync(token, decision);

    [When("{time} pass")]
    public Task WhenElapsed(string time) => letTimePassAsync(Elapsed.Parse(time));

    // ---- assert ----------------------------------------------------------------------------

    [Then("the approver was sent a link with a token for the expense {expense}")]
    public void ThenTheApproverWasSentAToken(Guid expense) =>
        SpecAssert.Fact(app.Notifier.TokenFor(expense) != null, "the approver was sent a token");

    [Then("the expense {expense} has saved the token's hash, and not the token")]
    public async Task ThenTheExpenseKeepsOnlyTheHash(Guid expense)
    {
        var token = tokenOf(expense);
        var saved = await theRegistry.StateAsync<Expense>(expense);
        SpecAssert.Check("token hash", saved?.TokenHash, CallbackToken.HashOf(token));
        SpecAssert.Fact(saved?.TokenHash != token, "the saved state does not hold the token itself");
    }

    [Then("the response status is {status}")]
    public void ThenTheStatusIs(int status) =>
        SpecAssert.Check("status", _response?.Context.Response.StatusCode ?? -1, status);

    [Then("the expense {expense} is {status}")]
    public async Task ThenTheExpenseIs(Guid expense, string status) =>
        SpecAssert.Check("status", (await theRegistry.StateAsync<Expense>(expense))?.Status ?? "(no expense)", status);

    // ---- how ---------------------------------------------------------------------------------

    private string tokenOf(Guid expense) =>
        app.Notifier.TokenFor(expense) ?? throw new InvalidOperationException($"Nobody was sent a token for expense {expense}");

    private Task<IScenarioResult> postAsync(string token, string decision) =>
        app.Host.Scenario(x =>
        {
            x.Post.Json(new ApprovalDecision(decision == "approved")).ToUrl($"/expenses/approvals/{token}");
            x.IgnoreStatusCode();
        });

    private static void moveTheClock(TimeSpan duration)
    {
        var clock = BobcatClock.Controllable();
        clock.SetUtcNow(clock.GetUtcNow() + duration);
    }

    // The clock moves, and then the slots look for the reminders that came due and their messages are handled
    private async Task letTimePassAsync(TimeSpan duration)
    {
        moveTheClock(duration);

        var actors = theRuntime.ActorRuntime()!;
        actors.FireDueReminders();
        await SpecAssert.EventuallyAsync("reminders still being handled", () => actors.HasRemindersInFlight(), false,
            timeout: Timeout);
    }
}
