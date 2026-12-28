using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs;

// GH-6940. The actors the request-then-continue specifications are written about: an order that asks for credit checks
// on its customers, and the customers' credit accounts that answer them. Everything a specification asserts is in the
// order's own stored state

/// <summary>How a credit account answers a credit check</summary>
public enum CreditStance
{
    /// <summary>Approves at once</summary>
    Approve,

    /// <summary>Refuses at once</summary>
    Refuse,

    /// <summary>Never answers</summary>
    Silent,

    /// <summary>Fails every attempt, so the check is dead-lettered</summary>
    Fail,

    /// <summary>Approves, but only once its valve is opened (<see cref="Valve" />, keyed by the customer)</summary>
    ApproveSlowly,

    /// <summary>Approves with a decision the order's handler cannot take</summary>
    ApproveWithAPoisonedDecision
}

public record OpenCreditAccount([property: SagaIdentity] Guid CustomerId, CreditStance Stance);

public record CheckCredit([property: SagaIdentity] Guid CustomerId);

/// <summary>The answer to a credit check. It carries no id for the order that asked</summary>
public record CreditDecision(Guid CustomerId, bool Approved, bool Poisoned = false);

/// <summary>A credit check answered by a plain message handler, not by an actor</summary>
public record CheckCreditWithTheBureau(Guid CustomerId);

public record PlaceOrder([property: SagaIdentity] Guid OrderId, Guid CustomerId);

public record PlaceOrderThroughTheBureau([property: SagaIdentity] Guid OrderId, Guid CustomerId);

public record PlaceOrderWithChecks([property: SagaIdentity] Guid OrderId, Guid[] Customers);

public record RecheckCreditAndFail([property: SagaIdentity] Guid OrderId);

public record ChangeDeliveryAddress([property: SagaIdentity] Guid OrderId, string Address);

/// <summary>
///     An order. Placing it asks for a credit check on each of its customers, which must be answered within 30 seconds.
///     The order keeps the requests it made by the id <c>Request()</c> gave each one, under a label: "the customer" for
///     an order with one customer, "A", "B", "C" for several
/// </summary>
[WolverineIgnore]
[Actor("shop-order")]
public class ShopOrder : Actor
{
    public static readonly TimeSpan CreditTimeout = TimeSpan.FromSeconds(30);

    public Guid Id { get; set; }
    public string Address { get; set; } = "";

    /// <summary>Every request the order made: its id, and the label of the customer it is about</summary>
    public Dictionary<Guid, string> Requests { get; set; } = new();

    /// <summary>The requests still waiting for a reply or a timeout</summary>
    public List<Guid> Pending { get; set; } = [];

    /// <summary>What happened to the order, in the order it happened</summary>
    public List<string> Log { get; set; } = [];

    public static ShopOrder Start(PlaceOrder command)
    {
        var order = new ShopOrder { Id = command.OrderId };
        order.ask(new CheckCredit(command.CustomerId), "the customer");
        return order;
    }

    public static ShopOrder Start(PlaceOrderThroughTheBureau command)
    {
        var order = new ShopOrder { Id = command.OrderId };
        order.ask(new CheckCreditWithTheBureau(command.CustomerId), "the customer");
        return order;
    }

    // GH-6940, decision 3.4: fan-out is a recipe on top of Request(), not a feature. Ask each, keep the ids, tick each off
    public static ShopOrder Start(PlaceOrderWithChecks command)
    {
        var order = new ShopOrder { Id = command.OrderId };
        for (var i = 0; i < command.Customers.Length; i++)
        {
            order.ask(new CheckCredit(command.Customers[i]), ((char)('A' + i)).ToString());
        }

        return order;
    }

    public void Handle(RecheckCreditAndFail command)
    {
        ask(new CheckCredit(Guid.NewGuid()), "a recheck");
        throw new InvalidOperationException("The order could not be rechecked");
    }

    public void Handle(ChangeDeliveryAddress command)
    {
        Address = command.Address;
        Log.Add("address changed");
    }

    public void Handle(CreditDecision decision, Envelope envelope)
    {
        if (decision.Poisoned) throw new InvalidOperationException("The order cannot take this credit decision");

        // GH-6940, decision 3.2: the reply says which request it answers
        var answered = ActorRequests.RequestIdOf(envelope) ?? Guid.Empty;
        var label = Requests.TryGetValue(answered, out var found) ? found : "a request it never made";

        // Decision 3.3: a reply after the timeout was handled is still delivered, and the order decides what to do
        var late = !Pending.Remove(answered);

        Log.Add($"{(decision.Approved ? "approved" : "refused")} for {label}{(late ? ", late" : "")}");
        if (!late && Pending.Count == 0 && Requests.Count > 1) Log.Add("every check answered");
    }

    public void Handle(RequestTimedOut<CheckCredit> timedOut)
    {
        Pending.Remove(timedOut.RequestId);
        Log.Add($"no credit decision in time for {Requests.GetValueOrDefault(timedOut.RequestId, "a request it never made")}");
    }

    public void Handle(Fault<CheckCredit> fault) => Log.Add("the credit check failed");

    // Generic, so the timeout is a RequestTimedOut<CheckCredit> and not a RequestTimedOut<object>
    private void ask<TRequest>(TRequest request, string label) where TRequest : notnull
    {
        var id = Request(request, CreditTimeout);
        Requests[id] = label;
        Pending.Add(id);
    }
}

/// <summary>One customer's credit account, which answers credit checks as its stance says</summary>
[WolverineIgnore]
[Actor("credit-account")]
public class CreditAccount : Actor
{
    public Guid Id { get; set; }
    public CreditStance Stance { get; set; }
    public int Checks { get; set; }

    public static CreditAccount Start(OpenCreditAccount command) => new() { Id = command.CustomerId, Stance = command.Stance };

    public async Task<CreditDecision?> Handle(CheckCredit check)
    {
        Checks++;
        switch (Stance)
        {
            case CreditStance.Approve:
                return new CreditDecision(Id, true);
            case CreditStance.Refuse:
                return new CreditDecision(Id, false);
            case CreditStance.Fail:
                throw new InvalidOperationException("The credit account is unavailable");
            case CreditStance.ApproveSlowly:
                await Valve.PassageOf(Id);
                return new CreditDecision(Id, true);
            case CreditStance.ApproveWithAPoisonedDecision:
                return new CreditDecision(Id, true, Poisoned: true);
            default:
                return null;
        }
    }
}

/// <summary>A plain message handler that answers credit checks: approves every one</summary>
[WolverineIgnore]
public static class CreditBureau
{
    public static CreditDecision Handle(CheckCreditWithTheBureau check) => new(check.CustomerId, true);
}
