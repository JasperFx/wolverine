using Bobcat;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Tracking;

namespace ActorTests.Specs;

// GH-6940. The steps about request-then-continue: an order asks credit accounts for credit checks with Request(), and
// gets each reply, or word that none came in time, as a new message in its own mailbox
public abstract partial class ActorSpec
{
    [Given("the customer {customer} has a credit account that will {stance}")]
    public async Task GivenCreditAccount(Guid customer, CreditStance stance)
    {
        if (stance == CreditStance.ApproveSlowly) shutTheValveUntilCleanUp(customer);
        await GivenReceived(new OpenCreditAccount(customer, stance));
    }

    [When("the credit account of {customer} is let through, and its answer is handled")]
    public async Task WhenTheCreditAccountIsLetThrough(Guid customer)
    {
        await App.Host.TrackActivity().Timeout(Timeout)
            .WaitForMessageToBeReceivedAt<CreditDecision>(App.Host)
            .ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(_ =>
            {
                Valve.Open(customer);
                return Task.CompletedTask;
            }));
    }

    [Given("{message} was sent, and nobody waited for it to be handled")]
    public async Task GivenSentWithoutWaiting(object message) => await App.Host.MessageBus().SendAsync(message);

    [Given("the credit account of {customer} has started on a credit check")]
    public Task GivenTheCreditCheckHasStarted(Guid customer) =>
        SpecAssert.EventuallyAsync("credit checks waiting", () => Valve.WaitingAt(customer), 1, timeout: Timeout);

    [Then("the order {id} has the log {log}")]
    public Task ThenTheOrderLog(Guid id, string log) =>
        SpecAssert.EventuallyAsync("log",
            async () => string.Join("; ", (await theRegistry.StateAsync<ShopOrder>(id))?.Log ?? []), log, timeout: Timeout);

    [Then("the order {id}'s log ends with {entry}")]
    public Task ThenTheOrderLogEndsWith(Guid id, string entry) =>
        SpecAssert.EventuallyAsync("last entry",
            async () => (await theRegistry.StateAsync<ShopOrder>(id))?.Log.LastOrDefault() ?? "(empty)", entry, timeout: Timeout);

    [Then("the order {id} is waiting on {count} credit decision(s)")]
    public async Task ThenTheOrderIsWaitingOn(Guid id, int count) =>
        SpecAssert.Check("waiting on", (await theRegistry.StateAsync<ShopOrder>(id))?.Pending.Count ?? -1, count);

    [Then("the order {id} has {count} timeout(s) set for a credit decision")]
    public async Task ThenTheOrderHasTimeouts(Guid id, int count)
    {
        var reminders = await theRegistry.RemindersAsync(UriOf(typeof(ShopOrder), id));
        SpecAssert.Check("timeouts", reminders.Count(x => x.Name.StartsWith("request:", StringComparison.Ordinal)), count);
    }

    [Then("the order {id} and the credit account of {customer} are in {where} slot(s)")]
    public void ThenTheSlots(Guid id, Guid customer, string where)
    {
        var same = mailboxSlotOf(typeof(ShopOrder), id).Index == mailboxSlotOf(typeof(CreditAccount), customer).Index;
        SpecAssert.Check("slots", same ? "the same" : "different", where);
    }

    /// <summary>A customer whose credit account is, or is not, in the order's slot</summary>
    protected Guid aCustomerInTheSlotOf(Guid order, bool same)
    {
        var slot = mailboxSlotOf(typeof(ShopOrder), order).Index;
        while (true)
        {
            var customer = Guid.NewGuid();
            if (mailboxSlotOf(typeof(CreditAccount), customer).Index == slot == same) return customer;
        }
    }
}
