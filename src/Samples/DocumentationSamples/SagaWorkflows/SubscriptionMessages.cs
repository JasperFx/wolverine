using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Persistence.Sagas;

namespace SagaWorkflows.Subscriptions;

// Rebuilt from Temporal's subscription workflow tutorial (temporalio/subscription-workflow-project-template-typescript):
// a free trial, then a charge every billing period up to a maximum number of periods. The customer can cancel at any
// time, the charge can change while it runs (signals), and anyone can ask how far along it is (queries). Every message
// carries the subscription id as its saga identity, so the same messages serve the document saga (Subscription) and
// the event-sourced one (EventSourcedSubscription).

public record StartSubscription(
    [property: SagaIdentity] Guid SubscriptionId,
    string CustomerId,
    TimeSpan TrialPeriod,
    TimeSpan BillingPeriod,
    int MaxBillingPeriods,
    decimal InitialCharge);

// Signals
public record CancelSubscription([property: SagaIdentity] Guid SubscriptionId);

// Temporal's signal: the new charge applies from the next billing period, and the timer keeps running
public record UpdateBillingCharge([property: SagaIdentity] Guid SubscriptionId, decimal Amount);

// A new plan starts a new billing period now, so the billing timeout already pending for the old one must never fire
public record ChangePlan([property: SagaIdentity] Guid SubscriptionId, decimal Charge, TimeSpan BillingPeriod);

// Temporal's sleep() and condition(..., timeout). Each carries its own delay, because it comes from the subscription
public record TrialEnded([property: SagaIdentity] Guid SubscriptionId, TimeSpan Delay) : TimeoutMessage(Delay);

// A later BillingPeriodEnded for the same subscription replaces this one: Wolverine keeps the latest timeout's id with
// the saga, drops a superseded timeout before Handle runs, and deletes its scheduled message
#region sample_replaces_earlier_timeouts
[ReplacesEarlierTimeouts]
public record BillingPeriodEnded([property: SagaIdentity] Guid SubscriptionId, int Period, TimeSpan Delay)
    : TimeoutMessage(Delay);
#endregion

// Activities
public record ChargeCustomer([property: SagaIdentity] Guid SubscriptionId, string CustomerId, int Period, decimal Amount);
public record SendEmail([property: SagaIdentity] Guid SubscriptionId, string CustomerId, EmailKind Kind);

public enum EmailKind
{
    Welcome,
    CancelledDuringTrial,
    SubscriptionFinished,
    SubscriptionOver
}
