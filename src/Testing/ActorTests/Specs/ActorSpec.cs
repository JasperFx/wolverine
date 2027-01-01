using ActorTests.Backends;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.Specs;

/// <summary>
///     The application every actor specification runs against: one node, actors in PostgreSQL with their slots on
///     PostgreSQL queues. The backend tests beside this folder prove the same behaviour on every backend; these
///     specifications say what the behaviour is.
/// </summary>
public class ActorSpecHost : IAsyncLifetime
{
    private static readonly PostgresqlActors PostgresqlBackend = new();

    /// <summary>
    ///     Where this application keeps its messages, registry and actor state, and puts its slots: PostgreSQL, unless a
    ///     host says otherwise (GH-6953: MySqlSpecHost)
    /// </summary>
    protected virtual IActorBackend Backend => PostgresqlBackend;

    /// <summary>The database schema of this application. A host with its own configuration takes its own schema</summary>
    protected virtual string Schema => "actor_specs";

    /// <summary>How many slots the actors are placed on. Two, unless a host says otherwise (GH-6944: one, so its actors share a slot)</summary>
    protected virtual int Slots => 2;

    /// <summary>Settings for the actors beyond the slots every specification host has</summary>
    protected virtual void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
    }

    /// <summary>Anything else a specification host needs</summary>
    protected virtual void Configure(WolverineOptions opts)
    {
    }

    /// <summary>Anything to do before the application starts (GH-6938: AzureServiceBusSlotsSpecHost empties its emulator)</summary>
    protected virtual Task BeforeStartAsync() => Task.CompletedTask;

    public IHost Host { get; private set; } = null!;

    /// <summary>The document actors of the specifications: every concrete <see cref="Actor" /> in this namespace</summary>
    public static Type[] SpecActorTypes { get; } = typeof(ActorSpecHost).Assembly.GetTypes()
        .Where(x => x.Namespace == typeof(ActorSpecHost).Namespace && !x.IsAbstract && typeof(Actor).IsAssignableFrom(x))
        .ToArray();

    public async ValueTask InitializeAsync()
    {
        await BeforeStartAsync();

        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery();

                // The specifications move the application's clock themselves
                opts.Services.ShareClock();

                // GH-7069. What the application logs while a specification runs is written out when it fails
                opts.Services.CaptureLogs();

                Backend.PersistMessages(opts, Schema);

                // Every document actor in this folder (namespace ActorTests.Specs) is part of the application
                foreach (var actorType in SpecActorTypes)
                {
                    opts.Discovery.IncludeType(actorType);
                    opts.AddSagaType(actorType);
                }

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t =>
                    {
                        Backend.UseSlots(opts, t, Schema, "specs", Slots);
                        SlotWarmUps.Include(opts, t);
                    });

                    // Only a specification's own "time passes" step delivers a reminder
                    actors.ReminderPollingTime = 1.Hours();

                    ConfigureActors(opts, actors);
                });

                Configure(opts);
            }).StartAsync();

        await Host.ResetResourceState();
        await slotsHaveCaughtUpAsync();
    }

    // GH-7020. Until a slot on a database queue has caught up, a message for its actors goes through the queue, and a
    // tracked session counts it as finished as soon as it is sent. A specification would go on before its actor handled
    // the message, and the message would be handled while the next one runs. A slot that found something to recover as it
    // started may need another poll of its queue (5 seconds) to catch up
    private async Task slotsHaveCaughtUpAsync()
    {
        // GH-7122. A broker slot catches up by a round trip, which takes a message
        await SlotWarmUps.CatchUpAsync(Host, 30.Seconds());

        var slots = Host.GetRuntime().ActorRuntime()!.AllSlots().Select(x => x.External).ToArray();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (slots.Any(x => x.GlobalPartitionCatchUp is { IsCaughtUp: false }))
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started) > 30.Seconds())
                throw new TimeoutException("The actor slots of the specification host did not catch up with their queues");

            await Task.Delay(20);
        }
    }

    public async ValueTask DisposeAsync()
    {
        BobcatClock.Reset();
        await Host.StopAsync();
        Host.Dispose();
    }
}

/// <summary>
///     The vocabulary of the actor specifications: Wolverine's own steps (<c>WhenReceived</c>, <c>ThenSaga</c>,
///     <c>WhenTimePasses</c>) plus the steps that are only about actors, written in the words the documentation uses.
/// </summary>
public abstract partial class ActorSpec(ActorSpecHost app) : ActorVocabulary(app.Host)
{
    protected readonly ActorSpecHost App = app;

    // ---- arrange ---------------------------------------------------------------------------

    [Given("an operator has paused the {actorType} {id} because {reason}")]
    public Task GivenPaused(Type actorType, Guid id, string reason) => pauseAsync(actorType, id, reason);

    [Given("an operator has dropped the {actorType} {id} from memory")]
    public Task GivenPassivated(Type actorType, Guid id) => WhenPassivated(actorType, id);

    // ---- act -------------------------------------------------------------------------------

    [When("an operator pauses the {actorType} {id} because {reason}")]
    public Task WhenPaused(Type actorType, Guid id, string reason) => pauseAsync(actorType, id, reason);

    private async Task pauseAsync(Type actorType, Guid id, string reason)
    {
        var result = await theRegistry.PauseAsync(UriOf(actorType, id), reason);
        SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
    }

    [When("an operator resumes the {actorType} {id}")]
    public async Task WhenResumed(Type actorType, Guid id)
    {
        // The messages the actor was holding are handled before this step is over
        await App.Host.TrackActivity().Timeout(Timeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var result = await theRegistry.ResumeAsync(UriOf(actorType, id));
            SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
        }));
    }

    [When("an operator drops the {actorType} {id} from memory")]
    public async Task WhenPassivated(Type actorType, Guid id)
    {
        var result = await theRegistry.PassivateAsync(UriOf(actorType, id));
        SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
        await SpecAssert.EventuallyAsync("held in memory", () => isInMemory(actorType, id), false);

        // The status is saved after the copy in memory is dropped, and the step is over when both are done
        await SpecAssert.EventuallyAsync("status", () => statusOfAsync(UriOf(actorType, id)), nameof(ActorStatus.Passivated));
    }

    [When("{message} is sent, and nobody waits for it to be handled")]
    public async Task WhenSentWithoutWaiting(object message) => await App.Host.MessageBus().SendAsync(message);

    // ---- assert ----------------------------------------------------------------------------

    [Then("the {actorType} {id} has no {name} reminder")]
    public async Task ThenNoReminder(Type actorType, Guid id, string name)
    {
        var reminders = await theRegistry.RemindersAsync(UriOf(actorType, id));
        SpecAssert.Fact(reminders.All(x => x.Name != name), $"the actor has no reminder named '{name}'");
    }
}
