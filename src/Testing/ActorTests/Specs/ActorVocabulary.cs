using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.Specs;

/// <summary>
///     The steps every actor specification shares, whichever way the application keeps its actors: an actor's
///     identity, its row in the registry, whether it is held in memory, its reminders and the application's clock.
///     <see cref="ActorSpec" /> and <see cref="MartenActorSpec" /> add the steps of their own applications
/// </summary>
public abstract class ActorVocabulary(IHost host) : WolverineSpec(host)
{
    private readonly IHost _host = host;

    protected WolverineRuntime theRuntime => _host.GetRuntime();

    protected IActorRegistry theRegistry => _host.Services.GetRequiredService<IActorRegistry>();

    /// <summary>The identity of an actor: <c>actor://{name}/{id}</c>, or <c>actor://{name}/{tenant}/{id}</c></summary>
    public Uri UriOf(Type actorType, Guid id, string? tenant = null)
    {
        var type = theRuntime.ActorRuntime()!.TypeFor(actorType)
                   ?? throw new InvalidOperationException($"{actorType.Name} is not an actor type of this application");
        return ActorIdentity.UriFor(type.Alias, id, tenant);
    }

    protected bool isInMemory(Type actorType, Guid id, string? tenant = null)
    {
        var identity = UriOf(actorType, id, tenant).ToString();
        var actors = theRuntime.ActorRuntime()!;
        if (!actors.TryResolve(identity, out var type, out _, out var resolvedTenant)) return false;

        return actors.SlotFor(type, identity, resolvedTenant).TryFind(identity, out var activation) && activation.IsLoaded;
    }

    protected const string NotInTheRegistry = "not in the registry";

    protected async Task<string> statusOfAsync(Uri actor)
    {
        var snapshot = await theRegistry.FindAsync(actor);
        return snapshot == null ? NotInTheRegistry : snapshot.Record.Status.ToString();
    }

    /// <summary>
    ///     Judges an actor's row in the registry. The row is written with the actor's state, so it is read once;
    ///     an application whose registry settles after the act waits for it instead
    /// </summary>
    protected virtual async Task checkStatusAsync(Uri actor, string expected) =>
        SpecAssert.Check("status", await statusOfAsync(actor), expected);

    // ---- arrange ---------------------------------------------------------------------------

    [Given("the application's clock reads {time}")]
    public void GivenTheClockReads(string time) => BobcatClock.Controllable().SetUtcNow(Elapsed.At(time));

    // ---- assert ----------------------------------------------------------------------------

    [Then("the {actorType} {id} has the identity actor://{alias}/{id}")]
    public async Task ThenIdentityIs(Type actorType, string alias, Guid id)
    {
        var expected = $"actor://{alias}/{id}";
        SpecAssert.Check("identity", UriOf(actorType, id).ToString(), expected);
        SpecAssert.Fact(await theRegistry.FindAsync(new Uri(expected)) != null, $"the registry has an actor under {expected}");
    }

    [Then("the {actorType} {id} is registered as {status}")]
    public Task ThenRegisteredAs(Type actorType, Guid id, ActorStatus status) =>
        checkStatusAsync(UriOf(actorType, id), status.ToString());

    [Then("the {actorType} {id} is not in the registry")]
    public Task ThenNotRegistered(Type actorType, Guid id) => checkStatusAsync(UriOf(actorType, id), NotInTheRegistry);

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

    [Then("the {actorType} {id} has no reminders")]
    public async Task ThenNoReminders(Type actorType, Guid id)
    {
        var reminders = await theRegistry.RemindersAsync(UriOf(actorType, id));
        SpecAssert.Check("reminders", reminders.Count, 0);
    }
}
