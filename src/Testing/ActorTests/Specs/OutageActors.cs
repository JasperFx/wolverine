using System.Collections.Concurrent;
using System.Net.Sockets;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Core;
using Npgsql;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.Runtime.Handlers;

// A namespace of its own: ActorSpecHost takes every actor in ActorTests.Specs, and these actors need the error handling
// that only the hosts below have
namespace ActorTests.Specs.Outages;

public record RegisterPallet([property: SagaIdentity] Guid PalletId);

public record ScanPallet([property: SagaIdentity] Guid PalletId, string Location);

public record RegisterCrate([property: SagaIdentity] Guid CrateId);

public record ScanCrate([property: SagaIdentity] Guid CrateId, string Location);

public record StartRoute([property: SagaIdentity] Guid RouteId, int Stops);

public record VisitNextStop([property: SagaIdentity] Guid RouteId);

/// <summary>Handled by <see cref="TellCustomerHandler" />, which is no actor</summary>
public record TellCustomer(Guid PalletId);

/// <summary>
///     Stands in for a database nobody can reach: the next messages of one actor fail with the exception Npgsql throws
///     when the server refuses its connection. failures_of_an_unreachable_database_7092 takes a real database away
/// </summary>
public static class UnreachableDatabase
{
    private static readonly ConcurrentDictionary<Guid, (int Passes, int Failures)> _plans = new();
    private static readonly ConcurrentDictionary<Guid, ConcurrentQueue<int>> _attempts = new();

    /// <summary>The next <paramref name="times" /> attempts fail, once <paramref name="after" /> of them went through</summary>
    public static void FailsNext(Guid id, int times, int after = 0) => _plans[id] = (after, times);

    /// <summary>The attempt number of every message the actor was given, in order</summary>
    public static IReadOnlyList<int> AttemptsOf(Guid id) => _attempts.TryGetValue(id, out var seen) ? seen.ToArray() : [];

    public static void Reach(Guid id, Envelope envelope)
    {
        _attempts.GetOrAdd(id, _ => new ConcurrentQueue<int>()).Enqueue(envelope.Attempts);

        var fails = false;
        _plans.AddOrUpdate(id, (0, 0), (_, plan) =>
        {
            fails = plan is { Passes: 0, Failures: > 0 };
            return plan.Passes > 0 ? (plan.Passes - 1, plan.Failures) : (0, Math.Max(0, plan.Failures - 1));
        });

        if (fails)
        {
            throw new NpgsqlException("Failed to connect to 127.0.0.1:5433",
                new SocketException((int)SocketError.ConnectionRefused));
        }
    }
}

/// <summary>One pallet, which keeps every place it was scanned at in the order it handled the scans</summary>
// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("pallet")]
public class Pallet : Actor
{
    public Guid Id { get; set; }
    public List<string> Scans { get; set; } = [];

    public static Pallet Start(RegisterPallet command) => new() { Id = command.PalletId };

    public void Handle(ScanPallet scan, Envelope envelope)
    {
        UnreachableDatabase.Reach(Id, envelope);
        Scans.Add(scan.Location);
    }
}

#region sample_actor_retry_for_one_actor_type

[WolverineIgnore]
[Actor("crate")]
public class Crate : Actor
{
    // Called once for each message type this actor handles
    public static void Configure(HandlerChain chain)
    {
        chain.OnTransientPostgresFailure()
            .RetryWithCooldown(1.Seconds(), 2.Seconds(), 5.Seconds(), 10.Seconds(), 15.Seconds(), 30.Seconds());
    }

    public Guid Id { get; set; }
    public List<string> Scans { get; set; } = [];

    public static Crate Start(RegisterCrate command) => new() { Id = command.CrateId };

    public void Handle(ScanCrate scan, Envelope envelope)
    {
        UnreachableDatabase.Reach(Id, envelope);
        Scans.Add(scan.Location);
    }
}

#endregion

/// <summary>An actor that drives itself: each stop it visits sends it the message for the next one</summary>
[WolverineIgnore]
[Actor("delivery-route")]
public class DeliveryRoute : Actor
{
    public Guid Id { get; set; }
    public int Stops { get; set; }
    public int Visited { get; set; }

    public static (DeliveryRoute, VisitNextStop) Start(StartRoute command) =>
        (new DeliveryRoute { Id = command.RouteId, Stops = command.Stops }, new VisitNextStop(command.RouteId));

    public VisitNextStop? Handle(VisitNextStop step, Envelope envelope)
    {
        UnreachableDatabase.Reach(Id, envelope);
        Visited++;
        return Visited < Stops ? new VisitNextStop(Id) : null;
    }
}

[WolverineIgnore]
public static class TellCustomerHandler
{
    public static void Handle(TellCustomer message, Envelope envelope) =>
        UnreachableDatabase.Reach(message.PalletId, envelope);
}

#region sample_actor_retry_for_every_actor

// Every message of every actor in the application, and nothing else
public class RetryActorsOnTransientFailures : IHandlerPolicy
{
    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains.OfType<SagaChain>().Where(x => x.IsActor))
        {
            chain.OnTransientPostgresFailure()
                .RetryWithCooldown(1.Seconds(), 2.Seconds(), 5.Seconds(), 10.Seconds(), 15.Seconds(), 30.Seconds());
        }
    }
}

#endregion

/// <summary>
///     An application with no error handling of its own: what an actor gets unless you configure something. Only the
///     crate, which configures itself, has a rule
/// </summary>
public class OutageWithoutARuleSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_outage_no_rule";

    protected override void Configure(WolverineOptions opts)
    {
        opts.Discovery.IncludeType<Pallet>().IncludeType<Crate>().IncludeType<DeliveryRoute>();
        opts.AddSagaType<Pallet>();
        opts.AddSagaType<Crate>();
        opts.AddSagaType<DeliveryRoute>();
    }
}

/// <summary>The same application with a rule for every message it handles, its actors' included</summary>
public class OutageSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_outage";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors) =>
        actors.ForActor<Pallet>(x =>
        {
            x.MailboxLimit(2);
            x.IdleTimeout = 1.Minutes();
        });

    protected override void Configure(WolverineOptions opts)
    {
        opts.Discovery.IncludeType<Pallet>().IncludeType<DeliveryRoute>();
        opts.AddSagaType<Pallet>();
        opts.AddSagaType<DeliveryRoute>();

        #region sample_actor_retry_for_every_message

        // A dropped, refused or timed out connection to PostgreSQL. The message is tried again after one second, then
        // after two, and so on: a little over a minute in all before it goes to the error queue
        opts.Policies.OnTransientPostgresFailure()
            .RetryWithCooldown(1.Seconds(), 2.Seconds(), 5.Seconds(), 10.Seconds(), 15.Seconds(), 30.Seconds());

        #endregion
    }
}

/// <summary>The same application with the rule on its actors only</summary>
public class OutageActorPolicySpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_outage_policy";

    protected override void Configure(WolverineOptions opts)
    {
        opts.Discovery.IncludeType<Pallet>().IncludeType(typeof(TellCustomerHandler));
        opts.AddSagaType<Pallet>();

        #region sample_actor_retry_for_every_actor_registration

        opts.Policies.Add<RetryActorsOnTransientFailures>();

        #endregion
    }
}

/// <summary>The same application with a scheduled retry, which gives the actor's turn away</summary>
public class OutageScheduledRetrySpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_outage_scheduled";

    protected override void Configure(WolverineOptions opts)
    {
        opts.Discovery.IncludeType<Pallet>();
        opts.AddSagaType<Pallet>();

        opts.Policies.OnTransientPostgresFailure().ScheduleRetry(1.Seconds(), 2.Seconds());
    }
}
