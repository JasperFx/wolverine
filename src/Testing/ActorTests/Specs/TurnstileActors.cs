using System.Collections.Concurrent;
using JasperFx;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;

// A namespace of its own: ActorSpecHost takes every actor in ActorTests.Specs, and a turnstile needs the error policy
// that only TurnstileSpecHost has
namespace ActorTests.Specs.Conflicts;

public record InstallTurnstile([property: SagaIdentity] Guid TurnstileId);

public record PassTurnstile([property: SagaIdentity] Guid TurnstileId);

/// <summary>
///     Stands in for another writer that saves a turnstile first, so the turnstile's own save fails its version check
///     with the <see cref="ConcurrencyException" /> the storage throws
/// </summary>
public static class RivalWriter
{
    private static readonly ConcurrentDictionary<Guid, int> _winsLeft = new();

    public static void WinsNext(Guid turnstile, int times) => _winsLeft[turnstile] = times;

    public static void SaveOrLose(Guid turnstile)
    {
        var lost = false;
        _winsLeft.AddOrUpdate(turnstile, 0, (_, left) =>
        {
            lost = left > 0;
            return Math.Max(0, left - 1);
        });

        if (lost) throw new ConcurrencyException("another writer saved the turnstile first", null);
    }
}

/// <summary>One turnstile, which counts the people who pass it</summary>
// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("turnstile")]
public class Turnstile : Actor
{
    public Guid Id { get; set; }
    public int Passages { get; set; }

    public static Turnstile Start(InstallTurnstile command) => new() { Id = command.TurnstileId };

    public void Handle(PassTurnstile command)
    {
        RivalWriter.SaveOrLose(Id);
        Passages++;
    }
}

/// <summary>
///     The application of the version conflict specifications: the actors of <see cref="ActorSpecHost" />, a turnstile,
///     and the application's own rule to retry a <see cref="ConcurrencyException" /> five times
/// </summary>
public class TurnstileSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_conflicts";

    protected override void Configure(WolverineOptions opts)
    {
        opts.Discovery.IncludeType<Turnstile>();
        opts.AddSagaType<Turnstile>();

        opts.Policies.OnException<ConcurrencyException>().RetryTimes(5);
    }
}

/// <summary>
///     GH-7056. The actors of <see cref="ActorSpecHost" /> and a turnstile, with no rule of the application's own for a
///     <see cref="ConcurrencyException" />: what a cluster that turned the database queue fence off has, unless it adds one
/// </summary>
public class TurnstileWithoutARuleSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_conflicts_no_rule";

    protected override void Configure(WolverineOptions opts)
    {
        opts.Discovery.IncludeType<Turnstile>();
        opts.AddSagaType<Turnstile>();
    }
}
