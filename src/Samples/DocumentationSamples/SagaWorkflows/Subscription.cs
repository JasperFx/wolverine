using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using JasperFx;
using Wolverine;

namespace SagaWorkflows.Subscriptions;

// The subscription as a document saga. A signal that arrives after the subscription ended -- cancelled, or out of
// billing periods -- is dropped: [SagaMissing(Discard)] on the saga type covers every message it handles.
// Kept after it finishes, so the queries still answer for a closed subscription.
#region sample_subscription_saga
[SagaMissing(SagaMissingBehavior.Discard)]
[RetainWhenCompleted(Days = 30)]
public class Subscription : Saga, IRevisioned
{
    public Guid Id { get; set; }

    public string CustomerId { get; set; } = "";
    public TimeSpan BillingPeriod { get; set; }
    public int MaxBillingPeriods { get; set; }

    // Everything Temporal's queries read is a property here
    public bool InTrial { get; set; } = true;
    public int BillingPeriodNumber { get; set; } = 1;
    public decimal BillingPeriodCharge { get; set; }
    public decimal TotalCharged { get; set; }

    public static (Subscription, SendEmail, TrialEnded) Start(StartSubscription command)
        => (new Subscription
            {
                Id = command.SubscriptionId,
                CustomerId = command.CustomerId,
                BillingPeriod = command.BillingPeriod,
                MaxBillingPeriods = command.MaxBillingPeriods,
                BillingPeriodCharge = command.InitialCharge
            },
            new SendEmail(command.SubscriptionId, command.CustomerId, EmailKind.Welcome),
            new TrialEnded(command.SubscriptionId, command.TrialPeriod));

    public OutgoingMessages Handle(TrialEnded _)
    {
        InTrial = false;
        return chargeOrFinish();
    }

    // No "is this the timeout for the current period?" guard: a timeout a later one replaced never gets here
    public OutgoingMessages Handle(BillingPeriodEnded ended) => chargeOrFinish();

    public SendEmail Handle(CancelSubscription _)
    {
        // Temporal notices a cancellation after the trial only when its sleep() wakes up. A saga hears it at once
        MarkCompleted();
        return new SendEmail(Id, CustomerId, InTrial ? EmailKind.CancelledDuringTrial : EmailKind.SubscriptionFinished);
    }

    public void Handle(UpdateBillingCharge update) => BillingPeriodCharge = update.Amount;

    // The new plan's billing period starts now. The BillingPeriodEnded this returns replaces the pending one
    public BillingPeriodEnded Handle(ChangePlan change)
    {
        BillingPeriodCharge = change.Charge;
        BillingPeriod = change.BillingPeriod;
        return new BillingPeriodEnded(Id, BillingPeriodNumber, BillingPeriod);
    }

    // The body of Temporal's while (true) loop: one billing period per timeout
    private OutgoingMessages chargeOrFinish()
    {
        if (BillingPeriodNumber > MaxBillingPeriods)
        {
            MarkCompleted();
            return [new SendEmail(Id, CustomerId, EmailKind.SubscriptionOver)];
        }

        var charge = new ChargeCustomer(Id, CustomerId, BillingPeriodNumber, BillingPeriodCharge);
        TotalCharged += BillingPeriodCharge;
        BillingPeriodNumber++;

        return [charge, new BillingPeriodEnded(Id, BillingPeriodNumber, BillingPeriod)];
    }
}
#endregion
