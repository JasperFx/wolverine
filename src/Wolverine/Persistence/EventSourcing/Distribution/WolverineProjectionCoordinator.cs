using JasperFx.Events;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Runtime.Agents;

namespace Wolverine.Persistence.EventSourcing.Distribution;

/// <summary>
///     GH-5141: the projection coordinator of an event store whose projections and subscriptions run as
///     Wolverine agents (<c>UseWolverineManagedEventSubscriptionDistribution</c>), written once against the
///     JasperFx <see cref="IProjectionCoordinator" /> for Marten, Polecat and Fisher alike. Each integration
///     derives a thin type from it that adds its own coordinator interface, so code resolving the store's own
///     spelling of <c>IProjectionCoordinator</c> keeps finding it.
/// </summary>
internal class WolverineProjectionCoordinator : IProjectionCoordinator
{
    private readonly EventStoreAgents _storeAgents;

    public WolverineProjectionCoordinator(EventSubscriptionAgentFamily agents, IEventStore store)
    {
        _storeAgents = agents.FindStore(store.Identity);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        return _storeAgents.StartAllAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return _storeAgents.StopAllAsync(cancellationToken);
    }

    public IProjectionDaemon DaemonForMainDatabase()
    {
        return _storeAgents.DaemonForMainDatabase();
    }

    public ValueTask<IProjectionDaemon> DaemonForMainDatabaseAsync()
    {
        return _storeAgents.DaemonForMainDatabaseAsync();
    }

    public ValueTask<IProjectionDaemon> DaemonForDatabase(string databaseIdentifier)
    {
        return _storeAgents.DaemonForDatabase(databaseIdentifier);
    }

    public ValueTask<IReadOnlyList<IProjectionDaemon>> AllDaemonsAsync()
    {
        return _storeAgents.AllDaemonsAsync();
    }

    // GH-6605: through the agents rather than around them. Stopping the daemons wholesale left every agent assigned
    // over a stopped shard, and the GH-3519 wedge recovery restarted them on its next pass, in the middle of the pause
    public Task PauseAsync()
    {
        return _storeAgents.PauseAsync(CancellationToken.None);
    }

    public Task ResumeAsync()
    {
        return _storeAgents.ResumeAsync(CancellationToken.None);
    }
}

/// <summary>
///     GH-5141: refuses a host that combines Wolverine-managed event subscription distribution with an event
///     store's own daemon hosting (Marten's <c>AddAsyncDaemon(Solo|HotCold)</c>, Polecat's
///     <c>AddAsyncDaemon(Solo|HotCold)</c>, Fisher's <c>AddAsyncDaemon(DaemonMode.Solo)</c>). One validator for
///     all three integrations; each supplies the check for its store and the wording of the remedy.
/// </summary>
/// <remarks>
///     <para>
///         That combination is never valid. The store's own daemon starts the shards while Wolverine's
///         distribution drives the same projections as agents. The two compete, and the symptom is not an error
///         but a HANG: a tracked catch-up that never completes (GH-3388). It cost a user a day to find, and
///         nothing in the code that stalls points back at the registration that caused it.
///     </para>
///     <para>
///         It is checked at host start rather than when the integration is configured because the store applies
///         <c>AddAsyncDaemon</c>'s mode through its own configuration callbacks, which run in registration order, so
///         a daemon choice made after <c>IntegrateWithWolverine</c> is not yet visible while the integration is
///         configuring. By start-up the store's options are final, whatever the call order.
///     </para>
/// </remarks>
internal class ManagedDistributionDaemonModeValidator : IHostedService
{
    private readonly IServiceProvider _services;
    private readonly Func<IServiceProvider, string?> _findCompetingDaemon;

    /// <param name="services">The application container</param>
    /// <param name="findCompetingDaemon">
    ///     Returns the message to refuse the host with when the store hosts its own daemon, or null when it does not
    /// </param>
    public ManagedDistributionDaemonModeValidator(IServiceProvider services,
        Func<IServiceProvider, string?> findCompetingDaemon)
    {
        _services = services;
        _findCompetingDaemon = findCompetingDaemon;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var message = _findCompetingDaemon(_services);
        if (message != null)
        {
            throw new InvalidOperationException(message);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    ///     The refusal for a store whose own daemon is set to <paramref name="mode" />.
    /// </summary>
    /// <param name="storeDescription">"Marten's async daemon", "Polecat's async daemon for the ancillary store IMyStore", ...</param>
    /// <param name="mode">The daemon mode the store was given</param>
    /// <param name="remedy">How to take the store's own daemon choice out, in the store's vocabulary</param>
    internal static string MessageFor(string storeDescription, DaemonMode mode, string remedy) =>
        $"{storeDescription} is set to {mode}, but this store also uses Wolverine-managed event subscription distribution (UseWolverineManagedEventSubscriptionDistribution = true). Wolverine replaces the store's own daemon coordination outright, so the two would run competing coordinators against the same daemon — the projections stall rather than fail, which is very hard to diagnose. {remedy} and let Wolverine's distribution run the daemon, or turn UseWolverineManagedEventSubscriptionDistribution off. {TestHostAlternative}";

    // GH-6605: what a test host that wanted the store's daemon in solo mode should do instead
    internal const string TestHostAlternative =
        "In a test host, use services.RunWolverineInSoloMode() instead of a store-side solo daemon: Wolverine's managed distribution then runs every projection on the one node, and the host starts faster.";

    /// <summary>
    ///     GH-6605. The refusal for a host where another projection coordinator shadows Wolverine's: the store's own
    ///     coordinator interface (<paramref name="storeCoordinatorType" />), or JasperFx's base interface for this
    ///     store, resolves to something other than <see cref="WolverineProjectionCoordinator" />. That happens without
    ///     the store's daemon mode changing (Marten's <c>MartenDaemonModeIsSolo()</c> registers its explicit
    ///     coordinator over Wolverine's factory registration), so the mode check above never sees it. Every caller
    ///     that pauses, resets or waits on the projections then drives a coordinator that is not running them, and
    ///     the agents run on regardless. Null when Wolverine's coordinator is the one that resolves.
    /// </summary>
    /// <param name="services">The application container</param>
    /// <param name="storeName">"Marten", "Polecat", ...</param>
    /// <param name="storeCoordinatorType">The store's own spelling of <c>IProjectionCoordinator</c> that Wolverine registers</param>
    /// <param name="likelyCause">What most likely registered the other coordinator, in the store's vocabulary</param>
    internal static string? ShadowedCoordinatorMessage(IServiceProvider services, string storeName,
        Type storeCoordinatorType, string likelyCause)
    {
        var resolved = services.GetService(storeCoordinatorType);

        // A coordinator of the store's own type registered under JasperFx's interface. A coordinator of another
        // store (a second store type in the same host) is not this store's to judge.
        var shadowing = resolved is null or WolverineProjectionCoordinator
            ? services.GetServices<IProjectionCoordinator>()
                .FirstOrDefault(x => storeCoordinatorType.IsInstanceOfType(x) && x is not WolverineProjectionCoordinator)
            : resolved;

        if (shadowing is null) return null;

        return
            $"{storeName}'s projection coordinator resolves to {shadowing.GetType().FullName}, not Wolverine's, but this store uses Wolverine-managed event subscription distribution (UseWolverineManagedEventSubscriptionDistribution = true). " +
            "Wolverine's agents run the async projections, and every caller that pauses, resets or waits on them (Bobcat's ResetAsync, Wolverine's PauseThenCatchUp* helpers, CritterWatch) would drive the other coordinator instead while the agents ran on, which ends in ProgressionProgressOutOfOrderException and projections that never catch up. " +
            $"The likely cause is {likelyCause}: remove it. {TestHostAlternative} Or turn UseWolverineManagedEventSubscriptionDistribution off.";
    }

    /// <summary>
    ///     Register a validator for one store.
    /// </summary>
    internal static void Register(IServiceCollection services, Func<IServiceProvider, string?> findCompetingDaemon)
    {
        services.AddSingleton<IHostedService>(s => new ManagedDistributionDaemonModeValidator(s, findCompetingDaemon));
    }
}
