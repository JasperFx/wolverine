using Bobcat;
using Bobcat.Engine;
using JasperFx.Core;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.Specs;

// The steps about an actor's life: how it starts and completes, the registry, completed actors that are kept,
// declared actors, idle passivation, and the mailbox
public abstract partial class ActorSpec
{
    private ActorControlResult? _controlAnswer;
    private Uri? _startedIdentity;
    private ControllableTimeProvider? _lifecycleClock;

    private Uri truckUri(string plate) => ActorIdentity.UriFor("truck", plate);

    // The actor's state as it is stored, through the lightweight saga tables every specification host uses
    private async Task<TActor?> storedActorAsync<TId, TActor>(TId id) where TActor : Saga
    {
        var storage = await SagaSupport<TId, TActor>.EnrollAndFetchSagaStorage(new MessageContext(theRuntime));
        await using (storage.ConfigureAwait(false))
        {
            return await storage.LoadAsync(id, CancellationToken.None);
        }
    }

    private protected ActorSlot mailboxSlotOf(Type actorType, Guid id)
    {
        var identity = UriOf(actorType, id).ToString();
        var actors = theRuntime.ActorRuntime()!;
        if (!actors.TryResolve(identity, out var type, out _, out var tenant))
        {
            throw new InvalidOperationException($"{identity} is not an actor of this application");
        }

        return actors.SlotFor(type, identity, tenant);
    }

    /// <summary>An id whose actor of this type lives in the same slot as <paramref name="id" />'s</summary>
    public Guid IdInTheSameSlotAs(Type actorType, Guid id)
    {
        var slot = mailboxSlotOf(actorType, id);
        while (true)
        {
            var candidate = Guid.NewGuid();
            if (mailboxSlotOf(actorType, candidate) == slot) return candidate;
        }
    }

    // The application's clock is the specification's, so moving it is how time passes for the actors
    private void letTimePass(TimeSpan duration)
    {
        _lifecycleClock ??= BobcatClock.Controllable();
        _lifecycleClock.Advance(duration);
    }

    // What every slot does each PassivationPollingTime, run now instead of waiting for it
    private async Task slotsLookForIdleActorsAsync()
    {
        var actors = theRuntime.ActorRuntime()!;
        var now = actors.Clock.GetUtcNow();
        foreach (var ownership in actors.AllSlots().Select(x => x.Ownership).OfType<ActorSlotOwnership>())
        {
            await ownership.PassivateIdleActorsAsync(now, CancellationToken.None);
        }
    }

    private async Task<ActorControlResult> stopAsync(Uri actor)
    {
        ActorControlResult? answer = null;

        // A stop that was accepted has run in the actor's mailbox before this is over
        await App.Host.TrackActivity().Timeout(Timeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            answer = await theRegistry.StopAsync(actor);
        }));

        return answer!;
    }

    /// <summary>
    ///     What a node does about the declared actors as it starts: each one whose registry row is absent is registered
    ///     and sent its starting message
    /// </summary>
    protected Task declareWellKnownActors() =>
        theRuntime.ActorRuntime()!.DeclareWellKnownActorsAsync(CancellationToken.None);

    private void declare(object startMessage)
    {
        var options = theRuntime.ActorRuntime()!.Options;
        if (!options.Declared.Contains(startMessage)) options.Declare(startMessage);
    }

    // ---- arrange ---------------------------------------------------------------------------

    [Given("{minutes} minute(s) later")]
    public void GivenMinutesLater(int minutes) => letTimePass(minutes.Minutes());

    [Given("the {actorType} {id} has sat idle for {minutes} minutes, and its slot has looked for idle actors")]
    public Task GivenIdleFor(Type actorType, Guid id, int minutes)
    {
        letTimePass(minutes.Minutes());
        return slotsLookForIdleActorsAsync();
    }

    [Given("an operator has paused the truck {plate} because {reason}")]
    public async Task GivenTruckPaused(string plate, string reason)
    {
        var result = await theRegistry.PauseAsync(truckUri(plate), reason);
        SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
    }

    [Given("an operator has dropped the truck {plate} from memory")]
    public async Task GivenTruckPassivated(string plate)
    {
        var result = await theRegistry.PassivateAsync(truckUri(plate));
        SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
        await SpecAssert.EventuallyAsync("status",
            async () => (await theRegistry.FindAsync(truckUri(plate)))?.Record.Status, (ActorStatus?)ActorStatus.Passivated);
    }

    [Given("customs is holding the parcel {id} for inspection, so its InspectParcel message is still running")]
    public async Task GivenHeldByCustoms(Guid id)
    {
        Customs.Hold(id);
        await App.Host.MessageBus().SendAsync(new InspectParcel(id));
        await Customs.Arrival(id).WaitAsync(Timeout);
    }

    [Given("the parcels {one} and {other} live in the same slot")]
    public void GivenInTheSameSlot(Guid one, Guid other) =>
        SpecAssert.Check("slot", mailboxSlotOf(typeof(Parcel), other).Index, mailboxSlotOf(typeof(Parcel), one).Index);

    [Given("something outside the parcel {id}'s mailbox, an InvokeAsync(), has recorded a scan at {location}")]
    public Task GivenScannedOutsideTheMailbox(Guid id, string location) =>
        App.Host.MessageBus().InvokeAsync(new ScanParcel(id, location));

    [Given("the application declares a well-known parcel {id}, bound for {destination}, by the ShipParcel message that starts it")]
    public void GivenDeclaredParcel(Guid id, string destination) => declare(new ShipParcel(id, destination));

    [Given("the application declares a well-known truck {plate}, by the RegisterTruck message that starts it")]
    public void GivenDeclaredTruck(string plate) => declare(new RegisterTruck(plate));

    [Given("a node of the application has started, and declared its well-known actors")]
    public Task GivenANodeHasStarted() =>
        App.Host.TrackActivity().Timeout(Timeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => declareWellKnownActors()));

    // ---- act -------------------------------------------------------------------------------

    [When("IActorRegistry.StartAsync() is called with a ShipParcel for the parcel {id}, bound for {destination}")]
    public async Task WhenRegistryStartsParcel(Guid id, string destination)
    {
        await App.Host.TrackActivity().Timeout(Timeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            _startedIdentity = await theRegistry.StartAsync(new ShipParcel(id, destination));
        }));
    }

    [When("an operator stops the {actorType} {id}")]
    public async Task WhenStopped(Type actorType, Guid id) => _controlAnswer = await stopAsync(UriOf(actorType, id));

    [When("an operator stops the truck {plate}")]
    public async Task WhenTruckStopped(string plate) => _controlAnswer = await stopAsync(truckUri(plate));

    [When("an operator stops {actor}")]
    public async Task WhenStoppedByIdentity(string actor) => _controlAnswer = await stopAsync(new Uri(actor));

    [When("the {actorType} {id} sits idle for {minutes} minutes, and its slot looks for idle actors")]
    public Task WhenIdleFor(Type actorType, Guid id, int minutes)
    {
        letTimePass(minutes.Minutes());
        return slotsLookForIdleActorsAsync();
    }

    [When("{days} days pass, and each slot purges its expired rows")]
    public Task WhenDaysPass(int days)
    {
        letTimePass(days.Days());
        return slotsPurgeAsync();
    }

    private async Task slotsPurgeAsync()
    {
        var actors = theRuntime.ActorRuntime()!;
        var now = actors.Clock.GetUtcNow();
        foreach (var ownership in actors.AllSlots().Select(x => x.Ownership).OfType<ActorSlotOwnership>())
        {
            await ownership.PurgeCompletedAsync(now, CancellationToken.None);
        }
    }

    // ---- assert: the controls --------------------------------------------------------------

    [Then("the registry answers {outcome}")]
    public void ThenAnswered(ActorControlOutcome outcome)
    {
        SpecAssert.Fact(_controlAnswer != null, "a control was asked of the registry");
        if (_controlAnswer != null) SpecAssert.Check("outcome", _controlAnswer.Outcome, outcome);
    }

    [Then("the registry hands back the identity actor://{alias}/{id}")]
    public void ThenStartedIdentityIs(string alias, Guid id) =>
        SpecAssert.Check("identity", _startedIdentity?.ToString() ?? "(none)", $"actor://{alias}/{id}");

    // ---- assert: stored state --------------------------------------------------------------

    [Then("the parcel {id} is stored, bound for {destination}")]
    public async Task ThenParcelBoundFor(Guid id, string destination)
    {
        var parcel = await storedActorAsync<Guid, Parcel>(id);
        SpecAssert.Fact(parcel != null, "the parcel is stored");
        if (parcel != null) SpecAssert.Check("destination", parcel.Destination, destination);
    }

    [Then("the parcel {id} has handled the scans at {locations}, in that order")]
    public async Task ThenParcelScans(Guid id, params string[] locations)
    {
        var parcel = await storedActorAsync<Guid, Parcel>(id);
        SpecAssert.Fact(parcel != null, "the parcel is stored");
        if (parcel != null) SpecAssert.Check("scans", parcel.Scans.Join(", "), locations.Join(", "));
    }

    [Then("the parcel {id} has been rerouted {times} time(s), to {destination}")]
    public async Task ThenParcelRerouted(Guid id, int times, string destination)
    {
        var parcel = await storedActorAsync<Guid, Parcel>(id);
        SpecAssert.Fact(parcel != null, "the parcel is stored");
        if (parcel == null) return;

        SpecAssert.Check("times rerouted", parcel.Reroutes.Count, times);
        SpecAssert.Check("destination", parcel.Destination, destination);
    }

    [Then("the parcel {id} has not been inspected yet")]
    public async Task ThenParcelNotInspected(Guid id)
    {
        var parcel = await storedActorAsync<Guid, Parcel>(id);
        SpecAssert.Fact(parcel != null, "the parcel is stored");
        if (parcel != null) SpecAssert.Check("inspected", parcel.Inspected, false);
    }

    [Then("the trail of the parcel {id} shows the scans at {locations}, in that order")]
    public async Task ThenTrailShows(Guid id, params string[] locations)
    {
        var trail = await storedActorAsync<Guid, ParcelTrail>(id);
        SpecAssert.Fact(trail != null, "the parcel has a trail");
        if (trail != null) SpecAssert.Check("scans", trail.Scans.Join(", "), locations.Join(", "));
    }

    [Then("the trail of the parcel {id} shows a scan of an unknown parcel at {location}")]
    public async Task ThenTrailShowsUnknownParcel(Guid id, string location)
    {
        var trail = await storedActorAsync<Guid, ParcelTrail>(id);
        SpecAssert.Fact(trail != null, "the parcel has a trail");
        if (trail != null) SpecAssert.Check("scans of an unknown parcel", trail.ScansOfAnUnknownParcel.Join(", "), location);
    }

    [Then("the visitor {id} has made {visits} visit(s)")]
    public async Task ThenVisits(Guid id, int visits)
    {
        var visitor = await storedActorAsync<Guid, Visitor>(id);
        SpecAssert.Fact(visitor != null, "the visitor is stored");
        if (visitor != null) SpecAssert.Check("visits", visitor.Visits, visits);
    }

    [Then("no state is stored for the device {id}")]
    public async Task ThenNoDeviceState(Guid id)
    {
        var device = await storedActorAsync<Guid, Device>(id);
        SpecAssert.Fact(device == null, "the device's state was deleted");
    }

    [Then("no state is stored for the truck {plate}")]
    public async Task ThenNoTruckState(string plate)
    {
        var truck = await storedActorAsync<string, Truck>(plate);
        SpecAssert.Fact(truck == null, "the truck's state was deleted");
    }

    // ---- assert: the registry --------------------------------------------------------------

    [Then("the {actorType} {id} is registered as a declared actor")]
    public async Task ThenDeclared(Type actorType, Guid id)
    {
        var snapshot = await theRegistry.FindAsync(UriOf(actorType, id));
        SpecAssert.Fact(snapshot != null, "the actor has a row in the registry");
        if (snapshot != null) SpecAssert.Check("declared", snapshot.Record.Declared, true);
    }

    [Then("the truck {plate} is registered as {status}")]
    public async Task ThenTruckRegisteredAs(string plate, ActorStatus status)
    {
        var snapshot = await theRegistry.FindAsync(truckUri(plate));
        SpecAssert.Fact(snapshot != null, "the truck has a row in the registry");
        if (snapshot != null) SpecAssert.Check("status", snapshot.Record.Status, status);
    }

    [Then("the truck {plate} is not in the registry")]
    public async Task ThenTruckNotRegistered(string plate)
    {
        var snapshot = await theRegistry.FindAsync(truckUri(plate));
        SpecAssert.Fact(snapshot == null, "the truck has no row in the registry");
    }

    [Then("the registry shows the last activity of the {actorType} {id} at {time}")]
    public async Task ThenLastActivityAt(Type actorType, Guid id, string time)
    {
        var snapshot = await theRegistry.FindAsync(UriOf(actorType, id));
        SpecAssert.Fact(snapshot != null, "the actor has a row in the registry");
        if (snapshot != null) SpecAssert.Check("last activity", snapshot.Record.LastActivity, Elapsed.At(time));
    }

    private async Task checkPageAsync(ActorQuery query, string[] ids)
    {
        var page = await theRegistry.QueryAsync(query);
        SpecAssert.Check("ids", page.Actors.Select(x => x.Id).Join(", "), ids.Join(", "));
    }

    [Then("a query for the {alias} actors lists {ids}, in the order of their identities")]
    public Task ThenQueryByAlias(string alias, params string[] ids) => checkPageAsync(new ActorQuery { Alias = alias }, ids);

    [Then("a query for the {status} {alias} actors lists {ids}")]
    public Task ThenQueryByStatus(ActorStatus status, string alias, params string[] ids) =>
        checkPageAsync(new ActorQuery { Alias = alias, Status = status }, ids);

    [Then("a query for the {alias} actors whose id starts with {idPrefix} lists {ids}")]
    public Task ThenQueryByIdPrefix(string alias, string idPrefix, params string[] ids) =>
        checkPageAsync(new ActorQuery { Alias = alias, IdPrefix = idPrefix }, ids);

    [Then("a query for the {alias} actors whose id starts with {idPrefix} lists nothing")]
    public async Task ThenQueryByIdPrefixIsEmpty(string alias, string idPrefix)
    {
        var page = await theRegistry.QueryAsync(new ActorQuery { Alias = alias, IdPrefix = idPrefix });
        SpecAssert.Check("actors found", page.TotalCount, 0L);
    }

    [Then("a query for the {alias} actors, least recently active first, lists {ids}")]
    public Task ThenQueryLeastRecentlyActiveFirst(string alias, params string[] ids) =>
        checkPageAsync(new ActorQuery { Alias = alias, OrderBy = ActorQueryOrder.LastActivityAscending }, ids);

    [Then("a query for the {alias} actors, most recently active first, lists {ids}")]
    public Task ThenQueryMostRecentlyActiveFirst(string alias, params string[] ids) =>
        checkPageAsync(new ActorQuery { Alias = alias, OrderBy = ActorQueryOrder.LastActivityDescending }, ids);

    [Then("page {pageNumber} of the {alias} actors, {pageSize} to a page, lists {ids} out of {total} in all")]
    public async Task ThenPage(int pageNumber, string alias, int pageSize, int total, params string[] ids)
    {
        var page = await theRegistry.QueryAsync(new ActorQuery { Alias = alias, PageNumber = pageNumber, PageSize = pageSize });
        SpecAssert.Check("ids", page.Actors.Select(x => x.Id).Join(", "), ids.Join(", "));
        SpecAssert.Check("total", page.TotalCount, (long)total);
    }

    [Then("the registry counts {count} {status} {alias} actor(s)")]
    public async Task ThenCount(int count, ActorStatus status, string alias)
    {
        var counts = await theRegistry.CountAsync();
        var found = counts.Where(x => x.Alias == alias && x.Status == status).Sum(x => x.Count);
        SpecAssert.Check("count", found, (long)count);
    }

    [Then("the registry counts no other status of {alias} actors than {statuses}")]
    public async Task ThenCountsOnly(string alias, params ActorStatus[] statuses)
    {
        var counts = await theRegistry.CountAsync();
        var found = counts.Where(x => x.Alias == alias).Select(x => x.Status).Order().Select(x => x.ToString()).Join(", ");
        SpecAssert.Check("statuses counted", found, statuses.Order().Select(x => x.ToString()).Join(", "));
    }
}
