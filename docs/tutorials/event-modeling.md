# Event Modeling with the Critter Stack

::: info
This is the one place where the whole Event Modeling workflow across the "Critter Stack" is written down end to end.
Each tool in the stack still has its own reference pages for its own API surface, and this tutorial links out to those
pages rather than repeating them. If you're looking for every flag on a command, follow the links.
:::

Let's say your team just came out of an [Event Modeling](https://eventmodeling.org) workshop with a board full of
commands, events, read models and the little Given/When/Then examples under each slice. That board is genuinely
valuable, but if you've ever done this before, you know what usually happens next. The board goes on a wiki page,
the developers start building, and within a couple sprints the diagram and the code no longer agree with each other
and nobody can say exactly where.

The Critter Stack approach is to treat the Event Model as something you *execute* rather than a picture you keep
next to the code. In practice that means:

1. The model is declared in plain C#, right beside the code that implements it
2. The board's examples become executable specifications that are red until the behavior exists
3. Wolverine writes the handler skeletons for every slice that doesn't have code yet
4. Wolverine reads the model back out of your real handlers, endpoints and projections, so any drift between what
   was designed and what was built shows up as an open question instead of going unnoticed

This tutorial walks through that whole loop in order, using one running example all the way through.

Two articles cover this in shorter form: [describe-event-model: your code as an Event Model](https://jasperfx.net/news/describe-event-model) and [From an Event Model board to running specs](https://jasperfx.net/news/event-model-board-to-running-specs).

The live stream below is a loose demonstration of the same tools, recorded in October 2026 while some were still in development:

@[youtube](cGLAy2BS5kQ)

## The Pieces

Event Modeling support cuts across most of the Critter Stack, so it's worth knowing up front which tool does what:

| Tool | What it contributes |
|------|---------------------|
| [JasperFx.Events](https://shared-libs.jasperfx.net/event-modeling/declaring) | `EventModelDefinition` and the fluent `EventModelBuilder` for declaring a model in code, including the rules and questions of Example Mapping and the `.Inferred()` marker on a guess, the provenance rules for merging several sources into one model, and the source generators |
| Wolverine | The model *derived* from your message handlers, HTTP endpoints and gRPC services, the `event-model`, `describe-event-model` and `scaffold` commands, the `write-specs` command (WolverineFx.Bobcat.EventModel) that writes a specification for every example on a board, and the `[Emits]` and `[SlicePattern]` attributes |
| Marten, Polecat and Fisher | A *derived* View slice for every projection registered in the event store, with no extra configuration |
| [Bobcat](https://bobcat.jasperfx.net) | The Bobcat.EventModel library behind the board import, the specification vocabulary (WolverineFx.Bobcat) that the generated specifications use to bind back to their slices, `bobcat vocabulary` to list the step helpers a spec project already has, and `bobcat ui` to draw the model with each slice's examples |
| [critterstack](https://github.com/JasperFx/critterstack) | `critterstack import-event-model` to turn a board into C# from any of the formats below, and a free command line tool that keeps a plan of the work with a `slice` node per slice of the model, each bound to the specifications that prove it, derives that plan from the model, and shows the progress, including your pull requests' GitHub CI. Version 1.0.0 is on NuGet |
| [CritterWatch](https://critterwatch.jasperfx.net/) | Renders the same Event Model live from a running service |

<!-- Jeremy to review: the critterstack row now says 1.0.0 is on NuGet (published 2026-12-11; was 1.0.0-alpha.1, GH-6417) -->

::: tip
Every one of these tools speaks the same `EventModelDescriptor` shape from JasperFx, so a model declared in code, one
derived from Wolverine, and one observed by CritterWatch can all be merged into a single picture.
:::

## The Running Example

Throughout this tutorial we'll use CritterCrush, a dog adoption and shelter application that grew out of a real Event
Modeling board. We're only going to work with two chapters of that board:

* **BookingAppointments** -- proposing, confirming, rescheduling, completing and cancelling appointments at the
  shelter. Home checks, foster handovers and surrender intakes all propose an appointment.
* **VolunteeringAndHomeChecks** -- people applying to volunteer, the shelter reviewing and approving those
  applications, and approved volunteers accepting and reporting on home checks.

On the board itself, the BookingAppointments chapter starts out looking like this in the
[emlang](https://eventmodelers.ai) export, with each `t`, `c`, `e` and `v` being a trigger, command, event and view, and
the examples under `tests`:

```yaml
BookingAppointments:
  steps:
  - c: System/Propose Home Check Appointment
    props:
      triggeredBy: VolunteeringAndHomeChecks (Accept Home Check Assignment)
  - e: System/Home Check Appointment Proposed
  - v: Shelter Staff/Appointments Queue
  - t: Shelter Staff/Confirm Appointment
  - c: Shelter Staff/Confirm Appointment
  - e: Shelter Staff/Appointment Confirmed
  # ...and several more
  tests:
    AppointmentConfirmed:
      given:
      - e: System/Home Check Appointment Proposed
      when:
      - c: Shelter Staff/Confirm Appointment
      then:
      - e: Shelter Staff/Appointment Confirmed
```

The application itself is a garden variety Wolverine + Marten application. The only thing about `Program` that matters
for this tutorial is that it uses `RunJasperFxCommands()` so that the command line tools in the rest of this page are
available, and that it names the service:

```csharp
builder.Host.UseWolverine(opts =>
{
    // This is also the name of the application's Event Model
    opts.ServiceName = "CritterCrush";
    opts.Policies.AutoApplyTransactions();
});

var app = builder.Build();
app.MapWolverineEndpoints();
return await app.RunJasperFxCommands(args);
```

## Declaring the Model in Code

Before we import anything, let's talk about what the model looks like in code, because that's where everything else
in this tutorial ends up. There is no YAML or JSON format to author anymore. You declare an Event Model by subclassing
`EventModelDefinition` from JasperFx.Events, and the usual pattern is one definition per chapter.

Here's the BookingAppointments chapter, trimmed down to a few slices:

```csharp
using JasperFx.Events.EventModeling;

namespace CritterCrush.BookingAppointments;

public class BookingAppointmentsModel : EventModelDefinition
{
    public override void Configure(EventModelBuilder model)
    {
        model.InChapter("BookingAppointments");

        // Every command slice opened after this decides against
        // the Appointment aggregate unless it says otherwise
        model.ForAggregate<Appointment>();

        // The system reacting to a home check assignment in the other chapter
        model.Automation("ProposeHomeCheckAppointment")
            .TriggeredBy("VolunteeringAndHomeChecks (Accept Home Check Assignment)", TriggerKind.MessageHandler)
            .Command<ProposeHomeCheckAppointment>()
            .StartsStream<Appointment>()
            .Emits<HomeCheckAppointmentProposed>();

        model.View<AppointmentsQueue>()
            .On<HomeCheckAppointmentProposed>()
            .On<FosterHandoverAppointmentProposed>()
            .On<SurrenderIntakeAppointmentProposed>();

        model.Command<ConfirmAppointment>()
            .TriggeredBy("Confirm Appointment", TriggerKind.Human)
            .Emits<AppointmentConfirmed>();

        model.Command<CancelAppointment>()
            .TriggeredBy("Cancel Appointment", TriggerKind.Human)
            .Emits<AppointmentCancelled>();
    }
}
```

Every type in there, `ConfirmAppointment`, `AppointmentConfirmed`, `Appointment` and so on, is a real C# type. In the
very beginning those are just field-less stubs like `public record AppointmentConfirmed;`, and that's perfectly fine.
A stub is something the compiler, your specifications and Wolverine's derived model all understand, and a typo in a
stub's name is a compile error rather than a mysterious second box on a diagram.

::: tip
Every role also accepts a plain name like `.Emits("AppointmentConfirmed")` for when you aren't ready to even stub a
type yet. Switch to a stub as soon as you can though.
:::

### Slices and Patterns

Each slice is opened with one of the pattern verbs on the builder:

* `Command<T>()` for a slice that changes state by appending events
* `Automation(name)` with `On<TEvent>()` for the system reacting to an event, or `Automation<TCommand>()` for a command
  fired by Wolverine's scheduled messages
* `View<T>()` for a read model that folds events
* `Translation(name)` for a slice whose other end is a system outside of yours

The type-first verbs name the slice exactly the way Wolverine names the slice it derives from your handler or HTTP
endpoint, so the declared slice and the derived slice line up on their own later. That's important, and we'll come
back to it at the end.

`InChapter()` and `InDomain()` on the builder are running defaults for every slice opened after them, and any single
slice can override either one.

### Deciding Against an Aggregate, or Starting a Stream

For command slices, the model needs to say *where* the decision is made, because that's very different code:

* `Against<T>()` says the slice decides against an existing aggregate's stream, which is going to turn into a
  `[WriteModel]` parameter in a Wolverine handler
* `StartsStream<T>()` says the slice starts a brand new stream, which is going to turn into a `StartStream` return value
* `StartsOrAppendsTo<T>()` (JasperFx 3.28, Wolverine 7.2) says the slice starts the stream when it does not exist yet
  and appends to it when it does, like a cart that begins with its first item. It turns into a nullable
  `[WriteModel] T?` parameter, and the creation events are appended only when there is no stream yet
* `NoAggregate()` says the slice deliberately decides against nothing
* `ForAggregate<T>()` on the builder sets a default aggregate for every *command* slice in that definition that
  doesn't use any of the above

A single command can also decide against more than one stream. In the VolunteeringAndHomeChecks chapter, accepting a
home check assignment has to look at both the home check and the volunteer's application:

```csharp
model.Command<AcceptHomeCheckAssignment>()
    .TriggeredBy("Home Check Assigned", TriggerKind.Human)
    .Against<HomeCheck>()
    .Against<VolunteerApplication>()
    .Emits<HomeCheckAssignmentAccepted>();
```

### Views

A View slice is projected by Marten, Polecat or Fisher, and the model can say how. `AsSingleStream()` is the default, and
it means one read model per stream. `AsMultiStream()` is one read model per identity that events from many streams are grouped into,
and `AsDcbModel()` folds the events a Dynamic Consistency Boundary tag query selects. Our appointments queue spans every
appointment at the shelter, so it's really a multi-stream projection:

```csharp
model.View<AppointmentsQueue>()
    .AsMultiStream()
    .On<HomeCheckAppointmentProposed>()
    .On<FosterHandoverAppointmentProposed>()
    .On<SurrenderIntakeAppointmentProposed>();
```

That doesn't change the picture of the model at all, but it does change what `wolverine scaffold` writes for you later.

### Dynamic Consistency Boundaries

Going back to `AcceptHomeCheckAssignment` for a second, CritterCrush decides that command against its two aggregates
with the `Against<HomeCheck>().Against<VolunteerApplication>()` declaration above, which becomes one write parameter
per stream in the handler (`[WriteAggregate]`, or `[WriteModel]` in the store-agnostic style), and that's what we'd
recommend here. If you'd rather enforce a rule like that across both streams with a
[Dynamic Consistency Boundary](/guide/durability/marten/event-sourcing#dynamic-consistency-boundary-dcb) instead of two
aggregates though, say so with `DcbModel<T>()`, which is just another name for `DeciderModel<T>()`:

```csharp
model.Command<AcceptHomeCheckAssignment>()
    .TriggeredBy("Home Check Assigned", TriggerKind.Human)
    .DcbModel<HomeCheckAssignment>()
    .Emits<HomeCheckAssignmentAccepted>();
```

To say which tags the boundary reads, and which of each tag's events, use `Decides<T>().ByTag<TTag>(...)` with
`.Of<...>()` after it <Badge type="tip" text="7.2" />. That's the narrowing the handler's `Load()` writes with
`AndEventsOfType<...>()`. `scaffold` writes it into `Load()`, and `describe-event-model` reports a hotspot when the
model's `Apply` methods fold a different set of events. See
[Which events a boundary reads](/guide/command-line#which-events-a-boundary-reads).


### Domains for Modular Monoliths

In a modular monolith, a module is a *domain*. The BookingAppointments chapter really belongs to a Scheduling module,
so we could say that once at the top of the definition:

```csharp
model.InDomain("Scheduling").InChapter("BookingAppointments");
```

You can also declare domains as policies, like `model.Domain("Scheduling").IncludesNamespace("CritterCrush.BookingAppointments")`,
or with `[Domain("Scheduling")]` directly on a handler or endpoint. Domain membership is *declared, never inferred*. Nothing
in the Critter Stack will guess a module from your namespaces or assembly names on its own. See
[One message, several modules](/guide/command-line#one-message-several-modules) for how Wolverine uses domains when the
same message is handled by more than one module.

### Rules and Questions <Badge type="tip" text="7.0" />

If your team does [Example Mapping](https://cucumber.io/blog/bdd/example-mapping-introduction/) on top of the board,
the middle layer of that map has a home on the slice too. The yellow card is the slice, each blue card is a `Rule()`,
the green cards are the specifications that claim a rule, and a red card is a `Question()` nobody can answer yet:

```csharp
model.Command<ConfirmAppointment>()
    .TriggeredBy("Confirm Appointment", TriggerKind.Human)
    .Emits<AppointmentConfirmed>()
    .Rule("Only a proposed appointment can be confirmed")
    .Rule("A cancelled appointment stays cancelled")
    .Question("Can a volunteer confirm their own home check?");
```

A specification claims the rule it is an example of by the rule's text, and the slice then knows which of its rules
have examples behind them and which don't. A rule with no example and an example claiming a rule the slice doesn't
declare are both reported as hotspots, a question is an open hotspot until somebody answers it and deletes the line,
and a slice that grows to five rules or more is flagged as a candidate to split. All of this needs JasperFx 3.19 or
later.

A board that states its rules gets them written by the import, and a Bobcat specification claims a rule from its
attribute, from Bobcat 1.2.3. [`describe-event-model`](#checking-the-model-against-the-code) lists each rule with the
specifications under it either way, and the Event Model canvas draws them as Example Mapping's cards.

### Delivery Guarantees and Ordering <Badge type="tip" text="7.2" />

<!-- Jeremy to review -->
A message that leaves a slice, published to another service or sent to a local queue, can be lost, delivered twice or
handled out of order, depending on how the endpoints it crosses are configured. The model can say which of those
your design can live with, per message type:

```csharp
model.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce).OrderedBy(x => x.CartId);
model.Message<PriceChanged>().Delivery(DeliveryGuarantee.FireAndForget);
```

A guarantee is a promise about failure, what happens to the message when a process crashes, a broker drops a
connection or a handler throws, and each stronger one costs more. Declare the weakest one the design can live with. A
guarantee is a floor, the least the design needs, so a configuration that delivers more still keeps it, with one
exception, `AtMostOnce`, below:

- **`FireAndForget`**: the message may be lost on a crash or a broker failure, and is never retried. For telemetry,
  cache invalidation and notifications whose loss is harmless.
- **`AtMostOnce`**: never handled twice, but it may be lost: no redelivery, no retries. For a side effect that must not
  repeat, where a duplicate is worse than a miss, such as charging a card through a payment API that isn't idempotent.
- **`AtLeastOnce`**: never lost once the transaction that sends it commits, but it may be handled more than once, after
  a crash or by a retry. The handler must be idempotent.
- **`EffectivelyOnce`**: `AtLeastOnce` plus explicit de-duplication, so a duplicate has no effect. This is **not**
  exactly-once delivery: the message can still arrive twice, and the second copy is recognised and skipped.

The orderings are `Unordered` (the default: in parallel), `Sequential()` (one at a time, at the cost of all
parallelism: a slow or failing message holds up every message behind it) and `OrderedBy(key)` (in order per key, in
parallel across keys, usually what a design means by "in order"). The JasperFx documentation explains each value, when
to choose it and how the model compares it with the code in
[Delivery and Ordering of Messages](https://shared-libs.jasperfx.net/event-modeling/declaring.html#delivery-and-ordering-of-messages).

Each guarantee asks something of both ends of the trip. In Wolverine terms:

| Guarantee | Sender | Listener | Also |
| --- | --- | --- | --- |
| `FireAndForget` | anything | anything | every configuration keeps it; buffered endpoints (`BufferedInMemory()`, the default for most endpoints and local queues) are the cheapest, fine for a price ticker |
| `AtMostOnce` | inline (`SendInline()`), with no sending failure rule that retries | buffered, which acknowledges on receipt, or inline where nothing redelivers to it; never the durable inbox, and not an inline or native-ack listener on a broker that redelivers | no error policy that retries or requeues; a message may be lost, never handled twice |
| `AtLeastOnce` | the durable outbox (`UseDurableOutbox()`) with message persistence | the durable inbox (`UseDurableInbox()`), or `ProcessInline()` or native acks on a broker that redelivers what isn't acknowledged | a message may be handled twice, so write the handler to be idempotent |
| `EffectivelyOnce` | the durable outbox | as for `AtLeastOnce`, and `[Deduplicated]` on the handler or `opts.Policies.RequireDeduplicationId(...)` | at least once, with the second delivery recognised by a business id and skipped |

`AtMostOnce` is the exception to the floor rule. It promises that the message is never handled twice, and every stronger
guarantee gets its strength by redelivering, so a declared `AtMostOnce` on a durable route disagrees. A declared
`FireAndForget` on a durable route does not; `describe-event-model` still shows that the route delivers more.

An inline or native-ack listener acknowledges a message only once the handler is done. On a broker that delivers again
what isn't acknowledged (Kafka, RabbitMQ, Azure Service Bus, Amazon SQS, NATS JetStream, Pulsar, GCP Pub/Sub, and Redis
Streams with auto-claim), a crash loses nothing, because the broker still has the message: on the listening side that
is as good as the inbox, and needs no database. A local queue has no broker behind it, so only the inbox counts there.
The sending side is unchanged: a message that must commit with the slice's events still needs the durable outbox.

The de-duplication `EffectivelyOnce` asks for is explicit, keyed on something that identifies the business message:
[`[Deduplicated]`](/guide/durability/idempotency#logical-message-deduplication) on the handler, or
`opts.Policies.RequireDeduplicationId(...)` for every handler its filter matches. Nothing else counts. The durable inbox
already discards a message id it has stored ([Idempotent Message Delivery](/guide/durability/idempotency)), and the
[in-memory idempotency guard](/guide/messaging/listeners#in-memory-idempotency-guard) does the same in memory, but both
only catch the same delivery arriving again, not a producer that sends the same business message twice with two ids.
There is no `[Idempotent]` marker: an idempotent handler is what `AtLeastOnce` asks of you, and it never makes a route
`EffectivelyOnce`.

The durable outbox and inbox are a choice you make per endpoint, with your team, rather than something to turn on
everywhere: they cost a database write per message, and a `FireAndForget` notification doesn't need them. For a local
queue the two are the same switch, `opts.LocalQueue("...").UseDurableInbox()`, or `opts.Policies.UseDurableLocalQueues()`
for every local queue.

For the orderings, `Sequential()` is `.Sequential()` on the listener with one listener
([`ListenWithStrictOrdering()`](/guide/messaging/listeners#strictly-ordered-listeners) to keep one sequence across a
cluster), and `OrderedBy(key)` is [`PartitionProcessingByGroupId(...)`](/guide/messaging/partitioning#partitioned-processing-at-any-endpoint)
on the listener with a message partitioning rule on the key, or a Kafka topic keyed by it.

Wolverine reads what each endpoint really does and JasperFx works out what the application delivers as built, by
asking of each end whether a crash can lose the message there and whether it can deliver it twice. A declaration the configuration does not meet is a hotspot, `describe-event-model` shows each
message's declaration beside what it gets, `scaffold` names the line that would close the gap, and a slice that appends
events and publishes a message nobody declared gets a question about it. See
[Delivery guarantees and ordering](/guide/command-line#delivery-guarantees-and-ordering) for the details.

### Registering the Model

Here's the nice part. You don't have to register anything. Wolverine finds every `EventModelDefinition` in your
application from a manifest the JasperFx source generator writes at compile time, and a definition that doesn't
override `Name` joins the application's model, which is named after `opts.ServiceName`. If you'd rather be explicit, you
can still use `services.AddEventModel<BookingAppointmentsModel>()`, and `opts.AutoRegisterEventModelDefinitions = false`
turns the discovery off.

::: tip
The full builder API, including hotspots, external systems, explicit specification links and declared aggregates, is in
[Declaring the Model in Code](https://shared-libs.jasperfx.net/event-modeling/declaring) in the JasperFx documentation.
:::

## Importing a Board

You can certainly write those definitions by hand, but if your model already lives on a board somewhere, Bobcat will
write them for you with critterstack's `import-event-model` command, which is built on Bobcat's `Bobcat.EventModel`
library. Install the tool. It runs on the .NET 11 runtime: <!-- Jeremy to review -->

```bash
dotnet tool install -g critterstack
```

Then point it at the board export and the application project. For CritterCrush, we only want two of the board's
chapters:

```bash
critterstack import-event-model K9CRUSH.emlang.v3.yaml \
  --model CritterCrush --namespace CritterCrush \
  --out ./CritterCrush \
  --chapter BookingAppointments VolunteeringAndHomeChecks
```

::: warning
`--model` is the *merge key*. It has to match what Wolverine calls the model, which is `opts.ServiceName`, or the import
floats off as a second, separate diagram.
:::

### What It Reads, and What Goes Back Out <Badge type="tip" text="7.0" />

The K9CRUSH board above is an emlang file, but it's far from the only thing the import understands. The file says
what it is, so there's no format flag to remember:

| Direction | Format | What it is |
|-----------|--------|------------|
| In | eventmodelers.ai's [emlang](https://eventmodelers.ai) export | The board's steps by chapter. eventmodelers.ai's own export carries no field types and no examples |
| In | The community [Emlang Project](https://github.com/emlang-project/spec) grammar | The same YAML with `props` and `tests:`, which is where the examples above come from |
| In | eventmodelers.ai EM Spec JSON (`config.json`, a `slice.json`, or a board backup) | The lossless input from the platform: typed fields, identities, each element's aggregate, the slice's chapter and pattern, and its specifications. The stubs come out [typed](https://bobcat.jasperfx.net/bobcat-tool#typed-stubs) |
| In | A [dcb.events Playground](https://bobcat.jasperfx.net/bobcat-tool#dcb-playground) model (`model/v10`) | Tag types, tagged events, the commands' reads and rejections, and the scenarios, for a Dynamic Consistency Boundary design |
| In | [ESDM](https://bobcat.jasperfx.net/bobcat-tool#esdm) documents (`.esdm.yaml`, a file or a directory) | Read-only. There is no ESDM writer |
| Out | `dotnet run -- event-model --format mermaid` | The assembled model as a Mermaid `eventmodeling` diagram that GitHub and most wikis draw |
| Out | `dotnet run -- event-model --format emspec` | The assembled model as EM Spec JSON, which eventmodelers.ai opens and the import reads back in |
| Out | `bobcat export-run --format cucumber-messages` | A [run of the specifications](https://bobcat.jasperfx.net/agent-queries#export-run) as Cucumber Messages, for the reporters and living documentation tools of the Cucumber family |

The two `event-model` exports are covered in
[Exporting the Event Model](/guide/command-line#exporting-the-event-model). They're what makes the loop run the other
way: change the model in code, export it, and the board catches up. Both exports can also go straight to a file with
`describe-event-model --mermaid --out <file>` or `describe-event-model --emspec --out <file>`, which writes the export
and nothing else, even under `dotnet run` (wolverine#6084).

### What It Writes

The import writes ordinary C# into a folder per chapter:

```
CritterCrush/
  Features/
    BookingAppointments/
      BookingAppointmentsModel.cs     the chapter's EventModelDefinition
      ConfirmAppointment.cs           the command and the events it emits
      Appointment.cs                  the aggregate, since no slice "produces" it
      AppointmentsQueue.cs            the view's read model
      ...
    VolunteeringAndHomeChecks/
      VolunteeringAndHomeChecksModel.cs
      ...
```

Each slice goes in `Features/{Chapter}/{Slice}.cs` in the namespace `{Root}.{Chapter}`, so `ConfirmAppointment` lands in
`CritterCrush.BookingAppointments`. The slice's file holds what the slice produces:

```csharp
namespace CritterCrush.BookingAppointments;

/// <summary>
/// the command of ConfirmAppointment.
/// </summary>
public record ConfirmAppointment(Guid Id);

/// <summary>
/// emitted by ConfirmAppointment.
/// </summary>
public record AppointmentConfirmed;
```

A stub only has what the board names, plus an `Id` on a command or aggregate where the board doesn't name an identity,
because that's Wolverine's own convention for finding the stream. Events stay field-less. That isn't a gap in the
importer, it's honestly all a board export can tell it. The fields are yours to write as the behavior takes shape.

**Nothing regenerates these files.** The import never overwrites a file it already wrote, so your edits are safe, and
running it again only fills in what's missing.

### Correcting the Guesses

An Event Modeling board doesn't actually say which stream an event goes into, so Bobcat *infers* the aggregates from
the examples on the board, and it's upfront about that. Every inferred aggregate is reported, and is also left as a
comment right on the slice in the generated definition:

```csharp
// ⚠ inferred: decides against Appointment -- its examples give Appointment events before it appends...
model.Command<ConfirmAppointment>()
    .TriggeredBy("Confirm Appointment", TriggerKind.Human)
    .Emits<AppointmentConfirmed>();
```

The segmentation is a set of reported guesses, so a wrong guess is meant to be a one line edit in that generated C#
rather than a re-import. If you'd rather settle it on the import itself, there are flags for that, and they always win
over the inference:

| Flag | What it settles |
|------|-----------------|
| `--aggregate Slice=Type` | The aggregate a slice decides against, as in `--aggregate ConfirmAppointment=Appointment AcceptHomeCheckAssignment=HomeCheck` |
| `--starts-stream Slice=Type` | That a slice *starts* a stream, as in `--starts-stream RequestHomeCheck=HomeCheck` |
| `--chapter A B` | Import only these chapters. The rest of the board is still read as evidence |
| `--json` | Write everything to stdout as JSON for tooling, with a stable `code` on every callout |

`--chapter` deserves a little more explanation. When we import only BookingAppointments and VolunteeringAndHomeChecks,
an example whose earlier events come from a chapter we left out can't prove that the stream already exists. Bobcat
doesn't guess in that case. It asks:

```
⚠ slice 'RequestHomeCheck' starts the HomeCheck stream? It is inferred to decide against HomeCheck,
but the only HomeCheck events its examples give first, ApplicationReviewed, come from chapter
'ShelterReviewsApplication', which was not imported. If it starts the stream, import with
--starts-stream RequestHomeCheck=HomeCheck.
```

With `--json`, every one of those callouts carries a stable code like `inferred-against`, `inferred-stream-start`,
`stream-start-from-unimported-chapter` or `several-streams`, the evidence it was drawn from, and the exact flag that
settles it. That's what makes the import usable from an AI agent or from critterstack. See
[The `bobcat` Tool](https://bobcat.jasperfx.net/bobcat-tool#import-event-model) for the full list of codes and options.

### Marking a Guess with `.Inferred()` <Badge type="tip" text="7.0" />

A comment is easy to miss, and once the import's output has scrolled away, the compiled model can't tell a guess from
a decision. So with JasperFx 3.19 the guess goes on the model itself. `.Inferred()` straight after a hint marks that
hint as a guess:

```csharp
model.Command<ConfirmAppointment>()
    .TriggeredBy("Confirm Appointment", TriggerKind.Human)
    .Against<Appointment>().Inferred()
    .Emits<AppointmentConfirmed>();
```

It can follow `Against`, `StartsStream`, `Decides` (or `DcbModel`), `Pattern` and `TriggeredBy`, and
`model.ForAggregate<Appointment>().Inferred()` marks the chapter's default aggregate as a guess on every slice that
takes it. Every marker is an `InferredHint` hotspot on its slice until you decide. **Deleting `.Inferred()` is the
decision.** If the guess was right, delete the marker; if it was wrong, fix the hint and then delete the marker. Even
code that agrees with the guess doesn't clear it, because code `scaffold` wrote from a guess is the guess read back.

From Bobcat 1.2.3, the import writes `.Inferred()` on every hint it guessed, right beside
the `⚠ inferred:` comment, and the `--aggregate` and `--starts-stream` flags write no marker because they're decisions.
Wolverine's `scaffold` and `write-specs` read the markers off the compiled model and report each guess before they act
on it, with the same codes the import uses, so a guess never turns into code without somebody being told.

## Generated Specifications

Wolverine's `write-specs` command writes one [WolverineFx.Bobcat](/guide/testing-with-bobcat)
specification per example on the board into a sibling `CritterCrush.Specs` project, with a folder per chapter, and the
spec project itself when there is none yet. It comes with the `WolverineFx.Bobcat.EventModel` package (it was
`bobcat import-event-model --specs` before the spec writer moved to Wolverine). Reference that package from the
application, then run it with the same board and the same flags you gave the import:

```bash
dotnet run --project ./CritterCrush -- write-specs K9CRUSH.emlang.v3.yaml \
  --model CritterCrush --namespace CritterCrush \
  --out ./CritterCrush \
  --chapter BookingAppointments VolunteeringAndHomeChecks \
  --store marten
```

A specification can name a member the board only gives in an example, so the command merges those members into the
stubs the import wrote, the same additive way a re-import does. Running it again adds the specifications for the
board's new examples and changes nothing else. Shelter staff confirm an appointment on a screen, so the slice is
triggered by a person (`TriggerKind.Human`), and `write-specs` posts the command to the HTTP endpoint `scaffold` writes
for it (see [What Each Example Becomes](#what-each-example-becomes) below). <!-- Jeremy to review --> The
`AppointmentConfirmed` example from the board becomes this:

```csharp
namespace CritterCrush.Specs.BookingAppointments;

[BobcatFeature("ConfirmAppointment")]
[BobcatSlice(SliceType = typeof(ConfirmAppointment))]
public class confirm_appointment(AppFixture app) : CritterCrushHttpSpec(app)
{
    [Fact]
    public async Task appointment_confirmed()
    {
        var theAppointment = Guid.CreateVersion7();
        await GivenEvents<Appointment>(theAppointment, Specify<HomeCheckAppointmentProposed>());

        // The board gives ConfirmAppointment no apiEndpoint, so this is the route scaffold writes for it
        await WhenPosted(Specify<ConfirmAppointment>().With(x => x.Id, theAppointment), "/api/confirm-appointment");

        ThenEvents(Specify<AppointmentConfirmed>());
    }
}
```

And the one for accepting a home check assignment arranges and checks both of its streams:

```csharp
[Fact]
public async Task home_check_assignment_accepted()
{
    var theHomeCheck = Guid.CreateVersion7();
    var theVolunteerApplication = Guid.CreateVersion7();
    await GivenEvents<HomeCheck>(theHomeCheck, Specify<HomeCheckRequested>());
    await GivenEventsOn<VolunteerApplication>(theVolunteerApplication, Specify<VolunteerApproved>());

    // The board gives AcceptHomeCheckAssignment no apiEndpoint, so this is the route scaffold writes for it
    await WhenPosted(Specify<AcceptHomeCheckAssignment>()
        .With(x => x.HomeCheckId, theHomeCheck)
        .With(x => x.VolunteerApplicationId, theVolunteerApplication), "/api/accept-home-check-assignment");

    ThenEventsOn<HomeCheck>(theHomeCheck, Specify<HomeCheckAssignmentAccepted>());
    ThenNoEventsOn<VolunteerApplication>(theVolunteerApplication);
}
```

These are ordinary xUnit v3 tests running against the application's real host through [Alba](https://jasperfx.github.io/alba),
and the base class resets the event store before each one. Right now, every one of them is red because there's no handler
behind any of these commands yet. **That is the point.** The specifications say what "done" means for each slice before
anybody writes a line of the implementation.

::: tip
Every id a generated spec mints is `Guid.CreateVersion7()` rather than `Guid.NewGuid()`. Generated code gets copied
around, and random v4 Guids as stream ids fragment the event store's indexes.
:::

When the definitions carry `.Inferred()` markers, `write-specs` reports each guessed hint on a slice it writes
specifications for, with the import's codes (`inferred-against`, `inferred-stream-start`, `several-streams` and so
on), and writes the specifications anyway. A spec arranged on a guessed stream is only as good as the guess, so read
those lines before you trust a red bar.

::: tip
Sooner or later you'll want a step the generated specifications don't use, and it's very tempting to write a new
helper. Run [`bobcat vocabulary`](https://bobcat.jasperfx.net/bobcat-tool#vocabulary) in the spec project first. It
lists every step helper the project can already call, with its step text and the class it lives on, so the step you
need is usually one you find rather than one you write a second time.
:::

### What Each Example Becomes <Badge type="tip" text="7.0" />

The writer reads Bobcat's *scenario model* of each example, which says what kind of thing every given, act and outcome
is, and picks the specification's vocabulary from that. A command with an `apiEndpoint` on the board is posted at that
route; a read model given as `context` is arranged directly with `GivenReadModel<T>`; a list read model's `examples`
rows become `ThenDocuments<T>(Expect.InAnyOrder(...))` and `expectEmptyList` becomes `ThenNoReadModel<T>()`; a
`generated` field is left out of the comparison; a tagged event carries `.Tagged(...)`; and a `Blocked` or
`Informational` slice gets `[BobcatSpec(Pending = true)]`, so its specifications are reported skipped instead of red.
So does an example no implementation can pass as the board writes it, such as an append with nothing arranged or a
given and a then with no command, with a comment naming what it lacks.
The full table is in [the command-line guide](/guide/command-line#writing-specifications-from-a-board).

The one thing a board rarely says is whether a command arrives over HTTP or as a message, and the specification has
to agree with the skeleton `scaffold` writes for the slice. The `--acts` flag settles it. The default, `board`, uses the
board's `apiEndpoint` when the command has one; otherwise a command a screen triggers is an HTTP endpoint at the route
`scaffold` writes for it, and a command an automation triggers, or nothing triggers, is a message. `--acts http` makes
every command an endpoint and `--acts message` makes every command a message, which is what `write-specs` wrote before
7.0. <!-- Jeremy to review --> The K9CRUSH commands above are triggered by a person on a screen
(`TriggerKind.Human`), so under the default they're posted, at the route `scaffold` writes for each. Run `write-specs`
with `--acts message` and the same example is received as a message instead:

```csharp
[BobcatFeature("ConfirmAppointment")]
[BobcatSlice(SliceType = typeof(ConfirmAppointment))]
public class confirm_appointment(AppFixture app) : CritterCrushSpec(app)
{
    [Fact]
    public async Task appointment_confirmed()
    {
        var theAppointment = Guid.CreateVersion7();
        await GivenEvents<Appointment>(theAppointment, Specify<HomeCheckAppointmentProposed>());

        await WhenReceived(Specify<ConfirmAppointment>().With(x => x.Id, theAppointment));

        ThenEvents(Specify<AppointmentConfirmed>());
    }
}
```

`TestSupport.cs` declares both base classes: `CritterCrushSpec`, over `WolverineSpec`, for a command received as a
message, and `CritterCrushHttpSpec`, over `WolverineHttpSpec` from `WolverineFx.Bobcat.Http`, for a command posted
over HTTP or a read model fetched with a GET. The generated spec project references `WolverineFx.Bobcat.Http`
alongside `WolverineFx.Bobcat`. Pick the `--acts` that matches how you'll implement the commands, since `scaffold`
writes a Human-triggered command as an HTTP endpoint when the application maps Wolverine HTTP endpoints, and as a
message handler when it doesn't.

### How a Specification Binds to Its Slice

There are two links between a specification and the model, and both are generated for you:

1. `[BobcatSlice(SliceType = typeof(ConfirmAppointment))]` on the spec class binds the class to its slice, which is also
   how your IDE gets from a spec to the slice it specifies
2. The definition links the slice to the identity the spec reports when it runs, which is the feature name and then
   the test method's name read back as a sentence:

```csharp
model.Command<ConfirmAppointment>()
    .TriggeredBy("Confirm Appointment", TriggerKind.Human)
    .Emits<AppointmentConfirmed>()
    .LinksToSpecification("ConfirmAppointment/appointment confirmed");
```

If those identities ever drift apart, a slice can look "unproven" with every one of its specs green, so Bobcat has a
[gate that checks spec identities against the model](/guide/testing-with-bobcat#spec-identity-audit)
that you'll want in your build.

### Expected Objects, and Why Member Checks Want C# 14

When a specification needs to say what an event, aggregate or read model should look like, Bobcat gives you three ways
to write the expected object. The first two read the same on every version of C#. The examples below assume you've
given the CritterCrush types some real fields by now, since the generated stubs start out with none.

The `.With()` chain, which is what the generator writes when an object has three or fewer specified members:

```csharp
await ThenAggregate<Appointment>(theAppointment, Specify<Appointment>()
    .With(x => x.Kind, AppointmentKind.HomeCheck));
```

A `Property | Value` table, which the generator writes when there are more members than that:

```csharp
await WhenReceived(Specify<RescheduleAppointment>($$"""
    | Property     | Value                |
    | Id           | {{theAppointment}}   |
    | ScheduledFor | 2026-11-02T15:00:00Z |
    | Reason       | Volunteer is sick    |
    """));
```

And *member checks*, which are assertions on the members for anything that isn't plain equality:

```csharp
await ThenReadModel<VolunteerApplicationsQueue>(theQueue, Specify<VolunteerApplicationsQueue>(
    x => x.Pending.ShouldBe(1),
    x => x.Oldest.ShouldBeLessThan(DateTimeOffset.UtcNow)));
```

`.Check(...)` adds the same kind of member checks to a `.With()` chain. Bobcat reads each check as an expression tree, so
it can show the member and the expected value in the specification's report just like it does for `.With()`.

That's also the catch. Before C# 14, an expression tree can't leave out an optional argument, and every Shouldly
assertion has one, its `customMessage`. Anywhere `LangVersion` is pinned below 14, the member checks above
fail to compile with:

```
error CS0854: An expression tree may not contain a call or invocation that uses optional arguments
```

The fix is to spell out every optional argument, positionally:

| Language version | What compiles |
|------------------|---------------|
| C# 14, the net10.0 default | `x => x.Pending.ShouldBe(1)` |
| C# 12 or 13 (a pinned `LangVersion`) | `x => x.Pending.ShouldBe(1, null)` |

::: tip
If you're on C# 12 or 13, our advice is to use the `.With()` chain or the table for anything that's plain equality, and
only reach for member checks, with the optional arguments spelled out, for the checks that aren't. Wolverine's own test
suite builds with C# 12, which is why you'll see `ShouldBeGreaterThan(3, null)` in its WolverineFx.Bobcat tests.
:::

See [Expected Objects](https://bobcat.jasperfx.net/expected-objects) in the Bobcat documentation for everything else an
expected object can say, including collections, dictionaries and relaxed comparisons.

## Scaffolding the Handlers

We have a model and a pile of red specifications, so now we need the actual code. This is where Wolverine's `scaffold`
command comes in. It builds your application's host *without starting it*, assembles the declared model together with
everything Wolverine derives from your real handlers and endpoints, and writes an implementation skeleton for every slice
that's declared but has no code behind it yet.

Always look first:

```bash
dotnet run -- scaffold --dry-run
```

And then let it write:

```bash
dotnet run -- scaffold
```

The scaffold writes each new file beside the chapter's types it finds in the application, and falls back to the same
`Features/{Chapter}/` layout and `{Root}.{Chapter}` namespaces that the board import writes, so an implementation lands
right next to its command. `ConfirmAppointment` is triggered by a person at a screen (`TriggerKind.Human`), so in an
application that maps Wolverine.HTTP endpoints, as this one does, it is written as the HTTP endpoint the screen posts
to, added to the end of `Features/BookingAppointments/ConfirmAppointment.cs`:

```csharp
public static class ConfirmAppointmentEndpoint
{
    [WolverinePost("/api/confirm-appointment")]
    [EmptyResponse]
    public static AppointmentConfirmed Post(ConfirmAppointment command, [WriteModel] Appointment appointment)
    {
        throw new NotImplementedException("TODO: ConfirmAppointment -- return new AppointmentConfirmed(...);");
    }
}
```

The one event is returned non-nullable because the command records it whenever it's accepted <Badge type="tip" text="7.2" />.
It's `AppointmentConfirmed?`, null to record nothing, only when the model has an example of the command recording nothing
(a specification body with a `NothingEmitted()` outcome).

A few things to note about what the scaffold does:

* The skeletons are always in Wolverine's store-agnostic style using `[WriteModel]`, `StartStream`, `EventsToAppend` and
  `IStorageAction<T>`, so the same code runs on Marten, Polecat, Fisher or the in-memory prototyping store
* Every placeholder throws `NotImplementedException` with the shape to write in its message, `Apply` methods included,
  so a slice nobody has filled in yet never stops the rest of the application from compiling, and a specification over
  it fails loudly
* A `Validate` method is written only when the slice declares a refusal with `Refuses("...")`. It is
  `public static IEnumerable<string> Validate(...)` with one guarded `yield return "<reason>";` per reason, which
  Wolverine.HTTP answers with a 400 `ProblemDetails` carrying the messages in its `errors`. Because it's a pure function,
  `--pending-specs` also writes a pending unit test per reason that calls it directly <Badge type="tip" text="7.2" />.
  A message handler refuses by throwing instead
* Several events are an `EventsToAppend`, built one event a line, `events += new ItemAdded(...);`, and an `Apply` whose
  event carries nothing but its stream's id names the parameter `_` <Badge type="tip" text="7.2" />
* A GET of an aggregate or a view projected from one stream streams it straight from the store with Marten's, Polecat's or
  Fisher's `StreamAggregate<T>` (a 200 with the view's JSON, or a 404), instead of loading it with `[ReadModel]` and
  serializing it again <Badge type="tip" text="7.2" />
* An automation whose event identifies the one aggregate its command decides against issues `TCommand?`; one that fans
  out over a to-do list issues `IEnumerable<TCommand>` <Badge type="tip" text="7.2" />
* `[EmptyResponse]` is written only where the endpoint's first return would otherwise be the response body, as with
  `ConfirmAppointment`'s one event above. An endpoint returning `EventsToAppend`, `OutgoingMessages` or another side
  effect first answers 204 without it <Badge type="tip" text="7.2" />
* A translation records what the other system reports, as reported, so it doesn't load the aggregate: it returns
  `Storage.AppendEvents<Product>(command.ProductId, new InventoryChanged(...))`, which appends without loading anything
  and starts the stream when it's missing. There is no optimistic concurrency check; the generated comment says to take
  `[WriteModel]` or `[WriteAggregate]` instead if the decision needs one <Badge type="tip" text="7.2" />
* The aggregates and views the scaffold declares itself are mutable classes with `void Apply` methods by default.
  `--documents immutable` (or `[assembly: ScaffoldDocuments(ScaffoldDocuments.Immutable)]`) writes records instead, built
  by a static `Create` and folded by `Apply` methods that return a copy with a `with` expression: more allocations, but no
  state is ever changed in place <Badge type="tip" text="7.2" />
* An existing aggregate or view gets the `Apply` methods it's missing added to the end of its class
* Stream starts are never inferred: when no slice declares `.StartsStream<Appointment>()`, the report opens with a
  `stream-start-undeclared` warning naming the slice that most likely starts the stream
* When a slice works against more than one stream, say it decides against `Lead` and starts an `Account` stream, say
  which stream each event goes to with `.Emits<LeadConvertedToAccount>().OnStream<Lead>()`. Without that, an event
  goes to the one aggregate that already has an `Apply` or `Create` for it, and an event nothing settles gets no
  `Apply` at all and an `emitted-event-stream-ambiguous` notice instead
* A view declared with `AsMultiStream()` gets its projection class, plus a note telling you to register it with an
  `Async` lifecycle
* A slice triggered by `TriggerKind.Human` (a person at a screen, which is how a board's commands import) becomes the
  Wolverine.HTTP endpoint the screen posts to, at the route `write-specs` posts its examples to, or a GET endpoint for a
  query. Declare `TriggeredBy(TriggerKind.MessageHandler)` instead if you want a message handler your UI sends to. An
  application that maps no Wolverine.HTTP endpoints gets the handler, and the report says so
* **It never overwrites a file.** An implemented slice isn't declared-only anymore, so running the scaffold a second time
  is a no-op

The report is one line per slice, written so that either a person or an agent can act on it. If a slice's trigger can't
be determined from either the declaration or the code, the scaffold reports it as `UNKNOWN` rather than guessing, and
tells you exactly what to declare.

For tooling, `--json` writes the whole plan to stdout instead: every file with its mode (`write`, `append` or `insert`),
and every notice with a stable `code` such as `file-written`, `handler-appended`, `apply-methods-added`,
`unknown-trigger` or `no-aggregate`. Like the import's, codes are only ever added and never renamed.

A slice whose hints are still marked `.Inferred()` is scaffolded all the same, but the report says so first, one
notice per guess with the import's codes, and the TODO in the skeleton names the guess, as in
`// TODO: inferred: decides against Appointment`, so it's in the file as well as in the report. Delete the marker
when you've decided and the notices go away.

### Pending Specifications for Declared Slices <Badge type="tip" text="7.0" />

Not every slice comes from a board. A slice you declare by hand, or a `Refuses("...")` reason you add to one, has no
specification until somebody writes one, so nothing says it's uncovered. `--pending-specs` fixes that while the
scaffold runs:

```bash
dotnet run -- scaffold --pending-specs
```

It writes one pending WolverineFx.Bobcat specification for every declared-only slice and one more for every declared
refusal, into the same spec project `write-specs` uses, and the spec project itself when there isn't one yet. Every
one is `[BobcatSpec(Pending = true)]`: it compiles and it's reported as skipped instead of red, because a declaration
has no values to give the steps. A specification arranged from one of the model's examples
(`LinksToSpecification(identity, body)`) carries that example's values <Badge type="tip" text="7.2" />. Fill in what's
missing, make it a `[Fact]`, and it counts. A refusal's specification ends
`ThenRefusedWith("<reason>")`, which finds the reason among the `errors` an endpoint's `Validate` yields. For each such
endpoint there's also `{Slice}ValidationTests.cs`, plain xUnit tests of `Validate`, one per reason, skipped until you
arrange what makes the refusal true <Badge type="tip" text="7.2" />. It needs the
`WolverineFx.Bobcat.EventModel` package in the application, and a slice that already has a specification gets nothing.
See [Pending specifications for declared slices](/guide/command-line#pending-specifications-for-declared-slices) for
what each kind of slice gets.

### Implementing the Slices

From here, the work is just the normal Critter Stack development loop. Fill in the handler or endpoint, give the events and the
aggregate their fields, and run the specifications until they're green. See
[Scaffolding Declared Slices](/guide/command-line#scaffolding-declared-slices) for the full table of what each kind of
declared slice turns into.

::: tip
The [Critter Stack AI Skills](https://ai-skills.jasperfx.net) include skills for exactly this step -- taking a red
specification and the scaffolded skeleton and writing the implementation in house style. Start with
`critterstack-sdd-code-from-specs`.
:::


## Checking the Model Against the Code

This is the part that keeps the model from rotting. Wolverine *derives* its own view of the Event Model from your code:
the command each handler or endpoint takes, the aggregate it decides against, the events it returns, the messages it
cascades, the read models it loads and produces, and how it's triggered. Marten, Polecat and Fisher do the same for every
registered projection. All of that is merged with your declared definitions into one model, and you can read it from the
command line:

```bash
dotnet run -- describe-event-model
dotnet run -- describe-event-model --chapter BookingAppointments
dotnet run -- describe-event-model --hotspots-only > open-questions.txt
```

See [Hotspots](https://shared-libs.jasperfx.net/event-modeling/hotspots) in the JasperFx documentation for what each
kind of hotspot means.

In a terminal you get a tree by domain and chapter. Each slice shows its pattern, its trigger, the aggregate and *why* it
has that aggregate, the events it emits, the code that handles it, its specifications and its hotspots, with a summary table of implemented and
specified slices per chapter at the bottom. Redirect it to a file and you get plain text you can paste into a GitHub
issue or a pull request.

Hand it the built spec project with `--specs` and every slice is linked to the specifications that prove it, and
each specification is listed with the example it states, its `given`, `when` and `then` lines, right under the slice:

```bash
dotnet run -- describe-event-model --specs ../CritterCrush.Specs/bin/Debug/net10.0/CritterCrush.Specs.dll
```

On JasperFx 3.19, a slice that declares [rules and questions](#rules-and-questions) shows each rule with the
specifications that claim it, the examples claiming no rule, and the open questions, and every hint still marked
`.Inferred()` is listed with the rest of the slice's hotspots until somebody deletes the marker:

```
ConfirmAppointment  [Command]  <- Human "Confirm Appointment"  (declared)
  command: ConfirmAppointment
  aggregate: Appointment
  emits: AppointmentConfirmed
  handled by: nothing yet
  spec: ConfirmAppointment/appointment confirmed
  rule: Only a proposed appointment can be confirmed
    example: ConfirmAppointment/appointment confirmed
  rule: A cancelled appointment stays cancelled  (no examples)
  question: Can a volunteer confirm their own home check?
  ! Question: Can a volunteer confirm their own home check?
  ! UnclaimedRule: The rule 'A cancelled appointment stays cancelled' has no example: no specification claims it
  ! InferredHint: Against Appointment is inferred: a guess, not a decision. Decide it, then delete .Inferred()
```

### Declared versus Derived

Every claim in the merged model carries its *provenance*, and the slice headings in `describe-event-model` show it:

* **Declared** -- somebody wrote it down in an `EventModelDefinition`
* **Derived** -- Wolverine or the event store read it out of the code

When both describe the same slice, the code wins, because the code is what actually ships. If they agree, nothing
happens at all. If they *don't* agree -- say the definition says `ConfirmAppointment` emits `AppointmentConfirmed` but
the handler returns something else -- the merge keeps the code's answer and records yours as a `SourceDisagreement`
hotspot on the slice. Slice names, trigger labels, chapters and domains only ever come from declarations, so those
stay yours.

The full merge and provenance rules are in [The Overlay](https://shared-libs.jasperfx.net/event-modeling/overlay) in
the JasperFx documentation.

That gives you a very practical to-do list while you build. Early on, every slice is declared and grey. As you fill in
handlers, slices pick up derived claims, and any hotspot is either a design question somebody needs to answer or a
place where the code wandered away from the design.

::: warning
Wolverine can only derive the events a handler emits from what it can see. A handler that returns `EventsToAppend` or a
`StartStream` builds its events in the method body, and the JasperFx.Events source generator reads them from there. If
the events are built somewhere the generator can't see, like a helper method, put `[Emits(typeof(AppointmentConfirmed))]`
on the handler. Otherwise the derived list is simply empty, and an empty list can't contradict a declaration, so the drift
goes unseen. See [Naming the events a signature cannot carry](/guide/command-line#naming-the-events-a-signature-cannot-carry).
:::

::: tip
A message handler's slice pattern is the one thing Wolverine can't tell from the code, because the same handler signature
could be a person asking (a `Command`) or the system reacting (an `Automation`). <Badge type="tip" text="7.2" /> So a
message handler is a `Command` unless something declares otherwise, an HTTP `GET` is a `Query` and every other verb a
`Command`, and an inbound external system makes a `Translation`. Automation is only ever declared: the pattern your model
gives a slice wins, with no attribute on the handler and no hotspot, and `[SlicePattern(SlicePattern.Automation)]` on the
handler or endpoint says it next to the code. <!-- Jeremy to review --> See
[How a slice's pattern is decided](/guide/command-line#how-a-slice-s-pattern-is-decided) for the whole rule.
:::

### Seeing the Model

`describe-event-model` is for reading. To *look* at the model, the `event-model` command writes the same merged model
as JSON, or pushes it straight to a monitor, without needing a running system:

```bash
dotnet run -- event-model --json ./event-model.json
dotnet watch run -- event-model --url http://localhost:5525
```

<!-- Jeremy to review: rechecked against critterstack 1.0.0-alpha.1 (GH-6417), not yet against 1.0.0: it binds 5525, a bobcat ui started after it stands aside, 5526/5527 are retired -->

`--url` takes the console's address, and PUTs the model to its Event Model endpoint, `/api/event-model`; the endpoint's
full URL works too. It is just an HTTP PUT, so Wolverine takes no dependency on the monitor. The
second form, under `dotnet watch`, republishes the model every time you recompile, which makes for a very tight design
loop on the Event Model canvas of Bobcat's free [`bobcat ui`](https://bobcat.jasperfx.net/bobcat-ui#the-event-model-canvas)
at `http://localhost:5525/event-model`. The canvas draws each slice's examples in a strip under the slice, straight
from the specifications bound to it, and on the newer renderer the rules, the questions and the inferred hints as well.
critterstack serves the same canvas on the same port, so if it's already running, `bobcat ui` stands aside for it and
your push lands there instead. Once the application is running for real, [CritterWatch](https://critterwatch.jasperfx.net/)
renders the same model live from the running service. For a picture with no viewer at all, `event-model --format mermaid`
writes the model as a Mermaid `eventmodeling` diagram that GitHub and most wikis render, and `event-model --format emspec`
writes it as EM Spec JSON, the `config.json` eventmodelers.ai opens and `critterstack import-event-model` reads, so the loop
runs the other way too. See [Exporting the Event Model](/guide/command-line#exporting-the-event-model) for everything
else the export can do.

<!-- Jeremy to review (no 7.0 badge on this tip yet) -->
::: tip
If the code is written in English and the people who read the canvas speak another language, put
`[EventModelLabel("Termin bestätigt")]` on `AppointmentConfirmed`, and on any member or record parameter whose field
they should read in their own words. The canvas shows the label on the cards, in the header of a slice named after the
type and in the type's fields. Slice names, links and specification bindings keep the code's names, and so do the
report, the Mermaid diagram and the EM Spec export. See
[Labels in the Domain Language](https://shared-libs.jasperfx.net/event-modeling/declaring#labels-in-the-domain-language)
in the JasperFx documentation.
:::

## Planning the Work with critterstack

<!-- Jeremy to review: the box below was written against critterstack 1.0.0-alpha.1 (GH-6417); critterstack 1.0.0
was published to NuGet on 2026-12-11, so the preview wording and --prerelease are gone -->

::: info
critterstack 1.0.0 is on NuGet, and it needs the .NET 11 runtime:

```bash
dotnet tool install -g critterstack
```
:::

If you're handing slices to AI agents as well as people, you'll want somewhere to see who's on what and how far along
it is. That's [critterstack](https://github.com/JasperFx/critterstack), a free and MIT licensed command line tool for
the Critter Stack. It's a superset of `bobcat ui`, so it serves the same run board and Event Model canvas on port 5525,
and adds a plan of the work, plus monitors on GitHub CI and on the NuGet and npm packages you're waiting for.

The rule of thumb for critterstack is that **it never drives or initiates work.** It shows you progress. Agents use it
to keep track of where the plan stands and to watch their pull requests' CI on GitHub, but it never starts an agent,
never writes code and never decides what happens next. A person or a supervising agent does that.

A plan's nodes can be the slices of the model. A `slice` node carries the slice's pattern and the
`{Feature}/{Scenario}` identities of the specifications that prove it, the ones `write-specs` and
`scaffold --pending-specs` wrote above, and the node is done when those specifications are green.

<!-- Jeremy to review -->
You won't have to write that plan by hand, either. That's **plan-from-model**, `critterstack model plan`. It
takes the merged Event Model you already push to it with `event-model --url`, and derives the plan from it: one slice
node per slice, bound to that slice's specifications, with the dependencies the model implies. A view depends on the
command slices that emit the events it reads, an automation like `ProposeHomeCheckAppointment` depends on the slice
whose event triggers it, and a test run gate per chapter and a review node close it out. Run it again after the board
changes, and the plan picks up what's new without throwing away a node somebody has already worked on.

From there, a supervising agent works the plan as its queue through critterstack's MCP tools, claiming a ready slice,
handing it to a coding agent with the `critterstack-sdd-*` skills from the
[Critter Stack AI Skills](https://ai-skills.jasperfx.net), and reporting it done when its specifications are green and
its pull request's CI is green on GitHub. You watch the whole thing on the plan page.

The board import lives here too: `critterstack import-event-model` takes the inputs and flags that
`bobcat import-event-model` did, and the Bobcat command forwards to it for one release. `write-specs` and `scaffold` stay on
your application's own command line, because they need your application's host.

## Summary

To recap the whole loop with CritterCrush:

1. `critterstack import-event-model` turned two chapters of the board into C# stubs, one `EventModelDefinition` per chapter
   under `Features/{Chapter}/`, and we decided its guesses with one line edits, by deleting `.Inferred()`, or with
   `--aggregate` and `--starts-stream`
2. Wolverine's `write-specs` wrote a red specification per example on the board, with `--acts` settling whether each
   command arrives over HTTP or as a message
3. `wolverine scaffold` wrote a store-agnostic handler or endpoint skeleton next to every command with no code behind it, and
   `scaffold --pending-specs` wrote a pending specification for every declared slice and refusal with no example yet
4. We filled in the handlers and endpoints until the specifications went green
5. `describe-event-model` showed us what's implemented, what's specified, which rules have examples, and where the code
   and the model disagree

With agents in the mix, critterstack's plan-from-model turns the same model into a plan of slice nodes after step 3,
and a supervising agent works through it while you watch.

Hopefully that gives you a feel for how the pieces fit together. For the details of any one step, the reference pages are:

| Topic | Reference |
|-------|-----------|
| The builder API | [Declaring the Model in Code](https://shared-libs.jasperfx.net/event-modeling/declaring) (JasperFx) |
| Importing a board, expected objects, the step vocabulary | [The `bobcat` Tool](https://bobcat.jasperfx.net/bobcat-tool#import-event-model), [Expected Objects](https://bobcat.jasperfx.net/expected-objects), [`bobcat vocabulary`](https://bobcat.jasperfx.net/bobcat-tool#vocabulary) (Bobcat) |
| Generated and pending specifications | [Writing Specifications from a Board](/guide/command-line#writing-specifications-from-a-board), [Pending specifications for declared slices](/guide/command-line#pending-specifications-for-declared-slices) |
| Exporting a run | [`export-run`](https://bobcat.jasperfx.net/agent-queries#export-run) (Bobcat) |
| The WolverineFx.Bobcat vocabulary | [Specifications with Bobcat](/guide/testing-with-bobcat) |
| Spec identities and the gate | [Checking spec identities against the model](/guide/testing-with-bobcat#spec-identity-audit), [Spec Identities](https://bobcat.jasperfx.net/spec-identities) (Bobcat) |
| `event-model`, `describe-event-model`, `[Emits]`, `[SlicePattern]`, domains | [Exporting the Event Model](/guide/command-line#exporting-the-event-model) |
| `wolverine scaffold` | [Scaffolding Declared Slices](/guide/command-line#scaffolding-declared-slices) |
| Plans, plan-from-model and agents | [critterstack](https://github.com/JasperFx/critterstack) on GitHub, 1.0.0 on NuGet |
