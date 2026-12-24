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
    private static readonly PostgresqlActors Backend = new();

    /// <summary>The database schema of this application. A host with its own configuration takes its own schema</summary>
    protected virtual string Schema => "actor_specs";

    /// <summary>Settings for the actors beyond the two slots every specification host has</summary>
    protected virtual void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
    }

    /// <summary>Anything else a specification host needs</summary>
    protected virtual void Configure(WolverineOptions opts)
    {
    }

    public IHost Host { get; private set; } = null!;

    /// <summary>The document actors of the specifications: every concrete <see cref="Actor" /> in this namespace</summary>
    public static Type[] SpecActorTypes { get; } = typeof(ActorSpecHost).Assembly.GetTypes()
        .Where(x => x.Namespace == typeof(ActorSpecHost).Namespace && !x.IsAbstract && typeof(Actor).IsAssignableFrom(x))
        .ToArray();

    public async ValueTask InitializeAsync()
    {
        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery();

                // The specifications move the application's clock themselves
                opts.Services.ShareClock();

                Backend.PersistMessages(opts, Schema);

                // Every document actor in this folder (namespace ActorTests.Specs) is part of the application
                foreach (var actorType in SpecActorTypes)
                {
                    opts.Discovery.IncludeType(actorType);
                    opts.AddSagaType(actorType);
                }

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "specs", 2));

                    // Only a specification's own "time passes" step delivers a reminder
                    actors.ReminderPollingTime = 1.Hours();

                    ConfigureActors(opts, actors);
                });

                Configure(opts);
            }).StartAsync();

        await Host.ResetResourceState();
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
public abstract partial class ActorSpec(ActorSpecHost app) : WolverineSpec(app.Host)
{
    protected readonly ActorSpecHost App = app;

    protected WolverineRuntime theRuntime => App.Host.GetRuntime();

    protected IActorRegistry theRegistry => App.Host.Services.GetRequiredService<IActorRegistry>();

    /// <summary>The identity of an actor: <c>actor://{name}/{id}</c></summary>
    public Uri UriOf(Type actorType, Guid id)
    {
        var type = theRuntime.ActorRuntime()!.TypeFor(actorType)
                   ?? throw new InvalidOperationException($"{actorType.Name} is not an actor type of this application");
        return ActorIdentity.UriFor(type.Alias, id);
    }

    protected bool isInMemory(Type actorType, Guid id)
    {
        var identity = UriOf(actorType, id).ToString();
        var actors = theRuntime.ActorRuntime()!;
        if (!actors.TryResolve(identity, out var type, out _, out var tenant)) return false;

        return actors.SlotFor(type, identity, tenant).TryFind(identity, out var activation) && activation.IsLoaded;
    }

    // ---- arrange ---------------------------------------------------------------------------

    [Given("the application's clock reads {time}")]
    public void GivenTheClockReads(string time) => BobcatClock.Controllable().SetUtcNow(Elapsed.At(time));

    [Given("an operator has paused the {actorType} {id} because {reason}")]
    public Task GivenPaused(Type actorType, Guid id, string reason) => pauseAsync(actorType, id, reason);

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
    }

    [When("{message} is sent, and nobody waits for it to be handled")]
    public async Task WhenSentWithoutWaiting(object message) => await App.Host.MessageBus().SendAsync(message);

    // ---- assert ----------------------------------------------------------------------------

    [Then("the {actorType} {id} is registered as {status}")]
    public async Task ThenRegisteredAs(Type actorType, Guid id, ActorStatus status)
    {
        var snapshot = await theRegistry.FindAsync(UriOf(actorType, id));
        SpecAssert.Fact(snapshot != null, "the actor has a row in the registry");
        if (snapshot != null) SpecAssert.Check("status", snapshot.Record.Status, status);
    }

    [Then("the {actorType} {id} is not in the registry")]
    public async Task ThenNotRegistered(Type actorType, Guid id)
    {
        var snapshot = await theRegistry.FindAsync(UriOf(actorType, id));
        SpecAssert.Fact(snapshot == null, "the actor has no row in the registry");
    }

    [Then("the {actorType} {id} is held in memory")]
    public void ThenInMemory(Type actorType, Guid id) =>
        SpecAssert.Check("held in memory", isInMemory(actorType, id), true);

    [Then("the {actorType} {id} is not held in memory")]
    public void ThenNotInMemory(Type actorType, Guid id) =>
        SpecAssert.Check("held in memory", isInMemory(actorType, id), false);

    [Then("the {actorType} {id} has a {name} reminder due in {due}")]
    public async Task ThenReminderDueIn(Type actorType, Guid id, string name, string due)
    {
        var reminder = (await theRegistry.RemindersAsync(UriOf(actorType, id))).FirstOrDefault(x => x.Name == name);
        SpecAssert.Fact(reminder != null, $"the actor has a reminder named '{name}'");
        if (reminder != null) SpecAssert.Check("due", reminder.NextDue, Clock.GetUtcNow().Add(Elapsed.Parse(due)));
    }

    [Then("the {actorType} {id} has no {name} reminder")]
    public async Task ThenNoReminder(Type actorType, Guid id, string name)
    {
        var reminders = await theRegistry.RemindersAsync(UriOf(actorType, id));
        SpecAssert.Fact(reminders.All(x => x.Name != name), $"the actor has no reminder named '{name}'");
    }

    [Then("the {actorType} {id} has no reminders")]
    public async Task ThenNoReminders(Type actorType, Guid id)
    {
        var reminders = await theRegistry.RemindersAsync(UriOf(actorType, id));
        SpecAssert.Check("reminders", reminders.Count, 0);
    }
}
