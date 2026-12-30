# Specifications with Bobcat

[Bobcat](https://bobcat.jasperfx.net) is a spec-driven integration testing framework for .NET: your specifications are
ordinary xUnit, TUnit, NUnit or MSTest tests that Bobcat records and renders as readable Given/When/Then
specifications. Bobcat itself takes no dependency on JasperFx or Wolverine. Everything that knows about the Critter
Stack ships from this repository instead, as **WolverineFx.Bobcat** and **WolverineFx.Bobcat.Http**, and this page is
the reference for all of it:

* the Given/When/Then vocabulary for a Wolverine application: arrange events, act through Wolverine's tracked
  session, and assert what the act appended, what it cascaded, and what the aggregates and read models became
* the store-only vocabulary for an application on Marten, Polecat or Fisher with no message bus
* the store helpers underneath both, [`SpecIdentityAudit`](#spec-identity-audit), handler warm-up, transport draining, [container checks](#container-checks) and [captures of what the stores held when a soak failed](#soak-captures)

Every call is a step, and every step renders. For writing specifications in general (step helpers, `SpecAssert`,
tables, binding a test to an Event Model slice) and for running them, see the
[Bobcat documentation](https://bobcat.jasperfx.net).

```bash
dotnet add package WolverineFx.Bobcat
dotnet add package WolverineFx.Bobcat.Http   # only for Wolverine.HTTP acts
```

## Packages and layers {#packages-and-layers}

The vocabulary is built in layers, each deriving from the one above it:

| | Package | Adds |
|---|---|---|
| `CritterStackScenario` / `CritterStackSpec` (namespace `Bobcat.CritterStack`) | `WolverineFx.Bobcat` | everything a store can answer: arranging events and read models, store-only acts, event, aggregate, document and read model assertions, refusals, clocks. No message bus. See [Without Wolverine: the store-only vocabulary](#store-only) |
| `WolverineScenario` / `WolverineSpec` (namespace `Wolverine.Bobcat`) | `WolverineFx.Bobcat` | acts through Wolverine's tracked session, message assertions, scheduled messages, Dynamic Consistency Boundary steps, and `ThenEventuallyCaused` |
| `WolverineHttpScenario` / `WolverineHttpSpec` (namespace `Wolverine.Bobcat.Http`) | `WolverineFx.Bobcat.Http` | HTTP acts through Alba: `WhenPosted`, `WhenPut`, `WhenPatched`, `WhenDeleted`, the body-less acts and the reads, with the route resolved from the request type, a template or a route name |

`CritterStackScenario` lived in the `Bobcat` package before Bobcat 1.0.0-rc.2. It moved here, under the same
namespace, when Bobcat dropped its JasperFx dependency, so a `using Bobcat.CritterStack;` doesn't change; reference
`WolverineFx.Bobcat` beside `Bobcat`.

The `*Scenario` class holds the steps. The `*Spec` class is an abstract base for a test class that exposes every
step of its scenario as its own member, so a test reads `await WhenReceived(...)` rather than
`await Scenario.WhenReceived(...)`. Every member is public, so your own helpers in another class can drive a spec
too, and `Scenario` is there when you need the object itself.

## A first specification {#a-first-specification}

```csharp
using Bobcat;
using Wolverine.Bobcat;

[BobcatFeature("Appointments")]
public class confirming_an_appointment(AppFixture app) : WolverineSpec(app.Host)
{
    [Fact]
    public async Task a_scheduled_appointment_is_confirmed()
    {
        var id = Guid.NewGuid();
        await GivenEvents<Appointment>(id, new AppointmentScheduled(id));

        await WhenReceived(new ConfirmAppointment(id));

        ThenEvents(typeof(AppointmentConfirmed));
        ThenMessageSent<SendConfirmationEmail>();
    }
}
```

`AppFixture` is your own: an xUnit assembly, collection or class fixture that boots the application's `IHost` once
(below). `[BobcatFeature]` is what makes the test a specification; on TUnit, NUnit and MSTest put `[BobcatScenario]`
beside it (see [Writing Specifications](https://bobcat.jasperfx.net/marker-steps#what-you-have-to-add)).

**A wrong is gathered, not thrown.** Inside a recording scenario a failed `Then…` reports on its own step and the
test carries on, so a specification shows every disagreement, and the adapter fails the test once at the end.
Outside one (the same test with no adapter) the wrong is thrown, `SpecificationFailedException` from a Wolverine
scenario and `SpecAssertionException` from a `CritterStackScenario`, so a plain test cannot pass by accident.

### Hosting the application once {#hosting-the-application-once}

Bobcat doesn't own your test lifecycle; your test runner does. Boot the application in a fixture exactly as you would
for any integration test. This one is from the
[BankAccountES sample](https://github.com/JasperFx/wolverine/tree/main/src/Samples/Bobcat/BankAccountES):

```cs
public class BankAccountHost : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Host = await AlbaHost.For<Program>();

        // Not load-bearing for correctness: every spec mints its own ids, so no run can collide
        // with the last one. It is here so the event store does not grow without bound across runs.
        // ResetEventStoresAsync empties every store the host registers -- documents AND streams --
        // through JasperFx.Events.IEventStore, so it reads the same on Marten and Fisher.
        await Host.ResetEventStoresAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Host is not null) await Host.DisposeAsync();
    }
}
```

The sample registers it once for the run, with `[assembly: AssemblyFixture(typeof(BankAccountHost))]`. Any `IHost`
works; Alba is only there because the sample also drives HTTP endpoints. A `CritterStackSpec` can be built from an
`IServiceProvider` instead, for a test that has a container and no host.

::: tip Resetting between specifications
Mint new ids in every specification and most suites never need a reset between tests. When one does, call
`ResetAsync()` on the spec (it clears every event store and forgets the last act; on a `WolverineSpec` it also clears
Wolverine's persisted envelopes, so a message one specification scheduled cannot fire in a later one, resumes every
sending agent a simulated send failure paused, see [Send attempts and the outbox](#send-attempts-and-the-outbox), and
<Badge type="tip" text="7.4.1" /> makes the host's actors forget the actors and reminders they hold in memory, so an
actor's reminder from one specification cannot fire in the next), or
`host.ResetEventStoresAsync()` from your own fixture. Both pause the async daemons while the stores are emptied and resume them afterwards, so a
host running async projections needs no store-specific reset. A broker is a different matter: see
[Cold hosts and brokers](#cold-hosts-and-brokers).
:::

## Values a step takes {#values-a-step-takes}

Most steps take events, commands or documents as `object`, and accept any of these:

| | |
|---|---|
| a whole object | compared **structurally**: property by property, nested properties and collections included, never through `Equals` |
| `Expect.Value(x).Ignoring(e => e.OccurredAt)` | a whole object with members nobody controls shown but not judged |
| `Specify<T>().With(x => x.Prop, value)` | a **partial object**: judged and shown on only the members it names. Handed to a Given or a When, it is *built*, with every unspecified member filled by `UnspecifiedValues` |
| `Specify<T>(table)` | a partial object written as a table: `Property \| Value` rows, or the members as headers over one row |
| `Specify<T>(x => x.Age.ShouldBe(4), …)` | a partial object to check against, written as assertions on its members. **Needs C# 14**, see below |
| `typeof(T)` | the type alone, whatever its values (`ThenEvents(params Type[])`) |
| `Tagged(value, tags…)` / `Specify<T>().Tagged(tags…)` | an event expected (or arranged) with exactly these Dynamic Consistency Boundary tags |

`Specify`, `Tagged` and `Expect.Value` are static, so a `*Spec` class reaches them unqualified. Prefer a
deterministic clock to `Ignoring(...)` for a timestamp.

Every form, with what each one judges and how it renders, is in
[Expected Objects](https://bobcat.jasperfx.net/expected-objects).

::: warning A member check needs C# 14
`Specify<T>(x => x.Age.ShouldBe(4))` is an expression tree (that is how Bobcat reads the member path and the expected
value out of it), and before C# 14 an expression tree cannot leave out an optional argument, which every Shouldly
assertion has (`customMessage`). The error is **CS0854**, "An expression tree may not contain a call or invocation
that uses optional arguments".

On C# 12 or 13 (a pinned `LangVersion`; Wolverine's own tests pin C# 12) either write every optional
argument out positionally, `x => x.Age.ShouldBe(4, null)`, or use the `.With(…)` chain or a table instead.
[The full table is in Expected Objects](https://bobcat.jasperfx.net/expected-objects#member-checks-and-the-c-version-they-need).
:::

## Arrange {#arrange}

| Step | |
|---|---|
| `GivenEvents<TAggregate>(id, params events)` | the stream the scenario acts against already holds exactly these events. `id` is a `Guid`, a `string` key, or a strong-typed id around either |
| `GivenEvents(Type? aggregate, id, params events)` | the same with the type as a value. A null aggregate arranges a stream with no aggregate type |
| `GivenEvents(id, params events)` | a stream with no aggregate type, for an event model that names none |
| `GivenNoEventsFor<TAggregate>(id)` | the stream has no events yet. Appends nothing, says so, and names the stream the act's events are read from |
| `GivenEventsOn<TAggregate>(id, params events)` | events on a *different* stream from the one the act runs against: a second aggregate for a rule that spans two, or history a read model fans in from |
| `GivenContext<TContext>(id, params events)` | a stream the act only *looks up* (the Client an `OpenAccount` loads), not the one it decides against. The same append and step as `GivenEvents`; on the Event Model it is the slice's `ReadsFrom`, never an aggregate. Also `GivenContext(Type, id, params events)` |
| `GivenReadModel<T>(document)` | a read model (or any document) already exists, stored directly; it reads `there is a TodoList with Title: "Duplicate"`, leaving out an `Id` the store has yet to assign. It bypasses the projection, so a spec about how the view is built should arrange the events instead. On the Event Model it is the slice's read model only on a View slice; before a command it is a lookup, the slice's `ReadsFrom`. `T` is inferred from a typed document or a `Specify<T>()`: `GivenReadModel(new Flight { … })`. Give it explicitly only for a document held as `object` |
| `GivenReceived(message, configureTracking?, options?)` (`WolverineSpec`) | arrange by handling a message: it is sent through Wolverine and the scenario waits for everything it caused, exactly as for `WhenReceived`, but the step is a **Given** and it is *not* the act. `LastAct` is left alone, and whatever its handlers appended is arranged history: the streams they wrote are the specification's own |
| `GivenTheDateIs(date)` / `GivenTheTimeIs(now)` | freeze the ambient clock (`BobcatClock.Current`, also `Clock`) |
| `WhenTheClockAdvancesBy(duration)` / `WhenTimePasses(duration)` / `WhenTheClockAdvancesTo(instant)` | move it forward. Each renders as its own step |

`GivenReceived` fails the step and stops the scenario when a handler throws, since an arrangement that failed leaves
nothing for the act to be judged against, and when the message is only scheduled for later ("it was only scheduled
for later, so its handler never ran and it arranged nothing. Send it without a delay."). It carries a Document role
on the Event Model, never a Command role or a trigger, so the arranging message never becomes the slice's act.

## Act {#act}

The **last** act a test runs is what every `Then…` judges. Nothing an act throws is rethrown: the exception is
captured on `LastAct`, so a refusal can be asserted afterwards.

| Step | |
|---|---|
| `WhenReceived(message, configureTracking?, options?)` | `message` arrives at the application through Wolverine, and the scenario waits for everything it caused to settle: cascades, forwarded events, local queues. `options` is Wolverine's `DeliveryOptions`, so `new DeliveryOptions { TenantId = "red" }` sends it for a tenant |
| `WhenPublished(message, configureTracking?, options?)` | published to every subscriber, and the scenario waits for what it caused |
| `WhenScheduledMessagesAreExecuted(timeout?)` | the messages the last act scheduled for later are executed now, and this is the new act. See [Scheduled messages](#scheduled-messages) |
| `WhenTimePasses(duration, timeout?)` | `duration` passes on the spec's clock, and the scheduled messages that come due within it are executed in due order, as the new act. See [Letting time pass](#letting-time-pass) |
| `WhenReceivedRaw(listener, payload, headers?, configureTracking?)` <Badge type="tip" text="7.2" /> | a raw payload, such as JSON from a system that is not Wolverine, is received at the listening endpoint `listener` and goes through the endpoint's own envelope mapper and serializer to its handler. See [Raw messages](#raw-messages) |
| `WhenTracked(description, act, configureTracking?)` | any act that reaches the application from outside (an HTTP call, a client SDK, a hosted service poke) run inside the tracked session. What the act reaches sends or schedules is what the act caused. It cannot tell the act's events from its cascades' and never records a refusal: see [HTTP without WolverineFx.Bobcat.Http](#http-without-wolverinefx-bobcat-http) |
| `WhenTracked(description, bus => …, configureTracking?)` | an act of your own, handed the tracked session's `IMessageBus`. What it sends, publishes or schedules through `bus` is the act's **own** message, exactly as `WhenReceived`'s message is: never counted as sent, and when only scheduled, caught by the [only-scheduled guard](#the-only-scheduled-guard) |
| `WhenActing(description, services => …)` | any act at all, handed a fresh service scope. In a `WolverineScenario` it runs inside the tracked session too, so it waits for what it caused and carries the messages it sent. A message its own code sends through an `IMessageBus` or `IMessageContext` it resolves from `services` is its own message, as for the `bus` overload above |
| `WhenActingOn<T>(id, description?, act, params events)` | one paragraph of three sentences: capture the stream's version, run the act, and check the stream gained exactly `events` past that version |
| `WhenPosted(command, configure?)` (`WolverineHttpSpec`) | POST `command` to the one Wolverine.HTTP endpoint that accepts its type, filling route parameters from its properties. Several candidates are refused rather than guessed |
| `WhenPosted(command, route, configure?)` / `WhenPosted<TResponse>(…)` | POST to a route template; the generic form hands back the response body |
| `WhenPostedToRoute(command, routeName, configure?)` | POST to the endpoint with that ASP.NET Core route name (`[WolverinePost("/api/orders", RouteName = "PlaceOrder")]`) |
| `WhenPut` / `WhenPatched` / `WhenDeleted` (and `…ToRoute`) | the same three forms for PUT, PATCH and DELETE. A DELETE sends the command as its JSON body |
| `WhenPostedTo(route, params routeValues)` / `WhenPutTo` / `WhenPatchedTo` / `WhenDeletedAt` | an HTTP write with **no body**, for an endpoint that takes everything from its route: `WhenPostedTo("/api/proposals/{id}/accept", id)`. The template's values come after it, in order |
| `WhenPostedTo(route, configure, params routeValues)` (and the same for the other three) | the same, with an Alba `Action<Scenario>` applying headers or authentication on top: `WhenDeletedAt("/api/appointments/{id}", x => x.WithRequestHeader("x-tenant", "red"), id)` |
| `WhenReading<T>(route, params routeValues)` / `WhenReadingRoute<T>(routeName, …)` | GET a route template, its values after it in order, and hand back the 2xx body as a `T`, or null for a 4xx. A 5xx fails the read's own When step (see [What a failure names](#what-a-failure-names)). When the host runs async projections, the read first waits for the async daemons to catch up (7.2, [below](#reading-an-async-view)). A spec whose last act is a read describes a **Query** slice |

`configureTracking` adjusts the `TrackedSessionConfiguration` for one act. Over HTTP, any 2xx is success, a 4xx is a
*refusal* (an answer, captured for `ThenRefusedWith` and `ThenResponseIs`) and a 5xx is the act failing. The
`Action<Scenario>` overloads apply Alba overrides (headers, authentication) on top. Every HTTP act's request and
response land in the *HTTP exchanges* report a failing spec writes out.

### Reading an async view <Badge type="tip" text="7.2" /> {#reading-an-async-view}

`WhenReading` and `WhenReadingRoute` wait for the async daemons before they send the GET, the same wait
[`ThenReadModel`](#assert-aggregates-documents-and-read-models) makes before it loads. A GET of a view kept `Async`
(the scaffold's advice for a view only a screen reads) therefore sees the events the specification arranged, rather
than racing the daemon and reading an empty list:

```csharp
[Fact]
public async Task the_room_list_shows_every_room()
{
    await GivenEvents<RoomInventory>(room, new RoomAdded(room, "101"));

    // Waits for the RoomInventory projection's daemon, then reads
    var rooms = await WhenReading<RoomInventory[]>("/api/rooms");

    rooms.ShouldNotBeNull().ShouldHaveSingleItem();
}
```

The wait renders as its own line, `Given the async daemons have caught up`, before the read. It covers the stores
[`AfterAsyncDaemonsCatchUpAsync()`](#assert-aggregates-documents-and-read-models) covers, for the tenant on a
[tenant view](#one-tenant-of-a-multi-tenanted-store), and times out the same way, with a
`ProjectionCatchUpTimeoutException` naming the projections that were behind. A host whose stores configure no async
projection does not wait and shows no such line. Before 7.2 the read did not wait, so a specification had to call
`await AfterAsyncDaemonsCatchUpAsync();` before each read of an async view. That call still works and is now redundant.

A body-less act's step reads as the route template, which says which endpoint; the filled URL is in the HTTP
exchanges report. Write the template as a constant, so the generator can read it: the act reaches the Event Model as
an HTTP command slice on that route, with no command type, since it sends none. Before these acts existed,
`WhenPosted(new { }, route)` worked but read as an anonymous type.

`WhenActing` in a `WolverineScenario` reads the act's events from what the tracked session heard committed. When it
heard no commit at all (the act appended through a session Wolverine didn't open), it falls back to the store's
high-water read, store by store, as [the store-only act](#the-store-only-act) does.

### Scheduled messages {#scheduled-messages}

An act sends its message exactly as given, as Wolverine sends it. A `TimeoutMessage`, a `DelayedFor` or
`ScheduledAt` wrapper, or `DeliveryOptions` with a delay is only **scheduled**, and its handler does not run within
the act. That is consistent with Wolverine's own tracked sessions, where running scheduled messages is the explicit
`ITrackedSession.PlayScheduledMessagesAsync()`. Bobcat's explicit step is `WhenScheduledMessagesAreExecuted`:

```csharp
await WhenReceived(new ShipmentDispatched(id));          // the saga schedules DeliverySlaExpired
ThenMessageScheduled<DeliverySlaExpired>(5.Days());

await WhenScheduledMessagesAreExecuted();                // the new act: the timeout handler runs now
ThenMessageSent<EscalateLateShipment>();
```

`WhenScheduledMessagesAreExecuted(TimeSpan? timeout = null, bool playInline = false)` executes every message the last
act scheduled, and becomes the new act. A local message goes through its queue as if its time had come, with the
endpoint's retries, dead-lettering and a saga's compensation, and any other message is sent to its destination. Pass
`playInline: true` to run a local message inline instead, where its first failure fails the act. The new act: `LastAct` is what the replay did, so the
Then steps after it judge the scheduled messages' handlers (a saga's timeout, a `DelayedFor` reminder, a
`TimeoutMessage` sent with `WhenReceived`). `timeout` is how long it waits for everything the replay caused to settle,
`Timeout` by default. The replay keeps the scheduled messages' correlation id, so `ThenEventuallyCaused` still finds
what they caused. With no act before it, or an act that scheduled nothing, the step fails and stops the scenario,
saying what the last act did instead. It stamps no role on the Event Model, since which messages are scheduled is
only known at run time, but it is the specification's act: see
[What a specification's body states](#what-a-specifications-body-states).

#### Letting time pass <Badge type="tip" text="7.0" /> {#letting-time-pass}

`WhenScheduledMessagesAreExecuted` runs everything at once, so a saga that schedules an hour's deadline at the start
and a poll every five minutes would have the deadline fire together with the first poll. `WhenTimePasses` moves the
spec's clock forward instead, and executes only what comes due on the way:

```csharp
GivenTheTimeIs(new DateTimeOffset(2026, 3, 2, 9, 0, 0, TimeSpan.Zero));
await WhenReceived(new WatchReport(id));                 // schedules PollReport (5 min) and ReportDeadline (1 hour)

await WhenTimePasses(5.Minutes());                       // the new act: the first poll runs, and schedules the next
ThenHandled<PollReport>();
ThenNotHandled<ReportDeadline>();

await WhenTimePasses(55.Minutes());                      // the polls due on the way, then the deadline at the hour
ThenHandled<ReportDeadline>();
await ThenNoSaga<ReportWatch>(id);
```

`WhenTimePasses(TimeSpan duration, TimeSpan? timeout = null, bool playInline = false)` executes, in due order, every scheduled message that
comes due within `duration`: what earlier acts scheduled and what is scheduled while the time passes, such as the
saga's next poll. Everything due later stays scheduled for the next `WhenTimePasses`, and time passing with nothing
due is not a failure. It is Wolverine's `ITrackedSession.PlayScheduledMessagesAsync(advanceBy:)` underneath, see
[Letting time pass](/guide/testing#letting-time-pass).

A message that fails is handled the way the endpoint handles any failure, so a spec can show a saga compensating
when time passes and its poll fails:

```csharp
await WhenReceived(new StartExportPolling(id));

TheExportServiceIsDown();
await WhenTimePasses(5.Minutes());                       // the poll fails three times, then the saga compensates

ThenMessageSent(new ExportPollingGaveUp(id, "The export service is down"));
await ThenNoSaga<ExportPolling>(id);
```

A played message goes through its local queue's pipeline, with its retries, dead-lettering and compensation, but it
runs in the spec's own async flow, so the queue's ordering and parallelism settings don't apply to it. Pass
`playInline: true` to keep the old inline behaviour.

The clock that moves is the ambient `BobcatClock`, the one `GivenTheTimeIs` freezes. An application that reads it
through `services.ShareClock()` sees each message's due time while handling it. An actor's reminders that come due
are played in due order with the scheduled messages, on a host that calls `services.ShareClock()` as well as on one
that registers the controllable clock itself <Badge type="tip" text="7.4.1" />, so `ThenHandled<T>()` after the step
sees the reminder handled. In `CritterStackSpec` the same
step only moves the clock, since there is no bus. With no act before it, the step fails and stops the scenario.

#### The only-scheduled guard {#the-only-scheduled-guard}

When the act's **own** message was only scheduled, no handler ran, so a step about what a handler did has nothing to
judge, and the steps that would otherwise pass on nothing fail instead:

```
The act's EscalationDue was only scheduled for later, so no handler ran and nothing this step checks could have
happened. To run it, add `await WhenScheduledMessagesAreExecuted();` after the act.
```

That covers the positive message steps (`ThenMessageSent`, `ThenHandled`, …), the negative ones (`ThenNoMessageSent`,
`ThenNoMessageScheduled<T>` for any other type, `ThenNotHandled`), `ThenMessagesSent`, and the store steps that judge
an absence: `ThenNoEvents`, `ThenNotEmitted`, `ThenNoEventsOn` (by stream, from a version, or by tag query),
`ThenNoReadModel` and `ThenCommandRefused`. `ThenTheActSucceeded` still passes, because
scheduling the message did succeed.

The act's own message is the one `WhenReceived` or `WhenPublished` dispatched, or what `WhenTracked`'s `bus` or
`WhenActing`'s resolved bus sent. **A timeout scheduled by a handler or an HTTP endpoint is not the act's own
message**, so the guard says nothing about it: after `WhenPosted(...)` to an endpoint that schedules a timeout,
`ThenMessageScheduled<T>()` sees the timeout, and running its handler still takes an explicit
`WhenScheduledMessagesAreExecuted()`.

### HTTP without WolverineFx.Bobcat.Http {#http-without-wolverinefx-bobcat-http}

`WolverineFx.Bobcat.Http` depends on Alba 9 (9.0.0 or later, see Bobcat's
[Compatibility](https://bobcat.jasperfx.net/compatibility) page), so a suite on Alba 8.x often acts over HTTP with
`WhenTracked("…", () => host.Scenario(…))` instead. That works, but two verdicts differ from `WhenPosted` and the other
HTTP acts:

- **Cascades count as the act's own events.** A message-based act knows the envelope it dispatched, so `ThenEvents`
  judges only what that message's handler appended. `WhenTracked` dispatches nothing the scenario can see, so every
  event committed during the tracked session is the act's. When the endpoint's handler cascades a message whose
  handler appends too, `ThenEvents(typeof(AssignmentAccepted))` fails with `Expected AssignmentAccepted but the act
  appended AssignmentAccepted, AppointmentProposed`. Judge with `ThenEmitted(...)`, which ignores what else was
  appended, or list the cascaded events in `ThenEvents` as well.
- **A 4xx is not a refusal.** Only the `WolverineFx.Bobcat.Http` acts read the response status, so after `WhenTracked`
  a 400 ProblemDetails leaves `LastAct` successful and `ThenRefusedWith("…")` fails with
  `Expected the act to be refused with "…", but it succeeded.` Assert the status and the body inside the Alba
  scenario (`x.StatusCodeShouldBe(400)`, `x.ContentShouldContain("…")`): a failure there is thrown by Alba and
  captured as the act's error, not as a refusal.

`WhenTracked` also stamps nothing on the Event Model (see [The Event Model, from the vocabulary](#the-event-model-from-the-vocabulary)).
Until `WolverineFx.Bobcat.Http` ships against a GA Alba, the `WolverineFx.Bobcat.Http` acts are the ones that
attribute and refuse.

## Assert: events {#assert-events}

| Step | |
|---|---|
| `ThenEvents(params events)` | the act appended exactly these events, in order |
| `ThenEvents(params Type[] events)` | exactly these event types, in order |
| `ThenEventsInAnyOrder(params events)` / `(params Type[])` | exactly these, in any order |
| `ThenEmitted(params events)` / `ThenEmitted<T>()` | these among whatever else it appended; nothing else is judged, or shown |
| `ThenNotEmitted<T>()` / `ThenNotEmitted(params events)` | none of these. A partial object forbids only the events that agree on the members it names |
| `ThenNoEvents()` | the act appended nothing: the refusal half of a guard |
| `ThenNothingCaused()` | the act **and its cascades** appended nothing (`LastAct.AllNewEvents` is empty): the "then: nothing" of an automation, whose events would come from the command its trigger caused. `write-specs` writes it for an automation example with an empty "then" |
| `ThenCaused(params events)` / `ThenCaused<T>()` | these among everything appended while the act ran, **its cascades included** (`LastAct.AllNewEvents`): an event a cascaded handler on a durable local queue appended. Needs no correlation ids, unlike `ThenEventuallyCaused`; for a store-only act it reads the same events as `ThenEmitted`. Stamps no Event Model role, since a cascaded event belongs to its own handler's slice |
| `ThenNeverCaused<T>(within)` <Badge type="tip" text="7.5" /> | the counterpart of `ThenCaused<T>()`: for `within` after the act, no `T` happens. It fails on the first one, naming when it came and the envelope or event: a `T` the act's handling already sent, published or handled, or appended, and then, over the window, a `T` sent, published or handled (a message scheduled for later counts only once it comes due), or appended by a handler's Marten, Polecat or Fisher session. On a store-only `CritterStackScenario` it watches what the stores gain. The window is required and real time, and it starts when the step does: what happens between the act and the step is seen only when the act's own tracked session recorded it, so put the step straight after the `When`. The step waits the window out, and it counts in the step's duration like any other wait. Reads "for 3 seconds: no OrderShipped is published" |
| `ThenEventsOn<TAggregate>(id, params events)` / `ThenNoEventsOn<TAggregate>(id)` | exactly these on that stream, for a command that decides against several. Only what the act added counts |
| `ThenStreamIsStarted<TAggregate>(id)` | the act started that stream |
| `ThenStreamIsStartedWithEvents<TAggregate>(params events)` | one paragraph: a stream was started, with an id the handler assigned, and these events are on it |

**"The act's events" in a `WolverineScenario` are its own**: what the sessions handling the act's message (or its
HTTP request) committed. A cascade's events are in `LastAct.AllNewEvents`, not `LastAct.NewEvents`. A store-only act
can't tell the two apart, so there they are the same list.

**A store-only act attributes what it reads back by stream.** An event counts when it is on a stream the
specification arranged (any Given), addressed (`WhenActingOn`), or that one of its acts wrote to or started. Anything
appended meanwhile to another stream that already existed is `LastAct.ForeignEvents`: never judged by the
whole-store steps above, and named by them when they fail ("cross-talk suspected: N event(s) on streams this
specification never arranged or started were appended during the act"). A step that names a stream
(`ThenEventsOn<T>(id, …)`) or a tag query still sees what was appended there. A stream the host seeds outside the
vocabulary is foreign until the spec arranges or addresses it.

### A named stream from a named version {#a-named-stream-from-a-named-version}

For an act whose events nothing can attribute (a domain service, a background job run by hand, an application with
no message bus), the spec names **which stream, and past which version**:

```csharp
await GivenEvents<Wallet>(id, new WalletOpened(id, "Ann"), new WalletCredited(id, 10));
var before = await TheStreamVersion(id);                       // 2

await WhenActing("the wallet is credited by hand",
    services => services.GetRequiredService<WalletService>().Credit(id, 25));

await ThenEventsOn<Wallet>(id, before, new WalletCredited(id, 25));
await ThenNoEventsOn<Wallet>(id, before + 1);
```

| Step | |
|---|---|
| `TheStreamVersion(id)` | the version the stream stands at now; 0 with no events. Not a step |
| `ThenEventsOn<T>(id, afterVersion, params events)` | the stream gained exactly these, in order, past that version, whoever appended them |
| `ThenNoEventsOn<T>(id, afterVersion)` | it gained nothing |

A version past the stream's end is refused as a broken spec rather than passing vacuously. `WhenActingOn<T>` does all
three in one call and reads as one paragraph:

```
Given the Wallet stream Wallet is at version 2
When the wallet is credited by hand
Then WalletCredited is emitted on it
```

## Assert: aggregates, documents and read models {#assert-aggregates-documents-and-read-models}

Every step that reads a projection first waits for the async daemons to catch up, up to `ProjectionTimeout` (20
seconds by default). An async projection read straight after the act would read a stale document.

A read model that only inline (or live) projections build is current as soon as its events are saved, so
`ThenReadModel` reads it without waiting <Badge type="tip" text="7.4.1" />, however many async projections the store runs
for other views. Before 7.4.1 the read waited on every async projection in the store, so on a host that runs no async
daemon, such as one in `MediatorOnly` mode, reading an inline view beside an unrelated async one timed out.

**A wait that times out is an error, not a failed spec.** A daemon that is behind, stopped or not running says
nothing about the document, so the step errors with a `ProjectionCatchUpTimeoutException` (a `TimeoutException`). Its
message names the wait, the projection shards that were behind (`'WalletSummary:All' at 7 of 12`, when the store can
say), the timeout, and the type and id being read. The store's own exception is the `InnerException`. A store with
no events at all has nothing to be stale, so the wait returns at once there. `AfterAsyncDaemonsCatchUpAsync()` times
out the same way, with no read named (`ReadType` is null), and your own waits outside the vocabulary get the same
diagnosis from `EventStores.DiagnoseCatchUpTimeoutAsync` ([below the vocabulary](#below-the-vocabulary)).

- **`at N of M`: M is the highest event sequence number, not a count of events.** N is how far the shard has got.
  Deleting event data (Marten's `DeleteAllEventDataAsync`, say) does not reset the sequence, so 67 events published
  after a wipe can read as `at 0 of 461`. Compare N with M, not M with the events you appended.
- **"The store could not say which projection was behind (…)"** means reading the shards' progress itself failed,
  and the parentheses carry that exception's type and message (also on `BehindFailure`). A `42P01` "relation … does
  not exist" there usually means another process dropped or rebuilt the schema mid-run (a test sharing the database,
  a parallel lane), not that a projection is slow.

| Step | |
|---|---|
| `ThenAggregate<T>(id, expected?)` | the aggregate as the store serves it through `FetchLatest<T>`: a projected snapshot where there is one, else built from the stream. Throws when there is no such stream |
| `ThenReadModel<T>(id, expected?)` | the read model with this identity, loaded with `LoadAsync` once projections have caught up. Throws when there is none |
| `ThenDocument<T>(id, expected?)` | the same load, for a plain document or a projection stored as one |
| `ThenNoReadModel<T>(id)` / `ThenNoReadModel<T>()` | no such read model: with that id, or at all |
| `ThenSingleReadModel<T>(expected?)` | the `T` of the stream this scenario is about: the one the act started, else the one the givens arranged. Single-stream projections only. With no stream, the one `T` in the store, as below. `T` is inferred from a `Specify<T>()`: `ThenSingleReadModel(Specify<CartItems>().With(x => x.Count, 2))` (7.2) |
| `ThenSingleDocument<T>(expected?)` | the `T` document stored under that stream's id. With no stream (a document app, where the act's document gets its id from the endpoint or a cascaded handler), **the one `T` in the store**: none or several is a failure naming the count. `T` is inferred from a `Specify<T>()`, as for `ThenSingleReadModel` |
| `ThenDocuments<T>(params expected)` | **every** `T` document in the store is exactly these, in any order, judged as a set (MISSING and EXTRA rows named); none given means there are none. For several documents under ids the act chose. On a shared store, give them a value only this spec uses |
| `TheDocuments<T>()` | every `T` document in the store, once projections have caught up. A query, not a step |
| `ThenProjectionsAreCaughtUp(Type readModel)` | the projections that build it have caught up |
| `AfterAsyncDaemonsCatchUpAsync(tenantId?)` | wait for every async daemon, on every database or one tenant's: the database the store's `FindDatabaseForTenantAsync` finds for it, else every database. Not a step |
| `ForTenant(tenantId)` | a view whose Givens append, and whose Thens read, as one tenant of a multi-tenanted store, on the database that tenant lives in ([details](#one-tenant-of-a-multi-tenanted-store)). Send the act for the tenant yourself, with `DeliveryOptions { TenantId = … }` |
| `Verify(subject, table)` | selected properties of anything, as a one-row table: `"\| Name \| Address.City \|\n\| Ann \| Austin \|"` |
| `ThenMatches(subject, expected)` | anything, structurally, by the same rules as `ThenEvents` |

`expected` is a partial object, a whole object or an `Expect.Value`, and each of these hands the loaded object back
for further checks.

## Assert: refusals {#assert-refusals}

| Step | |
|---|---|
| `ThenValidationFails(reason)` | the act failed with `reason` |
| `ThenRefusedWith(reason)` | the same check, worded for any refusal |
| `ThenRefusedWith(reason, params mentioning)` | and the refusal names each of these values |
| `ThenRefusedWith<TException>(expected?)` | the act threw a `TException`, matching a partial object when one is given. Hands it back |
| `ThenTheActSucceeded()` | the act ran, threw nothing and was not refused. Write it when no other Then step would notice a failed act: a spec whose only claims are about what is *absent* |
| `ThenCommandRefused()` | a *clean* refusal: the act ran, nothing threw, and it appended nothing. A handler that stops without throwing, or an HTTP 4xx |
| `ThenRefusedWithProblem(expected?)` (`WolverineHttpSpec`) | the last HTTP act answered with a ProblemDetails body matching `Specify<ProblemDetails>()…`. On a 5xx it fails naming the server's exception ([details](#what-a-failure-names)) |
| `ThenResponseIs(status)` (`WolverineHttpSpec`) | the last HTTP act answered `status` |
| `ThenNotFound()` (`WolverineHttpSpec`) | the last HTTP act answered 404: a read of something that does not exist |

A reason is found in an HTTP refusal's body, or in the exception the act raised **and every inner exception** (each
of an `AggregateException`'s too), so a refusal wrapped by the act's plumbing is still found. The match is a
substring, **case-sensitive** (`StringComparison.Ordinal`). An empty reason is refused, since every refusal contains
one.

**A refusal an error policy handled is still a refusal.** With `OnException<T>().Discard()`, or a dead letter while
`DeadLettersFailTheAct` is off, the act itself succeeds, but the tracked session recorded the exception the message
failed with. The refusal steps look there too, so `ThenRefusedWith("…")` finds the reason, and a failure says the
message failed with that exception and was discarded or dead-lettered by an error policy.

**A timed-out act is not a refusal.** When the act throws a `TimeoutException` (most often the tracked session timing
out: `This TrackedSession timed out before all activity completed.`), its When step reads `error` with an
`ActTimedOutException`, `The act timed out: …`, instead of a green When over red Then steps saying "The act failed".
Two common causes: a `Timeout` shorter than the act (the default is 5 s), and the first request to a Wolverine.HTTP
endpoint compiling its chain under dynamic code generation, which can take seconds under load. Raise `Timeout` in
your base spec class, or pre-generate the code.

## Assert: messages {#assert-messages}

| Step | |
|---|---|
| `ThenMessageSent<T>(destination?)` | the act sent or published a `T`, to `destination` when given, matched as a prefix of the URI (`"rabbitmq://queue/billing"`, `"local://"`) |
| `ThenMessageSent(expected)` | a message structurally equal to `expected`, or matching an `Expect.Value` or a partial object |
| `ThenMessageSentLocally<T>()` / `ThenMessageSentExternally<T>()` | to a local queue / to anything but one |
| `ThenMessagesSent<T>(count = 1)` | at least `count` of them |
| `ThenNoMessageSent<T>()` | none was sent |
| `ThenMessageScheduled<T>(delay?)` | scheduled for later, due no sooner than `delay` after the act |
| `ThenMessageScheduled(expected)` | a scheduled message matching `expected`: whole, an `Expect.Value`, or a partial object judged on the members it names |
| `ThenMessagesScheduled(params messages)` | the act scheduled **exactly** these messages, in any order, and nothing else: whole objects, `Expect.Value`s, partial objects, types (any one of that type), or the rows of `PartialObjects.FromTable`. What a timeout-setting handler scheduled, judged as a whole |
| `ThenNoMessageScheduled<T>()` | none was scheduled |
| `ThenHandled<T>()` / `ThenHandled(Type)` | a `T` was handled **successfully** while the act ran: the act's own message, or one it caused. At least one execution completed without an exception, whether the message went through a queue or was invoked with `InvokeAsync()` (a generated gRPC service invokes its message too). <Badge type="tip" text="7.5" /> Before 7.5 it passed for an invoked message whose handler threw |
| `ThenNotHandled<T>()` / `ThenNotHandled(Type)` | no `T` was handled: no execution of it even **started**. A failed attempt still counts as handled, because its handler ran |

A `T` matches its subtypes too.

**Sent and scheduled are two separate sets.** A message scheduled for later is never "sent", even one a transport
records as sent, so `ThenMessageSent` doesn't see it and `TheMessagesSent` doesn't list it; when one of the expected
type was scheduled instead, the failure says so ("one was SCHEDULED for later: use ThenMessageScheduled"), and the
other way round. **The act's own message is never counted as sent**: it is what the act dispatched, not what the
handling produced. It is exempt from the sent count only, so when it is only scheduled it is a scheduled message like
any other, and `ThenNoMessageScheduled<T>()` of its type fails plainly.

**Messages to a stubbed broker.** When the host stubs its brokers (`DisableAllExternalWolverineTransports()` or
`StubAllExternalTransports()`), nothing it sends to them is ever delivered. The act doesn't wait for those messages on
any setting of `IncludeExternalTransports`: `ThenMessageSent` and `ThenMessageSentExternally` see a message sent to a
broker, and `ThenMessageScheduled` sees one scheduled for a broker. In Wolverine 7.1.1 and earlier, an act that sent to
a stubbed broker with `IncludeExternalTransports` on waited out its `Timeout` and failed with `This TrackedSession
timed out before all activity completed.`, and with it off the message was recorded as scheduled rather than sent.

**Messages to an outside system.** With `IncludeExternalTransports` on, the act doesn't wait for a message sent to a
real broker that none of the applications it tracks will receive: one whose destination is declared with
`.ExternalSystem("Order system")`, or one no tracked application listens to, such as a Kafka topic only an outside
system reads. A round trip through the broker back into the application still waits for the receive. An exchange or a
topic that a broker routes (RabbitMQ, Azure Service Bus, SNS and the like) waits whenever the application listens on
that broker, so declare an outbound-only one with `.ExternalSystem(...)`. In Wolverine 7.1 and earlier the act waited
out its `Timeout` on such a send. See [messages sent outside the tracked applications](/guide/testing#messages-sent-outside-the-tracked-applications).

**A refused act's messages are judged too** (7.2). An HTTP act that answered with a 4xx was refused, but it may still
have sent exactly what a message step looks for: an endpoint's
[`OnCommitFailed`](/guide/http/exception-handling#oncommitfailed) method answers 409 and sends the compensation. So the
message steps (`ThenMessageSent`, `ThenMessageSentLocally`, `ThenMessageSentExternally`, `ThenMessagesSent`,
`ThenMessageScheduled`, `ThenMessagesScheduled`, `ThenHandled`) and the steps about what the act's cascades appended
(`ThenCaused`, `ThenEventuallyCaused`) judge the act's tracked session whether or not it was refused, and a failure adds
`The act was refused: 409: …` so the refusal is not lost. Only an act that *failed* (it threw, or answered a 5xx) stops
them, with `The act failed: …`. The steps about the act's own work (`ThenEvents`, `ThenEmitted`, the read model steps)
still fail with `The act was refused: …`, and the [refusal steps](#assert-refusals) are unchanged:

```csharp
[Fact]
public async Task a_lost_race_for_the_room_voids_the_card_hold()
{
    await GivenEvents<RoomHold>(hold, new RoomHeld(hold, "Ann"));

    // The endpoint's OnCommitFailed answers 409 and sends VoidCardHold
    await WhenPosted(new HoldRoom(hold, "Bea"));

    await ThenRefusedWithProblem(Specify<ProblemDetails>().With(x => x.Status, 409));
    ThenMessageSent(new VoidCardHold(hold, "Bea"));
    ThenHandled<VoidCardHold>();
}
```

Before 7.2 every message step after a refusal failed with `The act was refused: …`, and only `ThenHandled` could see
the compensation.

**`ThenHandled` is judged whether or not the act failed**, since an act's failure may be exactly the story. When it
fails, it says what happened to the message instead: it ran and every attempt failed, each attempt's exception named
(and whether it was moved to the error queue); it was only scheduled, with the hint to add
`WhenScheduledMessagesAreExecuted()`; Wolverine found no route or handler for it; it was sent elsewhere and no
handler of it executed within the act; or it never appeared in the act's message activity. It then lists every
other exception the act's tracked session captured.

### When a message step fails {#when-a-message-step-fails}

Every failed message step ends with the act's message activity in one line:

```
Activity: 2 sent, 1 scheduled, 1 executed, 0 failed — see the Message activity report
```

`sent` leaves out the act's own message; `scheduled` counts everything scheduled, the act's own message included;
`failed` counts failed attempts. The **Message activity** report it points to is every envelope record of the act's
tracked session, in order, with the session's clock in ms, the event, the message type (the act's own messages
marked `(the act's own)`), destination, attempt and service. A failed execution or a dead-lettered envelope is a red
row carrying the exception's type and message. A handler that stopped before it ran, because a required entity it loads
was not found, shows `MessageSucceeded, but the handler stopped: the required SubmittedCartData ('submittedCartData') was
not found` rather than a bare `MessageSucceeded` (7.2). Every row also carries the envelope's message id, correlation id,
causation id (the id of the message that caused it), saga id, and the OpenTelemetry trace and activity ids, which
are the keys for finding the same message in your traces and logs. An *Events appended* report sits beside it, and
an HTTP specification's *HTTP exchanges* report carries the correlation id the request sent.

Like every Bobcat scenario report, these are written out **only when the scenario fails** (`ReportVisibility.OnFailure`),
so a green suite pays nothing for them, and each is capped at 200 rows with "…and N more" rather than a silent cut.
`bobcat run --verbose` (or `BOBCAT_VERBOSE_REPORTS=1`) writes them for passing specifications too. See
[Custom Telemetry on Failure](https://bobcat.jasperfx.net/failure-telemetry).

### What a failure names <Badge type="tip" text="7.2" /> {#what-a-failure-names}

Some failures have a likely cause in how the application is wired rather than in its logic, and the step says so:

- **The inner exceptions of a failed act.** `The act failed: …` (and `but the act threw …`, `handling it failed, so it
  arranged nothing: …`) lists the exception, then one ` ---> Type: message` line per inner exception, every inner
  exception of an `AggregateException` included, so a wrapper's `InvalidOperationException: Could not post the order`
  is followed by the ` ---> NotImplementedException: TODO: …` inside it. An inner message the outer one already quotes is
  shown once: since JasperFx 3.28 an `ApplyEventException` names the event, the projected type and its inner exception
  itself (`Failure to apply event #1 Id(…) (CartCreated) to Cart: NotImplementedException: TODO: Cart.Apply(CartCreated)`),
  so no line repeats it. A step that *throws* such an exception itself (a live aggregation in `ThenAggregate`, say)
  gets the same chain from the Bobcat release after 1.4.0 on.
- **A view nothing builds.** `ThenReadModel<T>` / `ThenDocument<T>` with no document says `no projection registered with
  the store builds a T, so nothing could have written one`, with the registration to add
  (`opts.Projections.Snapshot<T>(SnapshotLifecycle.Inline)`, or `opts.Projections.Add<TProjection>(…)`). It does this
  when the store's description of its projections lists none that aggregates `T` or declares it as a document it
  writes. When one does, the step still says `either nothing routed to this id or its identity rule differs`.
- **An automation whose trigger was never forwarded.** When `ThenCaused`, `ThenMessageSent<T>` or
  `ThenMessageSent(expected)` finds nothing, and the act (or a cascade) appended an event that a Wolverine handler
  takes but that no message in the tracked session carried, the failure names that event and its handler: `PriceChanged
  was appended and Wolverine handles it (ArchiveOnPriceChangeHandler), but no message carried it: the event was never
  forwarded to Wolverine, so that handler never ran. Is event forwarding on (UseFastEventForwarding, or a subscription
  such as PublishEventsToWolverine)?`
- **A received command that only an endpoint accepts.** `WhenReceived` on a command that no message handler takes but
  a Wolverine.HTTP endpoint does fails with `IndeterminateRoutesException`, followed by `SubmitCart is accepted by POST
  /api/submit-cart, not by a message handler: act with WhenPosted on a WolverineHttpSpec.`
- **A server failure on a refusal or status step.** `ThenRefusedWithProblem`, `ThenResponseIs` and `ThenNotFound` after a
  5xx show the status as an unjudged value and fail with the server's exception: `Expected the endpoint to refuse with
  a 4xx ProblemDetails, but it answered 500 — the server failed: NotImplementedException: TODO: AddItem`. That is the
  exception the tracked session captured, or else the response body's message lines without the stack trace, or a
  ProblemDetails body's title and detail. A failed status cell would hide that message behind `expected '4xx' actual
  '500'`, so the cell is not judged here. When the endpoint's exception reached the test's in-memory server instead of
  becoming a response, the step says `it threw instead of answering — the server failed: …`. Before, it said no HTTP
  call had been made.
- **A read the server failed.** A `WhenReading` or `WhenReadingRoute` answered with a 5xx fails its own When step,
  naming the request, the status and the server's exception: `The read failed: GET /api/carts/… answered 500 — the
  server failed: NotImplementedException: TODO: CartItems.Apply(CartCreated)`. When the endpoint's exception reached the
  test's in-memory server instead, it says `threw instead of answering — the server failed: …`. Before, the step showed
  a ✓ beside `status: 500` and the cause was only in the HTTP exchanges report. A read's When step is the only place
  that can say so, because no event or message step follows a read to judge it. Outside a Bobcat recording (a plain
  test), the read throws `SpecificationFailedException` with that message, after the act is captured, so `LastAct`
  and `LastResponse` still describe it. A 4xx is still a refusal, not a failure: `ThenNotFound()` after a read of
  something missing passes as before.
- **Nothing to verify, and why.** `ThenMatches(response, Specify<T>()…)` on the null a failed or refused read hands back
  adds the act's failure or refusal to `Expected a CartItems but there was nothing to verify`: `. The act failed: …` or
  `. The act was refused: 404: …`. An HTTP act's server failure reads as the exception's message lines, not the whole
  response body: `POST /api/add-item answered 500 — the server failed: …`, without the stack trace or the headers a
  development-mode body carries.
- **Every member that differs** <Badge type="tip" text="7.2" />. A partial object that does not match, in `ThenMatches`,
  `ThenAggregate`, `ThenReadModel`, `ThenDocument`, `ThenSingleReadModel`, `ThenSingleDocument`, a saga step,
  `Verify`, `ThenRefusedWith<TException>` or `ThenRefusedWithProblem`, fails with one line naming every member that
  differs and its values: `Delivery did not match: RetriedThreeTimes: expected 'True', got 'False'; OutboxRowsLeft:
  expected '0', got '1'`. After ten members the line ends `…and N more`; the step's table still shows every cell.
  Before, a recorded step's summary named only its first failed cell, so a second wrong member was visible only in the
  table.
- **A handler that stopped on a missing entity.** A message handler whose required `[Entity]`, `[ReadModel]` or
  `[WriteModel]` is not found logs that and stops, and Wolverine counts the execution a success, so whatever it would
  have appended or sent is simply missing. When `ThenEvents`, `ThenEmitted`, `ThenCaused` or `ThenMessageSent` then
  finds nothing, the failure names the handler that stopped and why: `PublishCart was handled, but its handler stopped
  before it ran: the required SubmittedCartData ('submittedCartData') was not found. A message handler logs a missing
  required entity and stops: arrange it in the Givens, or make a miss fail the handler with OnMissing =
  OnMissing.ThrowException.` The Message activity report marks the same row (see
  [When a message step fails](#when-a-message-step-fails)).

## Faults, dead letters and sagas across services <Badge type="tip" text="7.0" /> {#faults-dead-letters-and-sagas}

A specification about failures usually spans two services, each a host of its own in the test process. `AlsoTrack(host)`
tracks the second one in every act, and `DeadLettersFailTheAct = false` makes a dead letter an outcome to judge rather
than a failed act. Steps that take `by` name a service by its `ServiceName`. The
[SagaFaults sample](https://github.com/JasperFx/CritterStackSamples/tree/main/SagaFaults) uses all of these.

| Step | |
|---|---|
| `ThenDeadLettered<T>(by?)` / `ThenNotDeadLettered<T>(by?)` | a `T` was (not) moved to the error queue |
| `ThenDeadLettered<T>(by, tagged)` | and its dead letter carries that [tag](/guide/durability/dead-letter-storage#dead-letter-tags), read back from the service's dead letter storage |
| `ThenHandled<T>(by)` / `ThenNotHandled<T>(by)` | a `T` was (not) handled in that service. `ThenHandled<T>(by)` counts an execution as `ThenHandled<T>()` does. <Badge type="tip" text="7.5" /> Before 7.5 it failed for an invoked message that the service handled |
| `ThenAttempted<T>(count, by?)` | a `T` was attempted exactly `count` times, the first attempt and every retry |
| `ThenTheSagaHandled<TSaga, TMessage>(id)` | the saga with that id handled a `TMessage` |
| `GivenSaga<TSaga>(saga)`, `ThenSaga<TSaga>(id, expected?)`, `ThenNoSaga<TSaga>(id)` | arrange or check a saga through its own storage: a document store, the lightweight saga tables, or memory |
| `ThenTheSagaStatusIs<TSaga>(id, status)` | a `CompensatingSaga`'s status |
| `ThenTheSagaCompensated<TSaga, TMessage, TException>(id)` / `ThenTheSagaFailedToCompensate<…>(id)` | its compensation log has that entry: the failed message, the thrown exception or a subclass of it, and the outcome |
| `ThenWaitingInTheOutbox<T>(by, to)` / `ThenNothingWaitingInTheOutbox<T>(by)` | a `T` to the service named `to` is (not) waiting in the durable outbox of `by` |
| `ThenStillInTheInbox<T>(by)` | a `T` is still in the durable inbox of `by`, to be tried again |

Some failures can only be arranged from inside Wolverine, so these steps go through test hooks in it:

| Step | Arranges |
|---|---|
| `GivenTheServiceCrashesAfterItsNextDeadLetter(service)` | the service stops right after its next dead-letter move commits, so the faults written with the dead letter stay in its outbox |
| `WhenTheServiceRestarts(service)` | a new act: what the service owned in its inbox and outbox is released and recovered, as for a node that went away, and the act waits until what the crash left behind is handled |
| `GivenTheNextDeadLetterMoveFails(service)` | the next dead-letter move fails before it commits and rolls back. The act waits until the message is handed back to the inbox |
| `WhileCompensatingTheSagaIsChanged<TSaga>(id, onEveryAttempt)` | another message saves the saga while it is being compensated, once or on every attempt |
| `WhileCompensatingTheSagaIsCompleted<TSaga>(id)` | another message completes the saga just before it is compensated |

## Delivery: send attempts, the outbox and raw messages <Badge type="tip" text="7.2" /> {#delivery}

These steps are about what happens to a message on its way out of the application, and on its way in from a system
that is not Wolverine. They expect the specification host to stub its brokers (`opts.StubAllExternalTransports()` or
`services.DisableAllExternalWolverineTransports()`), as a scaffolded TestSupport does.

| Step | |
|---|---|
| `ThenSendAttempts(destination, count)` | since the act began, sending to the stubbed endpoint `destination` was attempted exactly `count` times, the first send and every retry. Reads "sending to kafka://topic/published-carts is attempted 4 times" |
| `ThenOutboxIsEmpty(by?)` | nothing waits in the durable outbox, in any message store of the application (or of the service named `by`). Reads "the outbox is empty" |
| `ThenNoOutgoingEnvelopesFor(destination, by?)` | nothing waits in the durable outbox to be sent to `destination`. Reads "nothing waits in the outbox for kafka://topic/published-carts" |
| `WhenReceivedRaw(listener, payload, headers?)` | the act: a raw payload received at a listening endpoint. See [Raw messages](#raw-messages) |

### Send attempts and the outbox {#send-attempts-and-the-outbox}

Make the sends to an endpoint fail with `Host.SimulateSendFailures(uri)` (or `x.FailSendsTo(uri)` in
`StubAllExternalTransports(x => ...)`), and the endpoint's own sending agent runs its
[sending failure rules](/guide/messaging/sending-error-handling#proving-a-rule-in-a-specification), with their real
cooldowns, exactly as in production. Every attempt to a stubbed endpoint is recorded, so:

```csharp
Host.SimulateSendFailures(OrderSystem);

await WhenReceived(new PublishCart(cartId));

ThenEvents(new CartPublished(cartId));

// The first send and the rule's three retries
await ThenSendAttempts(OrderSystem, 4);

// The rule's last action completed the envelope, so it left the outbox
await ThenNoOutgoingEnvelopesFor(OrderSystem);
```

Retries outlive the act: the act's tracked session ends once the message is sent, while a sending failure rule retries
after its cooldowns. So `ThenSendAttempts` waits up to `EventuallyTimeout` for the attempts to reach `count`, then,
when the last attempt failed, for half a second without another one, so a retry too many is counted too. Only the
attempts made since the last act began count. A wrong count fails naming every attempt, timed from the first:

```
Expected sending to kafka://topic/published-carts to be attempted 3 times, but it was attempted 4 times:
+0 ms failed (SimulatedSendFailureException), +52 ms failed (SimulatedSendFailureException), ... See the Send attempts report.
```

The *Send attempts* report lists every attempt the step saw, to every destination, with its outcome and exception.

**A rule that pauses the sender** (7.2). A sending failure rule ending in
[`PauseSending(...)`](/guide/messaging/sending-error-handling#pausing-the-sender), or enough failures to trip the
endpoint's circuit breaker, stops the endpoint's sending agent, and in production it stays stopped for the pause. In a
suite, that would hold back every later specification's sends to the destination, which then fail with
`Expected a RoomPublished to be sent, but none was`. So the agent is resumed at once:

- `Host.RestoreSends(uri)` (and `RestoreAllSends()`) makes the stub accept again **and** resumes the agent to that
  destination, calling off the rest of the pause. Call it where the specification ends, as before.
- `ResetAsync()` between specifications resumes every agent to a stubbed endpoint that a simulated failure latched or
  paused, even when a specification forgot `RestoreSends`. It leaves what each destination does alone: a destination
  still set to fail fails again.
- `await Host.ResumeSendingAsync(uri?)` resumes the agents without restoring the sends, and waits until what they held
  back for retry is handed back to them.

```csharp
public class publishing_rooms_when_the_broker_is_down(AppFixture app) : WolverineSpec(app.Host), IAsyncLifetime
{
    private static readonly Uri Rooms = new("kafka://topic/rooms");

    public async ValueTask InitializeAsync() => await ResetAsync();

    public ValueTask DisposeAsync()
    {
        // Accepts again, and resumes the agent the rule's PauseSending(30.Seconds()) paused
        Host.RestoreSends(Rooms);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task the_rule_retries_once_and_pauses_the_topic()
    {
        Host.SimulateSendFailures(Rooms);

        await WhenReceived(new PublishRoom(Guid.NewGuid()));

        await ThenSendAttempts(Rooms, 2);
    }
}
```

Before 7.2 nothing public resumed the agent: it stayed paused for the rule's whole pause, and the only way out was
casting it to `SendingAgent` and calling `MarkSuccessAsync()`.

`ThenOutboxIsEmpty` and `ThenNoOutgoingEnvelopesFor` read the outbox of every message store the application has (the
main store, ancillary stores, tenant databases) through the store's admin API, so they work with any durable store.
They look again until the outbox is empty or `EventuallyTimeout` passes, because an envelope leaves the outbox only once
it is sent or a rule gives up on it. The outbox holds the envelopes of an endpoint the application made durable with
`UseDurableOutbox()`, which is a choice the application makes, never a default. An application with no message store
fails both steps, saying it has no outbox. A failure names what still waits:

```
Expected nothing in the outbox for kafka://topic/published-carts, but 1 envelope (cart-published 08df... to
kafka://topic/published-carts) still waits there.
```

`ThenSendAttempts` fails on a host that sends to real brokers: only a stubbed endpoint records its attempts.

### Raw messages {#raw-messages}

A system that is not Wolverine sends plain JSON, received with `ReceiveRawJson<T>()` (Kafka, NATS),
`ReceiveRawJsonMessage(...)` (Amazon SQS) or `DefaultIncomingMessage<T>()` (RabbitMQ, Azure Service Bus). Its payload is
a contract, and `WhenReceivedRaw` tests it end to end: the payload goes through the listening endpoint's own envelope
mapper and the serializer the handler pipeline would pick, then through the endpoint's handler pipeline to the handler.

```csharp
[Fact]
public async Task the_inventory_system_reports_a_products_inventory()
{
    // What the inventory system puts on the wire
    await WhenReceivedRaw("kafka://topic/inventories", """
        {
          "productId": "0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69",
          "inventory": 5
        }
        """);

    ThenEvents(new InventoryChanged(Guid.Parse("0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69"), 5));
}
```

The listener need not run: in a host with stubbed transports its endpoint is still configured, and that is what the act
uses. It does not go through the durable inbox. The message read from the payload is the act's own message, as
`WhenReceived`'s is. Pass `headers` for a payload that arrives with broker headers or attributes.

A payload the listener cannot read, such as JSON that is not valid or a payload with no message type to read it as, is
the act failing, as a handler throwing is: `ThenRefusedWith<JsonException>()` judges it, and every other step fails
saying so. An endpoint that does not exist, does not listen, or whose transport cannot read a raw payload this way fails
the specification at the act. The transports that can are Kafka, RabbitMQ, Azure Service Bus, Amazon SQS and NATS.

To check only the contract, without a handler, read the payload with the endpoint's
[raw message reader](/guide/messaging/transports/kafka#reading-a-raw-message-as-the-listener-would) in an ordinary test.

## Dynamic Consistency Boundaries {#dynamic-consistency-boundaries}

For a decision whose consistency boundary is a tag query rather than one stream (the jasperfx.net tutorial
[Event Sourcing with Dynamic Consistency Boundaries](https://jasperfx.net/news/event-sourcing-with-dynamic-consistency-boundaries) builds and specifies a whole application this way):

```csharp
await GivenEvents<SeatAvailability>(theScreeningId.Value,
    Tagged(new ScreeningScheduled(theScreeningId, 10), theScreeningId));

await WhenReceived(new ReserveSeat(theScreeningId, theCustomerId, "4C"));

ThenEvents(Specify<SeatReserved>().With(x => x.Seat, "4C").Tagged(theCustomerId, theScreeningId));
ThenEventsOn(EventTagQuery.For(theCustomerId), Specify<SeatReserved>().With(x => x.Seat, "4C"));
await ThenDcbModel<SeatAvailability>(EventTagQuery.For(theScreeningId),
    Specify<SeatAvailability>().With(x => x.Seats, 9));
```

| Step | |
|---|---|
| `Tagged(event, tags…)` / `.Tagged(tags…)` | an event arranged or expected with exactly these tags, in any order. A tag left out is as wrong as a wrong one |
| `ThenEventsOn(EventTagQuery, params events)` / `ThenNoEventsOn(EventTagQuery)` | exactly these, in order, among the act's events the query selects. Arranged history never counts |
| `TheDcbModel<T>(query)` | `T` projected over the events the query selects; null when nothing matches. Not a step |
| `ThenDcbModel<T>(query, expected)` | and it matches `expected` |

Tag-judging steps need the tags the act appended. An act through the bus has them from the tracked session. A
store-only act (`WhenActing` on a `CritterStackSpec`, or a commit the tracked session never heard) reads its events
back from the store with every tag they were appended with <Badge type="tip" text="7.0" />, so the same steps judge
it on Marten, Polecat and Fisher:

<!-- snippet: sample_bobcat_store_only_act_reads_tags_back -->
<a id='snippet-sample_bobcat_store_only_act_reads_tags_back'></a>
```cs
[Fact]
public async Task a_store_only_act_is_judged_on_the_tags_the_store_appended()
{
    var course = Guid.NewGuid();
    await GivenEvents(course, new CourseOpened(theCourse, 10));

    await WhenActing("a learner takes a seat", takingASeat(course, theCourse, theLearner));

    // Selected by the tags the store wrote, whichever stream the event landed on
    ThenEventsOn(EventTagQuery.For(theCourse), Specify<SeatTaken>().With(x => x.Learner, theLearner.Value));
    ThenEventsOn(EventTagQuery.For(theLearner), Specify<SeatTaken>());

    // Exactly these tags, in any order: a tag left out is as wrong as a wrong one
    ThenEvents(Specify<SeatTaken>().Tagged(theCourse, theLearner));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Bobcat/Wolverine.Bobcat.Tests/store_only_act_tags.cs#L23-L41' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bobcat_store_only_act_reads_tags_back' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A wrong tag fails with what the store appended beside what the step named. A store built against a JasperFx older
than 3.20 returns no tags, and then a tag-judging step fails and says why, rather than reporting every tagged event
missing.

### The boundary the decision loaded {#the-boundary-the-decision-loaded}

The boundary steps judge what the act's own `[DcbModel]` handler *loaded*: the tag query a concurrent append is
checked against when the boundary is saved. They are deterministic: nothing is appended and nothing races, because
a hypothetical event is matched against the recorded query.

```csharp
await WhenReceived(new ClaimBadge(theConference, theAttendee));

// Exactly the tag query the handler's Load() returned
ThenTheConsistencyBoundaryIs(EventTagQuery.For(theConference).AndEventsOfType<BadgeClaimed, BadgeRevoked>());

// Another badge claimed or revoked for the same conference would have conflicted...
ThenAConcurrentEventWouldConflict<BadgeClaimed>(theConference, new AttendeeId("ATT-99"));
ThenAConcurrentEventWouldConflict(Specify<BadgeRevoked>().Tagged(theConference));

// ...but not one for another conference, nor an event type the decision never read
ThenAConcurrentEventWouldNotConflict<BadgeClaimed>(new ConferenceId(Guid.NewGuid()), theAttendee);
ThenAConcurrentEventWouldNotConflict<SessionProposed>(theConference);
```

| Step | |
|---|---|
| `ThenTheConsistencyBoundaryIs(query)` | the act loaded exactly one boundary, and its query is exactly this: the same conditions, in any order, none missing and none extra |
| `ThenTheConsistencyBoundaryIs<TModel>(query)` | the boundary loaded for `TModel`, for an act that loads several |
| `ThenAConcurrentEventWouldConflict(event)` / `<TEvent>(params tags)` | another writer appending this between the act's read and its write would have made it fail with a concurrency conflict |
| `ThenAConcurrentEventWouldNotConflict(event)` / `<TEvent>(params tags)` | it falls outside every boundary the act loaded |

They're judged whether the act succeeded or was refused, because a refusal is decided over the same boundary.
`LastAct.Boundaries` holds what was loaded, in load order; a cascade's loads are not there.

### A concurrent writer {#a-concurrent-writer}

`WhileActing(params events)` arranges a real concurrent append: while the next act runs, another writer appends these
events between the act's read and its write, on a new stream. Tag them to put them inside or outside a boundary.
Inside, the act's save fails with a `DcbConcurrencyException` (`ThenRefusedWith<DcbConcurrencyException>()`), or an
error policy retries it and `ThenRetried()` passes; outside, the act is not disturbed. It needs the store integrated
with Wolverine (`IntegrateWithWolverine()`). An act that saves nothing never gives the append a moment to land, and
fails saying so.

### Implied tags <Badge type="tip" text="7.0" /> {#implied-tags}

An event the store tags by itself, through `[DcbTag]` members, tag rules or a discovered tag type, needs no
`Tagged(...)` when it is arranged: `GivenEvents` and `WhileActing` append through the store, which adds its tags.
`ThenEvents(...Tagged(...))` and the boundary steps judge what the store wrote. A whole event passed to
`ThenAConcurrentEventWouldConflict` or `ThenAConcurrentEventWouldNotConflict` without tags is judged with the tags the
store would append it with; an event the store would not tag at all is still refused.

<!-- snippet: sample_bobcat_implied_dcb_tags -->
<a id='snippet-sample_bobcat_implied_dcb_tags'></a>
```cs
[Fact]
public async Task the_decision_and_its_event_carry_the_tags_the_store_implies()
{
    // No Tagged(...): [DcbTag] tags the CourseOpened, the tag rule the LearnerJoined
    await GivenEvents(Guid.NewGuid(), new CourseOpened(theCourse, 10));
    await GivenEvents(Guid.NewGuid(), new LearnerJoined(theLearner.Value, "Ada"));

    await WhenReceived(new TakeSeat(theCourse, theLearner));

    // What the store wrote: the course tag from [DcbTag], the learner tag from the rule
    ThenEvents(Specify<SeatTaken>().Tagged(theCourse, theLearner));
    ThenTheConsistencyBoundaryIs(theBoundary);

    // A whole event named without tags carries the ones the store would append it with
    ThenAConcurrentEventWouldConflict(new SeatTaken(theCourse, anotherLearner.Value));
    ThenAConcurrentEventWouldConflict(new LearnerJoined(theLearner.Value, "Ada again"));
    ThenAConcurrentEventWouldNotConflict(new SeatTaken(new CourseId(Guid.NewGuid()), anotherLearner.Value));
    ThenAConcurrentEventWouldNotConflict(new CourseRenamed(theCourse, "Event Modeling 101"));
}

[Fact]
public async Task a_concurrent_implicitly_tagged_append_inside_the_boundary_refuses_the_act()
{
    await GivenEvents(Guid.NewGuid(), new CourseOpened(theCourse, 10));
    await GivenEvents(Guid.NewGuid(), new LearnerJoined(theLearner.Value, "Ada"));

    WhileActing(concurrently: new SeatTaken(theCourse, anotherLearner.Value));

    await WhenReceived(new TakeSeat(theCourse, theLearner));

    ThenRefusedWith<DcbConcurrencyException>();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Bobcat/Wolverine.Bobcat.Tests/implied_dcb_tags.cs#L204-L239' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bobcat_implied_dcb_tags' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## What the act eventually caused {#what-the-act-eventually-caused}

The tracked session sees what happens inside the act. `ThenEventuallyCaused` reaches past it, to events appended
across an asynchronous boundary: a message an event subscription published, an async projection's side effect:

```csharp
await WhenReceived(new ShipParcel(theParcel));

await ThenEventuallyCaused(new ParcelShipped(), new LabelPrinted(theParcel));
await ThenEventuallyCaused<LabelPrinted>();
```

Every act runs under a correlation id of its own (`ActCorrelationId`, `LastAct.CorrelationId`). Once the async
daemons have caught up, the step queries the event store for every event recorded with that id, judged as
`ThenEmitted` judges, and keeps looking for up to `EventuallyTimeout` (10 seconds by default) for work that lands
after the daemons.

Three things it needs from you:

- **The store has to record correlation ids.** Marten 10, Polecat 6 and Fisher 2 do by default; on Marten they are
  off again if you set `Events.MetadataConfig.CorrelationIdEnabled = false` or call `RestoreV9Defaults()`. When the
  store doesn't record them, the step fails and says how to turn them on.
- **Every hop has to carry the id.** Wolverine's handlers do. An event subscription or a projection's side effect that
  publishes a message has to pass the event's `CorrelationId` on itself, as in
  `bus.PublishAsync(message, new DeliveryOptions { CorrelationId = e.CorrelationId })`.
- **An HTTP act sends the id as the `X-Correlation-ID` header.** For Wolverine.HTTP to apply it,
  `WolverineHttpOptions.ApplyCorrelationIdHeaderToAllEndpoints` has to be on, which it is by default from Wolverine
  7.0.

An act sent for a tenant is looked for within that tenant: filtered by it on a conjoined store, and in the tenant's
own database on a store that spreads its tenants across several. An act with no tenant on such a store is looked for
in every database. The same mechanism without Bobcat is
[Finding events caused past an asynchronous boundary](/guide/testing#finding-events-caused-past-an-asynchronous-boundary).

## Reading what happened {#reading-what-happened}

None of these is a step: each reads the capture, and the assertion that follows is the step.

| | |
|---|---|
| `LastAct` | what the last act did: `Session` (the tracked session), `NewEvents`, `AllNewEvents`, `ForeignEvents`, `StartedStreams`, `MessagesSent`, `OwnMessages`, `OnlyScheduled`, `Error`, `Refusal`, `Appended` (each committing session with the message it handled), `Boundaries`, `CorrelationId`, `Attempts`, `TenantId` |
| `TheEvent<T>()` | the one `T` the act appended; throws unless exactly one was |
| `TheEvents` | every event the act appended |
| `TheMessagesSent` | every message the act sent or published. A message scheduled for later is not among them |
| `TheAggregate<T>(id)` | the write model, folded from its stream |
| `TheStartedStream<TAggregate>()` / `TheStartedStreamKey<TAggregate>()` | the id the last act assigned to the stream it started |
| `TheStreamVersion(id)` | the stream's version now |
| `LastResponse` (`WolverineHttpSpec`) | the last HTTP act's Alba result |
| `TheResponse<T>()` (`WolverineHttpSpec`) | the last HTTP act's 2xx body, for the acts that don't hand one back |

`LastAct.Session` is Wolverine's `ITrackedSession`, and its own diagnostics are the material for a red spec:
`Status`, `AllExceptions()`, and above all `AllRecordsInOrder()`, which is the causal chain of what was sent, handled,
retried and dead-lettered, in order. That is what an assertion message alone throws away, and what the
[Message activity report](#when-a-message-step-fails) writes out for you on failure. For why that matters to an AI
agent fixing a failing test, see
[Agent Friendly Integration Tests](https://bobcat.jasperfx.net/tutorials/agent-friendly-tests).

## Settings {#settings}

| | Default | |
|---|---|---|
| `ProjectionTimeout` | 20 s | how long a step that reads a projection waits for the async daemons |
| `Timeout` | 5 s | how long an act's tracked session waits for everything it caused to settle, and the default for `WhenScheduledMessagesAreExecuted` |
| `IncludeExternalTransports` | `true` | whether the tracked session also waits on external transports. A send to a stubbed broker is never waited for ([messages to a stubbed broker](#assert-messages)), nor one to an external system or to a destination no tracked application listens to ([messages sent outside the tracked applications](/guide/testing#messages-sent-outside-the-tracked-applications)) |
| `EventuallyTimeout` | 10 s | how long `ThenEventuallyCaused` keeps looking once the daemons have caught up |
| `UnspecifiedValues` | Bobcat's | what fills the members a partial object leaves unspecified when it is built for a Given or a When |

All of them are on the scenario and on its `*Spec`. A `WolverineScenario` and a `CritterStackScenario` take a
`storeName` naming the default store of an application with several event stores (steps go to the store that owns
their types, and `In<TStore>()` / `In("name")` address one explicitly, see [Several event stores](#several-event-stores)),
and `ResetAsync()` clears every store and forgets the last act (a `WolverineScenario`'s clears Wolverine's persisted
envelopes too, and resumes every sending agent to a stubbed endpoint that a simulated send failure paused).

## Reviewing specifications without running them <Badge type="tip" text="7.2" /> {#reviewing-without-running}

A reviewer can read a suite written in this vocabulary without a database, a broker or a host. Bobcat 1.5's generator
reads every specification's steps from source when the spec project builds, and writes them into the built assembly.
`bobcat preview` and the Specifications tab of `bobcat ui` read them back from there, so nothing runs: no module
initializer, no fixture, no Postgres.

```bash
bobcat preview                                            # the spec project found from the current directory
bobcat preview src/ShoppingCart.Specs --html specs.html   # also as one self-contained page, to attach to a pull request
bobcat ui --specs src/ShoppingCart.Specs                  # the Specifications tab, grouped by chapter, slice and rule
```

Every Given, When and Then on `WolverineSpec`, `WolverineHttpSpec`, `CritterStackSpec` and their scenarios declares
how a call to it reads with Bobcat's `[StepText]`, in the words the step records when it runs. A spec reviews as it
will read in the run's results:

```
Given Cart #theCart has already recorded CartCreated(CartId: #theCart)
When  AddItem(CartId: #theCart, ItemId: #second, Price: 10) is posted to "/api/add-item"
Then  ItemAdded(CartId: #theCart, ItemId: #second, Price: 10) are emitted
And   no InventoryRequested is sent
```

Values read the way the run shows them: `#theCart` for a local or field holding an id, `Type(Member: value)` for an
object, and a grid under the step once a list grows past the inline limit. A value the act computes, or anything else
the generator cannot follow, is shown as its source expression and counted on the summary line.

A template is fixed text around its arguments, so a few steps review a little differently from how they run:

- **Grammar.** A template cannot agree with its argument: one event reads "ItemAdded are emitted", and
  `ThenAggregate<Order>` reads "there is a Order". The run says "is" and "an".
- **Types or values.** `ThenEvents(new ItemAdded(…))` names the event's values in review; the run names its type and
  puts the values in cells.
- **What only the run knows.** An HTTP act with no route (`WhenPosted(command)`) or with a route name
  (`WhenPostedToRoute`) reviews without the URL the run resolves from the host's endpoints.
  `WhenScheduledMessagesAreExecuted` cannot name the messages the earlier act scheduled, nor `ThenTheSagaWas` the saga
  type the earlier read named.
- **Optional clauses.** A clause the run leaves out for a null argument is left out of the template: the `by` service
  of the fault, dead-letter and outbox steps, `ThenMessageSent<T>`'s destination, `ThenMessageScheduled<T>`'s delay,
  and the "for tenant" suffix of a step taken through `ForTenant(…)`.
- **More than one sentence.** `WhenActingOn` (the version, the act and its outcome), `ThenStreamIsStartedWithEvents`
  and `ThenDcbModel` record two or three steps when they run and review as one.

A vocabulary of your own declares its text the same way. A placeholder names a parameter or a type parameter, and one
that names neither is BOBCAT047 where the method is declared:

```cs
// On your spec base class: the step records "the Order #order is archived" when it runs
[StepText("the {TAggregate} {id} is archived")]
public async Task ThenArchived<TAggregate>(Guid id) where TAggregate : class
{
    using var step = ScenarioRecorder.Step("Then", $"the {typeof(TAggregate).Name} {ScenarioValues.Format(id)} is archived");
    // ...check it
}
```

Bobcat's [Reviewing Specifications Without Running Them](https://bobcat.jasperfx.net/reviewing-specifications) covers
what is read from source, the last run's snapshots that fill in a step it cannot read, `--docs` and `--json`, and
[the Specifications tab](https://bobcat.jasperfx.net/bobcat-ui#the-specifications-tab).

### A forgotten `await` is BOBCAT043 {#a-forgotten-await}

Most steps here return a `Task`, and a few (`ThenEvents`, `ThenNoEvents`) do not, so a spec cannot simply await
everything. A call to an awaitable step without `await` runs its assertion unobserved: it can finish after the
scenario has closed, and a failure in it never fails the test. The compiler says only CS4014, and nothing at all in a
synchronous test. Bobcat's generator reports such a call as
[BOBCAT043](https://bobcat.jasperfx.net/diagnostics#bobcat043), at the call:

```cs
ThenSendAttempts(Rooms, 2);        // BOBCAT043: 'ThenSendAttempts' returns Task and is not awaited
await ThenSendAttempts(Rooms, 2);  // what was meant
```

BOBCAT043 knows a step by its attributes. On Bobcat 1.5.0 those are a step attribute (`[Given]`…`[Step]`) or an Event
Model attribute, but not `[StepText]`, so every awaitable step in WolverineFx.Bobcat also carries an Event Model
attribute. A step that plays no role in the model carries `[EventModelRole(SliceRole.Document, ...)]`: a
Document role puts nothing on a slice or on a specification's body. A Task-returning step on a vocabulary of your own
that declares only `[StepText]` needs the same until a Bobcat release reads `[StepText]` as a step
([bobcat#973](https://github.com/JasperFx/bobcat/issues/973)). Don't add `[Then]` instead: a step attribute makes the
generator record the call as a step of its own, on top of the step the method records itself. The one step that can't
carry a marker yet is the no-argument `AfterAsyncDaemonsCatchUpAsync()`, because a role has to name a parameter.

## The Event Model, from the vocabulary {#the-event-model-from-the-vocabulary}

Every step above that names a command, an aggregate, an event, a read model, a document or a message carries
`[EventModelRole]`, and the HTTP acts carry `[EventModelTrigger(ActTrigger.Http, Route = nameof(route))]`. So a
specification bound to a slice with `[BobcatSpec]` or `[BobcatSlice]` hands Bobcat's generator the slice's whole shape
with nothing authored for the model:

```csharp
[BobcatFeature("Confirming appointments over HTTP")]
public class projected_http_slice(AppHost app) : WolverineHttpSpec(app.Host)
{
    [Fact]
    public async Task a_scheduled_appointment_is_confirmed_over_http()
    {
        var id = Guid.NewGuid();
        await GivenEvents<Appointment>(id, new AppointmentScheduled(id, "Ann"));

        await WhenPosted(new ConfirmAppointmentRequest(id), "/api/appointments/confirm");

        ThenEvents(typeof(AppointmentConfirmed));
        ThenMessageSent<SendConfirmationEmail>();
    }
}
```

That slice reaches the model as an HTTP slice with its route, its command `ConfirmAppointmentRequest` and the message
it publishes. Negative steps (`ThenNoMessageSent<T>`, `ThenNotEmitted<T>`, …), refusals, waits, `WhenTracked` and
`WhenScheduledMessagesAreExecuted` stamp no role on the slice, and `GivenReceived` stamps only a Document role, so an
arranging message never becomes the act. The DCB model steps stamp an aggregate. See
[Binding, not roles](https://bobcat.jasperfx.net/marker-steps#event-model-roles) for how the generator reads them.

An act with a `GET` or `HEAD` trigger and a `ReadModel` role (`WhenReading`, `WhenReadingRoute`) makes its slice a
**Query**. Wolverine derives a read-only GET chain as a Query slice too, so the two halves agree when the model is
merged (see [Exporting the Event Model](/guide/command-line#exporting-the-event-model)).

### What a specification's body states <Badge type="tip" text="7.0" /> {#what-a-specifications-body-states}

The roles give a slice its shape. The same build also writes each specification's **body**, the example it states:
the events given, the one act and the outcomes. `describe-event-model --specs` prints it under the slice and a
monitor draws it beside the specification's verdict (see
[Linking slices to their specifications](/guide/command-line#linking-slices-to-their-specifications)). The events,
read models and messages on a body come from the roles. The steps below say the rest with `[EventModelAct(ActKind)]`
and `[EventModelOutcome]`, which need Bobcat 1.2.2 or later:

| Step | On the body |
|---|---|
| `WhenPublished(message)` | the act is a message published, where `WhenReceived` is a message received |
| `WhenTimePasses(duration)`, `WhenTheClockAdvancesBy(duration)` | the act is time advancing by `duration` |
| `WhenScheduledMessagesAreExecuted()` | the act is the scheduled messages executing |
| `ThenRefusedWith(reason)`, `ThenRefusedWith(reason, mentioning)`, `ThenRefusedWith<TException>()` | a refusal, with its reason and the values it mentions |
| `ThenValidationFails(reason)` | a refusal of the validation kind |
| `ThenRefusedWithProblem(expected?)`, `ThenNotFound()` (`WolverineHttpSpec`) | a refusal of the problem details kind, and of the not found kind |
| `ThenNoEvents()`, `ThenNothingCaused()` | nothing was emitted |
| `ThenTheConsistencyBoundaryIs(expected)` | a boundary expectation |
| `ThenAConcurrentEventWouldConflict…`, `ThenAConcurrentEventWouldNotConflict…` | the event types that would and would not conflict, folded into the boundary expectation |
| `ThenMessageScheduled…`, `ThenMessagesScheduled(…)` | the message it names is caused as *scheduled* rather than sent |

A value reaches the body only when the specification writes it as a compile-time constant. `ThenRefusedWith("Email
already in use", "joe@example.com")` carries its reason and the address; a reason held in a variable leaves the
refusal stated with no reason, and an `EventTagQuery` built in the test leaves the boundary stated without its
query. The one exception is a time step: a `TimeSpan` is never a constant, so the body carries the argument as the
test wrote it, `TimeSpan.FromDays(14)` or `5.Minutes()`. `WhenActing` and `WhenTracked` run a lambda and leave the
act unsaid. `ThenNotEmitted<T>` and `ThenCommandRefused()` state nothing.

The last act is the specification's. When that is a time step or `WhenScheduledMessagesAreExecuted`, the message
received before it arranged the specification and is no longer the slice's command, so bind such a specification to
the slice it is about, as the [saga samples](https://github.com/JasperFx/CritterStackSamples/tree/main/EventSourcedSagas)
do for a timeout:

```csharp
[BobcatSpec(typeof(PaymentTimeout))]
public async Task an_unpaid_fulfillment_is_cancelled_when_its_payment_times_out()
{
    await WhenReceived(new StartOrderFulfillment(OrderFulfillmentId, CustomerId, 100m));
    await WhenScheduledMessagesAreExecuted();
    // ...
}
```

Like the roles, both attributes are read off the method a test calls: an `override` inherits them, and a method that
hides or forwards to a vocabulary step has to re-declare them, or the step drops out of the body.

### Your own acts {#your-own-acts}

A store-only scenario has no HTTP or message act of its own, and an application often wants its own spelling of one.
Write it on your base spec class, run it through `WhenActing`, and **re-declare the attributes**: the generator reads
them off the method a test calls, never off what that method's body calls. From the
[BankAccountES sample](https://github.com/JasperFx/wolverine/tree/main/src/Samples/Bobcat/BankAccountES):

```cs
[EventModelRole(SliceRole.Command, nameof(command))]
[EventModelTrigger(ActTrigger.Http, Route = nameof(route), HttpMethod = "POST")]
public Task WhenPosted(object command, string route, params object[] routeValues)
    => send("POST", command, route, routeValues);
```

```cs
[EventModelRole(SliceRole.Command, nameof(message))]
[EventModelTrigger(ActTrigger.MessageHandler)]
public Task WhenReceived(object message)
    => WhenActing($"{message.GetType().Name} is received",
        services => services.GetRequiredService<IMessageBus>().InvokeAsync(message));
```

An act can also address an endpoint by its route name: `[WolverinePut("/api/clients/{clientId}", RouteName =
"UpdateClient")]` on the endpoint, and `[EventModelTrigger(ActTrigger.Http, RouteName = nameof(routeName))]` on the
act. The generator resolves a constant route name to the endpoint's template at compile time. It also matches an
interpolated route against the endpoints' templates. See
[The act's route](https://bobcat.jasperfx.net/marker-steps#act-route). The route name is stamped as
`TriggerOrigin.HttpRouteName`.

## Checking spec identities against the model {#spec-identity-audit}

Nothing checks a specification's identity (`{Feature}/{Scenario}`) against the design on its own. A projected spec
added under a scenario name the model did not declare produces a green suite, a clean build, no diagnostic, and no
warning, and a check on slice names alone would pass it too, since the spec is bound to a real slice.
`SpecIdentityAudit` (namespace `Bobcat`, in `WolverineFx.Bobcat` because it reads the generated JasperFx descriptor)
is the join between the identities your compiled specs declare and the ones your design-time Event Model declares.

It is not a build diagnostic: the generator holds the compiled identities but not the design model. The spec
assembly's **own test run** is where both can be loaded, so the whole thing is one assertion. Here the design is an
`EventModelDefinition` whose slices name the scenarios they expect with
`LinksToSpecification("{Feature}/{Scenario}")`:

```csharp
[Fact]
public void the_model_and_the_specs_declare_the_same_scenarios()
{
    var builder = new EventModelBuilder();
    new BookingModel().Configure(builder);   // your EventModelDefinition
    var design = builder.Build("Booking");

    var audit = SpecIdentityAudit.Compare(design, typeof(BookingAppointments).Assembly);

    audit.Drifted.ShouldBeFalse(audit.Report());
}
```

It compares `EventModelDescriptor`s, so any design-time source works: a hand-written definition as above, or an
imported eventmodelers.ai board through `Bobcat.EventModel`'s `ImportedModelMapper.ToDescriptor`. Three findings make
`Drifted` true:

- **Orphans**: a test identity the model does not declare. The canvas shows a specification for something nobody
  designed.
- **Holes**: a model scenario no test covers. The design declares behaviour nothing verifies.
- **Misbound**: an identity both sides declare, on *different slices*. The spec points at the wrong behaviour; both
  slice names are real, which is why no slice-name check can see it.

Two things are reported and are deliberately **not** drift. **Pending**: the identity joins, and the specification
is a pending one (`[BobcatSpec(…, Pending = true)]`). **Excused**: identities you named, each with a reason, because
"deliberately not a spec" is a claim someone should have to make out loud:

```csharp
var audit = SpecIdentityAudit.Compare(design, new Dictionary<string, string>
{
    ["BookingAppointments/Counters never go negative"] = "chapter-wide invariant, bound to no slice"
}, typeof(BookingAppointments).Assembly);
```

`Report()` is one line per finding, and a single summary line when there is nothing to say:

```
Spec identities: 41 matched, 1 orphaned, 0 uncovered, 0 misbound.

Orphans — a test declares this identity and the model does not:
  BookingAppointments/An appointment that does not exist is 404  (bound to slice ConfirmAppointment)
```

**Auditing against nothing is refused.** `Compare(design, assembly)` throws when no assembly you passed has a
generated Event Model source. The generator emits one only for an assembly whose specs declare slices, so the usual
causes are naming the wrong assembly or having no `[BobcatSpec]`, `[BobcatTheory]` or `[BobcatSlice]` binding
anywhere. Reporting every declared scenario as uncovered would be a confident lie. How identities are derived is
covered in [Spec Identities](https://bobcat.jasperfx.net/spec-identities).

## Cold hosts and brokers {#cold-hosts-and-brokers}

**Handler warm-up is automatic.** Under Wolverine's default `TypeLoadMode.Dynamic` a handler compiles the first time a
message reaches it, which on a cold host lands *inside* the first act's tracked window. Every act warms the host
first: by default (`HandlerWarmUp.Automatic = AutomaticWarmUp.PrimeCompiler`) it compiles one chain, which pays the
one-time cost of starting the compiler. `AutomaticWarmUp.AllHandlers` compiles every chain, and
`host.WarmUpHandlers()` does that up front, before any specification, so no scenario's timing includes codegen. A
chain that can't compile is reported in one `HandlerWarmUpException`.

Wolverine.HTTP routes are not covered by that. Wolverine owns that switch:
`app.MapWolverineEndpoints(opts => opts.WarmUpRoutes = RouteWarmup.Eager)`.

**A broker is not reset with the store.** Messages a scenario cascaded to a real broker survive a store reset and
arrive inside the *next* scenario, failing it with an id that belongs to one that already passed.
`host.DrainTransportsAsync()` purges every broker queue the application declares; call it wherever your suite
already resets the store. It isn't automatic, because purging a broker someone else is watching is destructive.

An application that embeds CritterWatch has an envelope in flight for the life of the host, which keeps every
tracked session, and so every act, from finishing. See
[Ignoring traffic in every session on a host](/guide/testing#ignoring-traffic-in-every-session-on-a-host).

## Environment and container checks {#container-checks}

When a suite runs under Bobcat's supervisor (`Bobcat.Supervisor`), the environment is checked **once, before any
worker is launched**: not even the discovery worker starts until every check has run. The checks are JasperFx's, not
a Bobcat interface, and the contract is the same everywhere: a check that throws has failed.
`AddContainerChecks` (namespace `Bobcat`, in `WolverineFx.Bobcat`) adds every check the host's container knows about
as one preflight check, by delegating to JasperFx's own `EnvironmentChecker.ExecuteAllEnvironmentChecks`:

```csharp
var supervisor = new Supervisor(new MtpWorkerFactory(path));

// An ad hoc check
supervisor.Preflight.Add("Postgres is reachable", async token =>
{
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(token);
});

// Everything a container knows about: ISystemPart.AssertEnvironmentAsync,
// IStatefulResource.Check and registered IHealthChecks, through JasperFx's EnvironmentChecker
supervisor.Preflight.AddContainerChecks("the application", host.Services);
```

The container check fails with JasperFx's `EnvironmentCheckException`, whose message lists every failure, and that
message is what the preflight reports. `AddContainerChecks` was a method on `Preflight` itself until Bobcat
1.0.0-rc.2 dropped its JasperFx dependency; it is an extension method from `WolverineFx.Bobcat` now, so a call site
reads exactly as it did, with `using Bobcat;` and a reference to `WolverineFx.Bobcat`.

Every check runs, even after one fails, so one preflight reports everything that is wrong. A failed check aborts the
run: no worker is launched, no test runs, `SupervisorResults.AbortReason` lists each failed check, and the exit code is
**2** (an aborted run), not **1** (test failures). An in-process `dotnet test` run has no preflight, so a missing broker
or database shows up as every test that touches it failing with its own connection error. What the supervisor does
with the rest of the run is in
[Parallel-Ready Suites](https://bobcat.jasperfx.net/parallel-ready-suites).

## What the stores held when a soak failed <Badge type="tip" text="7.5" /> {#soak-captures}

`bobcat soak` repeats a specification to find out how often it fails. By the time you read "3 of 100 failed", the
store has moved on. `CaptureSoakFailures()` writes down what the application's stores held at the moment each attempt
failed, before the next attempt starts. Call it once for each host, where the suite starts it:

<!-- snippet: sample_bobcat_capture_soak_failures -->
<a id='snippet-sample_bobcat_capture_soak_failures'></a>
```cs
public async ValueTask InitializeAsync()
{
    await BeforeStartAsync();

    Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
        .UseWolverine(configure)
        .StartAsync();

    // When a specification fails in `bobcat soak`, write down what this host's stores held.
    // In an ordinary run this does nothing
    Host.CaptureSoakFailures();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Bobcat/Wolverine.Bobcat.Tests/SoakCaptureSpecs/Parcels.cs#L92-L105' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bobcat_capture_soak_failures' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It registers a [Bobcat soak capture](https://bobcat.jasperfx.net/bobcat-tool#soak-captures), so it needs Bobcat 1.7.0,
the `bobcat` tool included. **Outside a soak it does nothing at all**: it registers nothing, reads nothing and keeps no
reference to the host.

A failed attempt gets up to three JSON files for each host, named after the service, beside the soak's ledger or
wherever [`--captures`](https://bobcat.jasperfx.net/bobcat-tool#soak-captures) says:

| File | What is in it |
|---|---|
| `{service}.event-stores.json` | for each event store: every database's highest event sequence, each projection's and subscription's progress and how far behind it is (one that never ran included), how many events a projection dead-lettered, the streams the attempt touched with their newest 100 events, and the store's newest 100 events. Then the documents and sagas the attempt touched, and whether each one exists |
| `{service}.messages.json` | for each message store: the counts, the message types in it, the incoming, outgoing and scheduled envelopes (200 of each at most) and the 50 newest dead letters. The envelopes the attempt's own acts sent come first, marked `fromTheAct` |
| `{service}.nodes.json` | this node's number, mode and running agents, every node in storage with its last health check and the agents assigned to it, agent restrictions, and the 50 newest node records |

It reads Marten, Polecat and Fisher through JasperFx.Events, and Wolverine's message storage through its own
`IMessageStore`, so it needs no package you don't already have. A host with no event store, or no message storage, gets
no file for it, except that sagas the attempt touched are listed in the first file wherever they are kept.

*Touched* means what the specification's own steps named or did: the streams it arranged, read, or appended to, and the
documents and sagas it stored or asked for by id. A test that uses none of these steps gets the newest events instead,
and the file says so. The stores are read when the attempt has failed, not when the step ran, so a document that came
a moment too late for `ThenReadModel` may be there in the capture.

**It cannot fail or hang the soak.** Each read has a few seconds. A read that fails is a line under `problems`, and a
store that does not answer is not asked again. A file that would be over
[Bobcat's caps](https://bobcat.jasperfx.net/bobcat-tool#soak-captures) loses its oldest rows until it fits, and
`leftOut` says how many of what are missing. If a whole file had to be left out, `left-out.json` names it.

::: warning
Reading a store can create it. If the store creates its schema on demand (`AutoCreate.CreateOrUpdate` in Marten, for
example), a capture that asks for a missing table may create an empty one, as any other read would.
:::

A host that has already been stopped can't be read. If a test starts and stops a host of its own, that host is gone by
the time the attempt is over, so capture from a host that a fixture keeps running.

### What a capture never holds {#soak-capture-privacy}

A capture may end up as a CI artifact that many people can open, so by default the files hold ids, type names, versions,
times, statuses and counts, and none of the values your application wrote:

- never a message body, and never the *value* of an envelope's or an event's header, only the header names
- no event data, no document, and no tag values
- a dead letter's exception type, without its message. The text of a read that failed is written only when the database
  driver, the network or a timeout raised it
- never a connection string, a password, a token or an authorization header. Every string is checked for these last of
  all, wherever it came from

Two things to know before you upload one. **Identifiers are written as they are**: if your stream keys, saga ids or
tenant ids are personal data, such as an e-mail address, they are in the files, and so are server and database names.
And Bobcat's own `capture.json`, beside these files, holds the specification's failure message, which quotes the values
that were compared.

When you need the values, and the captures stay with people who may see them, ask for them:

```cs
Host.CaptureSoakFailures(includeData: true);
```

This adds the data of the events, the documents, tag values and dead-letter exception messages. A member marked
`[JasperFx.Pii]`, on the property, the field or the record's parameter, is written as `***`, and so is one named like a
credential (`Password`, `ApiKey`, `AccessToken`). Message bodies and header values are still never written. Only what is
marked is masked: personal data in an unmarked member, or quoted in an exception message, is written.

## Without Wolverine: the store-only vocabulary {#store-only}

`CritterStackScenario` and `CritterStackSpec`, in `Bobcat.CritterStack`, are the store-only Given/When/Then
vocabulary: arrange events and read models, act through your application's own services, and assert what the act
appended, what the aggregates and read models became, and how the act was refused. **No message bus is involved** in
these steps. Plenty of applications use Marten, Polecat or Fisher without Wolverine, and this is the vocabulary for
them, though `WolverineFx.Bobcat` still brings Wolverine with it as a package dependency.

**There is no `Bobcat.Marten` package, and you do not need one.** The vocabulary reaches an event or document store
through the **JasperFx.Events** abstractions, which Marten, Polecat and Fisher all register, so the same specification
runs against any of them and nothing in your test project has to name Marten at all.

```csharp
using Bobcat;
using Bobcat.CritterStack;
using Microsoft.Extensions.DependencyInjection;

[BobcatFeature("Wallets")]
public class crediting_a_wallet(AppFixture app) : CritterStackSpec(app.Host)
{
    [Fact]
    public async Task a_credit_is_recorded()
    {
        var id = Guid.NewGuid();
        await GivenEvents<Wallet>(id, new WalletOpened(id, "Ann"));

        await WhenActing("the wallet is credited",
            services => services.GetRequiredService<Wallets>().Credit(id, 10));

        ThenEvents(Specify<WalletCredited>().With(x => x.Amount, 10m));
        await ThenAggregate<Wallet>(id, Specify<Wallet>().With(x => x.Balance, 10m));
    }
}
```

The constructors take an `IHost`, or an `IServiceProvider` for a test that has a container and no host (then `Host`
throws, and every step reads `Services`), plus an optional `storeName` naming the default store of an application with
several. An application with one main store and ancillary ones needs no `storeName`: the main store is the default
([Several event stores](#several-event-stores)). Don't want a base class? `new CritterStackScenario(host)` is the
same vocabulary as an object, and `CritterStackSpec` only delegates to one.

**Your application configures its store however it already does.** The spec project boots it (in an xUnit assembly or
collection fixture, say) and Bobcat finds the store in the container. Changing `Program.cs` from Marten to Fisher is
the only change it takes to run the same specifications against the other store; the
[BankAccountES sample](https://github.com/JasperFx/wolverine/tree/main/src/Samples/Bobcat/BankAccountES) runs its
specifications on both.

Everything on this page that isn't marked as a Wolverine or HTTP act, a message step, a boundary step or
`ThenEventuallyCaused` is `CritterStackSpec`'s:

| | |
|---|---|
| [Arrange](#arrange) | `GivenEvents`, `GivenContext`, `GivenNoEventsFor`, `GivenEventsOn`, `GivenReadModel`, the clock steps |
| [Act](#act) | `WhenActing`, `WhenActingOn` |
| [Events](#assert-events) | `ThenEvents`, `ThenEventsInAnyOrder`, `ThenEmitted`, `ThenNotEmitted`, `ThenNoEvents`, `ThenCaused`, `ThenNeverCaused`, `ThenNothingCaused`, `ThenEventsOn`, `ThenStreamIsStarted`, `ThenStreamIsStartedWithEvents` |
| [Aggregates, documents and read models](#assert-aggregates-documents-and-read-models) | `ThenAggregate`, `ThenDocument`, `ThenReadModel`, `ThenNoReadModel`, `ThenSingleReadModel`, `ThenSingleDocument`, `ThenDocuments`, `TheDocuments`, `Verify`, `ThenMatches` |
| [Refusals](#assert-refusals) | `ThenValidationFails`, `ThenRefusedWith`, `ThenCommandRefused`, `ThenTheActSucceeded` |
| [DCB models](#dynamic-consistency-boundaries) | `ThenEventsOn(EventTagQuery, …)`, `TheDcbModel`, `ThenDcbModel` |

Every step that reads a projection waits for the async daemons first, up to `ProjectionTimeout`: **20 seconds** by
default, which is what a cold daemon on a loaded CI runner needs. A wait that runs out is an error, a
`ProjectionCatchUpTimeoutException` naming the projections that were behind and what was being read, never a failed
spec ([details](#assert-aggregates-documents-and-read-models)).

### The store-only act {#the-store-only-act}

`WhenActing(description, act)` runs any act an application performs (a domain service, an endpoint called
in-process, a background job run by hand), handed a fresh service scope. What it appended is read back from the
store afterwards: the act takes the store's high-water mark before it runs, reads every event appended since, and
keeps the ones on the specification's own streams: those its Givens arranged, `WhenActingOn` addressed, or one of
its acts wrote to or started. The rest are `LastAct.ForeignEvents`. An exception it throws is captured, not rethrown,
so a refusal can be asserted with `ThenValidationFails` or `ThenRefusedWith`.

**An act that times out is the one exception: its own When step goes red.** When what the act threw is, or wraps, a
`TimeoutException`, the When step reads `error` with an `ActTimedOutException` (`The act timed out: …`, the timeout as
its inner exception), so the report starts at the act instead of at the Then steps that found nothing to judge. The
scenario still carries on, `LastAct.Error` still holds what the act threw, and the Then steps still say "The act
failed". Every other exception leaves the When green, because a refusal that throws is exactly what a Then step
asserts. A scenario deriving from `CritterStackScenario` (a tracked session's) gets this for free, since its act sets
`LastAct` with its When step open, and overrides `actTimeoutHint` to add a sentence on what to raise.

Two consequences of reading by sequence, worth designing around:

- **Whole-store assertions on a store-only act need serial execution on a shared store, or a store or tenant per
  test. For real parallelism, use `WolverineScenario`.** Attribution by stream drops what another test appends to
  *its* streams, but a stream another test *starts* while the act runs looks exactly like one the act started, and
  still counts. A whole-store step (`ThenEvents`, `ThenNoEvents`, `ThenStreamIsStartedWithEvents`, …) that fails while
  foreign events were seen says "cross-talk suspected" in its message; a passing one says nothing. The BankAccountES
  sample runs serially, with `[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]`. A
  `WolverineScenario` reads its act from Wolverine's tracked session, which knows exactly what the act committed.
- **The act's events are read back with their Dynamic Consistency Boundary tags** <Badge type="tip" text="7.0" />, so
  `ThenEventsOn(EventTagQuery, …)` and a `.Tagged(…)` expectation judge a store-only act as they judge one through
  the bus, and an event carrying a tag value the specification arranged counts as its own on any stream. A store
  built against a JasperFx older than 3.20 returns no tags, and then a step that judges tags fails and says why,
  rather than reporting every tagged event missing.

When an act's events can't be attributed that way at all (several writers, or a stream someone else also appends
to), name the stream and the version instead, with `TheStreamVersion` and `ThenEventsOn<T>(id, afterVersion, …)`, or
`WhenActingOn<T>` for the whole paragraph in one call. See
[A named stream from a named version](#a-named-stream-from-a-named-version).

A Wolverine application usually wants to act through the bus or over HTTP instead. Derive from `WolverineSpec`, or
write your own act on a base spec class the way BankAccountES does; see [Your own acts](#your-own-acts).

## Several event stores {#several-event-stores}

An application with an ancillary store (Marten's `AddMartenStore<IInvoicingStore>()`, Polecat's
`AddPolecatStore<T>()`, Fisher's `AddFisherStore<T>()`) is specified in one scenario, whichever store a step is
about.

**Each step goes to the store that owns its types.** Bobcat reads what each store registers through the same
JasperFx abstractions it reads everything else through: the aggregate and document types of its projections, the
events they apply and the event types it has registered, its DCB tag types (`IEventStore.TryCreateUsage`), and its
document mappings (`IDocumentStoreUsageSource.TryCreateUsage`). `GivenEvents<Invoice>`, `ThenAggregate<Invoice>` and
`ThenDocument<InvoiceSummary>` go to the store that registers `Invoice` and `InvoiceSummary`; a Given with no
aggregate type goes where its events are registered; `TheDcbModel<T>` goes by `T`, then by the query's event and tag
types.

- **One store claims the type:** that store.
- **None, or several:** the default store (the constructor's `storeName`, else the only store, else the one main
  store) when it can take it: it is among the claimants, or nobody claims the type.
- **Otherwise** the step throws a `SpecCriticalException` listing the stores that claim the type and telling you to
  name one. A stream addressed by its id alone (`TheStreamVersion(id)`) has no type, so it is read from the default
  store.

**The main store is the default.** With no `storeName`, a host whose stores include exactly one *main* store (the one
`AddMarten`, `AddPolecat` or `AddFisher` registered, beside any number of `AddMartenStore<T>()`-style ancillary ones)
uses that store as the default, for `EventStore`, for `services.EventStore()` and for every step that falls back to
the default. That is what makes an application that embeds CritterWatch (`opts.AddCritterWatchEmbedded(...)`, which
registers the console's own ancillary store) specifiable unchanged. Bobcat tells a main store from an ancillary one
by its registration, not its name: a main store is the instance its product's `IDocumentStore` service resolves to,
while an ancillary store is registered under its marker interface only. With no main store, or more than one (say
`AddMarten` and `AddFisher` in one host), there is no default: name it with `storeName`, or address each step with
`In<TStore>()` / `In("name")`.

The default store is the scenario's (and `CritterStackSpec`'s) `EventStore` property. It was called `Store` before
Bobcat 1.0, and was renamed because a spec base class with its own `Store` (a Polecat or Marten `IDocumentStore`, say)
hid it with nothing louder than warning CS0108, so the spec read the wrong store.

What a store registers is read once per scenario. Stores register some types lazily (an event type the first time it
is appended, a document type the first time it is stored or loaded), so a type you only ever store by hand is claimed
by nobody until something has stored it.

**Name a store when the type doesn't say.** `In<TStore>()` addresses the store registered under a marker interface,
and `In("name")` the store whose `IEventStore.Identity` name matches, ignoring case (`"main"` for Marten's primary
store; an ancillary store is named after its marker type, `"iinvoicingstore"`). Each returns a view with the same
Given and Then steps, pinned to that store. The view shares the scenario's specification: what it arranges is the
scenario's, an act through it is the scenario's act, and its steps render in the same specification.
`CritterStackSpec` has `In` too, and on a `WolverineSpec` or `WolverineHttpSpec` the view is still a
`WolverineScenario` or `WolverineHttpScenario`, so the message and boundary steps work on it.

```csharp
await GivenEvents<Wallet>(wallet, new WalletOpened(wallet, "Ann"));          // the main store registers Wallet
await GivenEventsOn<Invoice>(invoice, new InvoiceRaised(invoice, 40m));      // IInvoicingStore registers Invoice
await In<IInvoicingStore>().GivenReadModel<SharedNote>(note);                // both register SharedNote

await WhenActing("the invoice is paid from the wallet", services => /* ... */);

ThenEventsInAnyOrder(new WalletDebited(wallet, 40m), new InvoicePaid(invoice));
await ThenAggregate<Invoice>(invoice, Specify<Invoice>().With(x => x.Paid, true));
```

**An act is observed on every store.** The act takes a high-water mark on each store, reads back what each one
gained, and attributes each store's events to the specification as a single-store act does. `LastAct` lists them store
by store (sequences belong to a store, so there is no order across stores), and `LastAct.StoreOf(e)` says which store
an event came from. A failing whole-store step adds an "Appended by store -- 'main': …; 'iinvoicingstore': …" line.
In a `WolverineScenario`, a store the tracked session heard commit is read from the session; only a store it heard
nothing from is read back from its high-water mark.

**Waits cover the stores the specification involves.** `AfterAsyncDaemonsCatchUpAsync` waits on the default store and
on every store the specification touched (a step went to it, a view was pinned to it, or an act appended the
specification's events there), so a store it never involves, such as CritterWatch's, whose daemon may never catch up
in a test host, cannot hold it up or time it out. With no default store it waits on every store. A view waits on its
own store, and a read waits on the store it reads.

A host with one store behaves exactly as before. Nothing is read about what it registers.

## One tenant of a multi-tenanted store {#one-tenant-of-a-multi-tenanted-store}

On a store with conjoined tenancy, or one that spreads its tenants over several databases, the Givens and Thens use
the store's default session unless told otherwise: the arranged events land in the default tenant, and
`ThenAggregate` reads a stream the tenant's act never wrote. `ForTenant("id")` is a view that arranges and reads as
one tenant:

```csharp
await ForTenant("58123462").GivenEvents<ProvidedCare>(id, imported);
await WhenReceived(new IgnoreInflux(id), options: new DeliveryOptions { TenantId = "58123462" });
ThenEvents(new InfluxIgnored(userId));
await ForTenant("58123462").ThenAggregate<ProvidedCare>(id, Specify<ProvidedCare>().With(x => x.Ignored, true));
```

- **What the view covers:** every Given (`GivenEvents`, `GivenContext`, `GivenEventsOn`, `GivenReadModel`) appends or
  stores as the tenant, and every Then that reads the store (`ThenAggregate`, `TheAggregate`, `ThenEventsOn`,
  `ThenStreamIsStarted`, `ThenReadModel`/`ThenDocument`, `ThenNoReadModel`, `ThenSingleReadModel`, `TheDcbModel`)
  reads as the tenant. A read's projection wait, and the view's `AfterAsyncDaemonsCatchUpAsync()`, wait on the
  tenant's database. Its steps render with `for tenant "58123462"` on the end.
- **Which database:** the store's own answer (`IEventStore.FindDatabaseForTenantAsync`), else Marten's
  `Storage.FindOrCreateDatabase(tenantId)`, else the store's only database. A store with several databases that can
  name none of them for the tenant is refused with a message naming the tenant, never guessed at.
- **The act is not the view's.** An act through the view is the specification's act, so send it for the tenant the
  way the application takes one (`DeliveryOptions { TenantId = … }`, a claim on the request). `ThenEvents` judges what
  the act saw. A store-only `WhenActing` reads its events back from the default session, so on a conjoined store judge
  a tenant's act with the view's `ThenEventsOn` or `ThenAggregate`.
- **Views compose.** `In<IInvoicingStore>().ForTenant("red")` and `ForTenant("red").In<IInvoicingStore>()` are the
  same view: one store, one tenant. `TenantId` says which tenant a view is for. `CritterStackSpec` has `ForTenant` too.

For a step of your own: `EventStores.FetchStreamAsync`, `AggregateStreamAsync<T>`, `FetchLatestAsync<T>` and
`AggregateByTagsAsync<T>`, and `DocumentStores.StoreAllAsync`, each have an overload taking a `tenantId` (null is the
default session), and `EventStores.OpenTenantSessionAsync(store, tenantId)` /
`DocumentStores.TenantSessionAsync(store, tenantId)` open the tenant's session on its database, to append or load
through.

## Below the vocabulary {#below-the-vocabulary}

The store helpers the vocabulary is built from are public, in `Bobcat.CritterStack`, and all of them are
store-agnostic:

| | |
|---|---|
| `services.EventStore(storeName?)` / `services.EventStores()` | the registered store: the only one, the one named, or the one main store among several |
| `services.MainEventStores()` / `services.IsMainEventStore(store)` | the stores registered as an application's main store (`AddMarten`, `AddPolecat`, `AddFisher`), not under a marker interface |
| `host.ResetEventStoresAsync()` | empty **every** store the host registers: documents *and* event streams. The snapshots are documents, the events that produced them are not, and deleting one half leaves the other. Every async daemon is paused around the delete and resumed after it, as Marten's own `ResetAllMartenDataAsync` does, so a running daemon never sees its store emptied under it |
| `host.CaptureSoakFailures()` <Badge type="tip" text="7.5" /> | write what the host's stores held when a specification fails in a soak; see [What the stores held when a soak failed](#soak-captures) |
| `host.ClearStatefulResourcesAsync()` | clear every JasperFx `IStatefulResource` the host registers, such as Wolverine's envelope storage |
| `services.ProjectionCoordinators()` | every projection coordinator the host runs, an ancillary store's included: what the reset pauses |
| `host.WaitForNonStaleProjectionsAsync(…)` | wait for the async daemon rather than sleeping |
| `EventStores.FetchStreamAsync` / `AggregateStreamAsync<T>` / `FetchLatestAsync<T>` | a stream's events, the aggregate rebuilt from them, the latest projected snapshot |
| `EventStores.QueryEventsSinceAsync` / `HighWaterSequenceAsync` | the store's tail |
| `EventStores.ProjectionProgressAsync` | per-shard progress, for when a wait times out |
| `EventStores.DiagnoseCatchUpTimeoutAsync(store, wait, timeout, e, readType?, id?)` | turn your own wait's `TimeoutException` (`WaitForNonStaleProjectionDataAsync`, a daemon's `WaitForNonStaleData`, a shard-state wait) into the `ProjectionCatchUpTimeoutException` the vocabulary throws, naming the shards that were behind: `catch (TimeoutException e) { throw await EventStores.DiagnoseCatchUpTimeoutAsync(store, "the daemon has caught up", timeout, e); }` |
| `DocumentStores.LoadAsync` / `StoreAllAsync` | documents by type |
| `EventStoreAuthoring.AppendAsync` | append arranged history |

In `'shard' at N of M`, M is the highest event sequence number, which `DeleteAllEventDataAsync` does not reset, so it
can be far above the events the spec appended.

### Why there is no Bobcat.Marten package {#why-there-is-no-package}

`Bobcat.Marten` existed and was deleted, so that support could be rebuilt from what applications turn out to need
rather than from what an abstraction seemed like it should offer. It never came back. Seven of nine sample suites had
hand-written a Marten-specific reset (`DeleteAllDocumentsAsync` plus `DeleteAllEventDataAsync`) that Bobcat already
shipped store-agnostically. Swapping it for `host.ResetEventStoresAsync()` left every sample scenario passing and took
`using Marten` out of every spec project.

## See also {#see-also}

- [Bobcat](https://bobcat.jasperfx.net): writing specifications, running them, and the `bobcat` tool
- [Writing Specifications](https://bobcat.jasperfx.net/marker-steps): step helpers, `SpecAssert`, tables, and slice binding
- [Test Automation Support](/guide/testing): Wolverine's tracked sessions, which every act here runs through
- [Event Modeling with the Critter Stack](/tutorials/event-modeling): from a board to generated specifications
