using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs;

// The actors the reminder and pause specifications are written about, beside the Device in DeviceActors.cs. Like the
// Device, each keeps everything a specification asserts in its own state

public record StartSubscription([property: SagaIdentity] Guid SubscriptionId);

public record BillEvery([property: SagaIdentity] Guid SubscriptionId, int Minutes);

public record SendStatementsOn([property: SagaIdentity] Guid SubscriptionId, string Cron);

public record StartTrial([property: SagaIdentity] Guid SubscriptionId, int Minutes);

public record StopBilling([property: SagaIdentity] Guid SubscriptionId);

public record CardDeclined([property: SagaIdentity] Guid SubscriptionId);

public record CardReplaced([property: SagaIdentity] Guid SubscriptionId);

// A reminder's message is always for the actor whose reminder it is, so it needs no id of its own
public class BillSubscription;

public class SendStatement;

public class TrialEnded;

/// <summary>
///     One subscription. Every reminder it has, it scheduled itself: a bill at an interval, a statement on a cron
///     schedule, and the end of its trial once. Billing fails for as long as its card is declined
/// </summary>
// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("subscription")]
public class Subscription : Actor
{
    public Guid Id { get; set; }
    public int Bills { get; set; }
    public int Statements { get; set; }
    public bool OnTrial { get; set; }
    public bool CardIsDeclined { get; set; }

    public static Subscription Start(StartSubscription command) => new() { Id = command.SubscriptionId };

    // A reminder that repeats at an interval, first due one interval from now
    public void Handle(BillEvery command) =>
        ScheduleReminder("billing", new BillSubscription(), TimeSpan.FromMinutes(command.Minutes));

    // A reminder on a cron schedule
    public void Handle(SendStatementsOn command) => ScheduleReminder("statement", new SendStatement(), command.Cron);

    // A one-time reminder, timed from the application's clock
    public void Handle(StartTrial command, TimeProvider time)
    {
        OnTrial = true;
        ScheduleReminder("trial-ends", new TrialEnded(), time.GetUtcNow().AddMinutes(command.Minutes));
    }

    public void Handle(StopBilling command) => CancelReminder("billing");

    public void Handle(CardDeclined command) => CardIsDeclined = true;

    public void Handle(CardReplaced command) => CardIsDeclined = false;

    public void Handle(BillSubscription bill)
    {
        if (CardIsDeclined) throw new InvalidOperationException("The card was declined");
        Bills++;
    }

    public void Handle(SendStatement statement) => Statements++;

    public void Handle(TrialEnded ended) => OnTrial = false;
}

public record OpenLedger([property: SagaIdentity] Guid LedgerId);

/// <summary>A ledger whose messages must never be held: its type opts out of being paused</summary>
[WolverineIgnore]
[Actor("ledger", Pausable = false)]
public class Ledger : Actor
{
    public Guid Id { get; set; }

    public static Ledger Start(OpenLedger command) => new() { Id = command.LedgerId };
}
