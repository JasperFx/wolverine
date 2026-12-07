using Microsoft.Extensions.DependencyInjection;
using Wolverine.Actors;
using Wolverine.Runtime.Agents;

namespace Wolverine;

public sealed partial class WolverineOptions
{
    /// <summary>
    ///     GH-6255. The actor configuration, or null when actors are not turned on
    /// </summary>
    internal ActorOptions? Actors { get; private set; }

    /// <summary>
    ///     Turn on actors: <see cref="Actor" /> types kept in memory on exactly one node, placed on the slots of a
    ///     sharded topology that this call configures. Without this call an application gets no actor agents, routes
    ///     or tables, and any <see cref="Actor" /> type found by handler discovery fails startup.
    /// </summary>
    /// <example>
    /// <code>
    /// opts.UseActors(actors =>
    /// {
    ///     actors.UseShardedPostgresqlQueues("actors", 8);
    ///     actors.MaxConcurrentActorsPerSlot = 50;
    /// });
    /// </code>
    /// </example>
    public WolverineOptions UseActors(Action<ActorOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        if (Actors == null)
        {
            Actors = new ActorOptions(this);

            // The registry and reminder tables in the main message store
            Durability.EnableActors = true;

            Services.AddSingleton<IAgentFamily, ActorSlotAgentFamily>();
            Services.AddSingleton<IActorRegistry, ActorRegistry>();

            // GH-6259. An actor handler can take an ActorStep for a long-running step
            CodeGeneration.Sources.Add(new ActorStepVariableSource());

            // GH-6256. Runs IActorRegistry's stop and passivate controls inside the actor's own mailbox
            Discovery.IncludeType(typeof(ActorControlHandler));

            // Ahead of every other route source: a message for an actor goes to its slot and nowhere else
            InternalRouteSources.Insert(0, new ActorRouteSource());
        }

        configure(Actors);
        return this;
    }
}
