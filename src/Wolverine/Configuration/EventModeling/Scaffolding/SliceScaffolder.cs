using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JasperFx.CodeGeneration;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Configuration.EventModeling.Scaffolding;

/// <summary>What happened to one slice, aggregate or view when the model was scaffolded (GH-4832).</summary>
public enum ScaffoldNoticeKind
{
    /// <summary>A new file was planned (or written).</summary>
    Wrote,

    /// <summary>The file already exists, so it was left exactly as it is.</summary>
    Exists,

    /// <summary>
    ///     An existing type has to be edited by hand — an aggregate or view stub that already exists is
    ///     missing <c>Apply</c> methods. The scaffold never writes into a file it did not create.
    /// </summary>
    Edit,

    /// <summary>Nothing in the declaration or the code says how the slice is triggered.</summary>
    UnknownTrigger,

    /// <summary>The slice is a shape the scaffold does not write.</summary>
    Skipped,

    /// <summary>
    ///     The slice was written, but the model is missing something its code needs -- an aggregate the
    ///     command decides against, or the member that identifies one of its streams (GH-4895). The
    ///     handler says what to declare in a TODO, and the report says it here.
    /// </summary>
    Warning
}

/// <summary>
///     GH-4928. The stable codes on <see cref="ScaffoldNotice.Code" />, as <c>wolverine scaffold --json</c> writes them.
///     Codes are only ever added, never renamed.
/// </summary>
public static partial class ScaffoldNoticeCodes
{
    /// <summary>A file was written.</summary>
    public const string FileWritten = "file-written";

    /// <summary>The file already exists and was left as it is.</summary>
    public const string FileExists = "file-exists";

    /// <summary>A handler class was appended to the file that declares its command.</summary>
    public const string HandlerAppended = "handler-appended";

    /// <summary>The missing Apply (or Create) methods were added to an existing aggregate or view.</summary>
    public const string ApplyMethodsAdded = "apply-methods-added";

    /// <summary>An existing aggregate or view needs Apply methods added by hand: its source file was not found.</summary>
    public const string ApplyMethodsByHand = "apply-methods-by-hand";

    /// <summary>The slice declares no pattern, command or trigger.</summary>
    public const string NothingToScaffold = "nothing-to-scaffold";

    /// <summary>A command slice declares no command type.</summary>
    public const string NoCommandType = "no-command-type";

    /// <summary>gRPC services are not scaffolded.</summary>
    public const string GrpcNotScaffolded = "grpc-not-scaffolded";

    /// <summary>Nothing says how the slice is triggered.</summary>
    public const string UnknownTrigger = "unknown-trigger";

    /// <summary>The slice's kind of trigger is not scaffolded.</summary>
    public const string TriggerNotScaffolded = "trigger-not-scaffolded";

    /// <summary>An automation reacts to no event, or to more than the one a handler handles.</summary>
    public const string AutomationTrigger = "automation-trigger";

    /// <summary>A view slice declares no read model.</summary>
    public const string ViewWithoutReadModel = "view-without-read-model";

    /// <summary>A view slice declares no events it folds.</summary>
    public const string ViewWithoutEvents = "view-without-events";

    /// <summary>A multi-stream view's projection is to be written by hand: the store is not one the scaffold knows.</summary>
    public const string WriteMultiStreamProjection = "write-multi-stream-projection";

    /// <summary>A multi-stream view's projection is to be registered with an Async lifecycle.</summary>
    public const string RegisterMultiStreamProjection = "register-multi-stream-projection";

    /// <summary>
    ///     GH-6124. A single-stream view of a declared-only View slice is to be registered with the event store as a
    ///     snapshot projection. Until it is, the model sees no code behind the slice, however complete the view is.
    /// </summary>
    public const string RegisterViewProjection = "register-view-projection";

    /// <summary>
    ///     GH-6713. A declared-only View slice declares the projection that builds it (<c>Projects&lt;TProjection&gt;()</c>),
    ///     which is to be registered with the event store. The view is not given Apply methods, and no snapshot is advised.
    /// </summary>
    public const string RegisterDeclaredProjection = "register-declared-projection";

    /// <summary>
    ///     GH-6713. A declared-only View slice is joined to no registered projection, while the event store registers one or
    ///     more that name no document they write (a batch <c>IProjection</c>). If one of them builds the view, it is to be
    ///     declared on the view with <c>Projects&lt;TProjection&gt;()</c>, or made to name the view's document.
    /// </summary>
    public const string DeclareViewProjection = "declare-view-projection";

    /// <summary>
    ///     GH-6720. A declared-only View slice's view has a projection class in the application, named for it
    ///     (<c>{View}Projection</c>), that is not registered with the event store yet. The projection folds the events, so
    ///     the view is not given Apply methods; the notice says to register the class, and names any event the class
    ///     does not fold yet.
    /// </summary>
    public const string RegisterExistingProjection = "register-existing-projection";

    /// <summary>
    ///     GH-6716. A query endpoint streams its view with the event store's <c>StreamAggregate&lt;T&gt;</c>, which writes the
    ///     store's JSON: PascalCase by default on Marten, where a response Wolverine serializes is camelCase. The notice
    ///     points at the documentation of the difference; nothing is configured.
    /// </summary>
    public const string StreamResponseCasing = "stream-response-casing";

    /// <summary>A command deciding against several streams has no {Aggregate}Id member for one of them.</summary>
    public const string MissingStreamIdMember = "missing-stream-id-member";

    /// <summary>A DCB slice's command has no strong-typed id member to tag its query with.</summary>
    public const string DcbWithoutTagMembers = "dcb-without-tag-members";

    /// <summary>A DCB slice's tag types and decider are to be registered with the event store.</summary>
    public const string RegisterDcbTags = "register-dcb-tags";

    /// <summary>A DCB slice declares a decider model the scaffold cannot resolve.</summary>
    public const string DcbModelUnresolved = "dcb-model-unresolved";

    /// <summary>The model names no aggregate the command decides against.</summary>
    public const string NoAggregate = "no-aggregate";

    /// <summary>GH-4975. A Query slice declares nothing it reads -- no read model, aggregate or document.</summary>
    public const string QueryWithoutReadModel = "query-without-read-model";

    /// <summary>GH-4975. Nothing says whether a Query slice is an HTTP GET or a message the application sends.</summary>
    public const string QueryWithoutTrigger = "query-without-trigger";

    /// <summary>
    ///     GH-4975. The slice is triggered by HTTP, but the application does not map Wolverine.Http endpoints,
    ///     so no endpoint was written: it would not compile.
    /// </summary>
    public const string HttpEndpointsUnavailable = "http-endpoints-unavailable";

    /// <summary>
    ///     GH-4883. <c>--strong-typed-ids</c> is on, but an aggregate class that already exists has a Guid (or other
    ///     non-strong) <c>Id</c>, so it keeps that identity.
    /// </summary>
    public const string ExistingAggregateKeepsIdentity = "existing-aggregate-keeps-identity";

    /// <summary>
    ///     GH-6531. <c>--strong-typed-ids</c> is on, but the application's event store keys streams by a string
    ///     (<c>StreamIdentity.AsString</c>) and neither the model nor an existing class names the aggregate's identity,
    ///     so the stream is keyed by a string the command carries rather than by a strong-typed Guid.
    /// </summary>
    public const string StoreKeysStreamsByString = "store-keys-streams-by-string";

    /// <summary>
    ///     GH-5360. A slice works against several streams, and for some of the events it emits neither a stream lane
    ///     (<c>.Emits&lt;T&gt;().OnStream&lt;TAggregate&gt;()</c>) nor an existing Apply/Create method says which stream
    ///     the event belongs to, so no Apply methods were planned for those events.
    /// </summary>
    public const string EmittedEventStreamAmbiguous = "emitted-event-stream-ambiguous";

    /// <summary>
    ///     GH-6006. The handler skeleton carries one guard per refusal the slice declares with <c>Refuses("...")</c>
    ///     (jasperfx#1297), each refusing with its message in place -- a <c>ProblemDetails</c> for an HTTP
    ///     endpoint, a thrown exception for a message handler -- and the rule behind each left as a TODO.
    /// </summary>
    public const string RefusalGuards = "refusal-guards";

    /// <summary>
    ///     GH-6009. <c>--pending-specs</c> wrote one pending specification for a declared-only slice: its success
    ///     specification, or the refusal specification for one reason it declares with <c>Refuses("...")</c>. The
    ///     message carries the specification's <c>{Feature}/{Scenario}</c> identity.
    /// </summary>
    public const string PendingSpec = "pending-spec";

    /// <summary>
    ///     GH-6009. <c>--pending-specs</c> wrote nothing for a slice, and the message says why: it already has a
    ///     specification, or a type its specification would name does not exist yet.
    /// </summary>
    public const string PendingSpecSkipped = "pending-spec-skipped";

    /// <summary>GH-6009. <c>--pending-specs</c> wrote, or added to, a file of the spec project around the specifications.</summary>
    public const string SpecProjectFile = "spec-project-file";

    /// <summary>GH-6009. Something the spec project or the application needs before the specifications run, with the fix.</summary>
    public const string SpecProjectCheck = "spec-project-check";

    /// <summary>
    ///     GH-6370. A slice reads a read model (<c>.Reads&lt;T&gt;()</c>) that nothing the handler receives identifies --
    ///     no <c>{ReadModel}Id</c> member, nor a lone <c>Id</c> -- so it is not an <c>[Entity]</c> parameter, which
    ///     Wolverine would refuse at startup. An automation's todo list is a query; the handler says where to write it.
    /// </summary>
    public const string ReadWithoutIdentity = "read-without-identity";

    /// <summary>
    ///     GH-6602. An automation reacts to an event that does not identify the stream it decides against -- no
    ///     <c>[Identity]</c>, <c>{Aggregate}Id</c> or <c>Id</c> member -- so its handler takes no <c>[WriteModel]</c>,
    ///     which Wolverine would refuse when it compiles the handler. The automation should issue a command that carries
    ///     the stream's id (<c>.Command&lt;T&gt;()</c>), whose own handler decides against the aggregate.
    /// </summary>
    public const string TriggerWithoutStreamId = "trigger-without-stream-id";

    /// <summary>
    ///     GH-6602. The handler an automation's event gets, issuing the command the automation declares, is named for
    ///     the event -- <c>PriceChangedHandler</c> -- unless the application already has a type by that name or another
    ///     automation that issues a command of its own reacts to the same event. Then it is named for the automation,
    ///     <c>{Automation}AutomationHandler</c>, and this notice says why.
    /// </summary>
    public const string TriggerHandlerNamedForAutomation = "trigger-handler-named-for-automation";

    /// <summary>
    ///     GH-6047 (jasperfx#1308). The slice decides against an aggregate its definition marks <c>.Inferred()</c>; it
    ///     was scaffolded as declared. The import's code for the same guess.
    /// </summary>
    public const string InferredAgainst = EventModelInferredHints.InferredAgainst;

    /// <summary>GH-6047. The slice starts a stream its definition marks <c>.Inferred()</c>.</summary>
    public const string InferredStreamStart = EventModelInferredHints.InferredStreamStart;

    /// <summary>
    ///     GH-6047. The slice decides against an inferred aggregate whose stream no slice of the model starts, so
    ///     whether this one starts it is unknown; it was scaffolded to append.
    /// </summary>
    public const string StreamStartUnknown = EventModelInferredHints.StreamStartUnknown;

    /// <summary>GH-6047. The slice draws on several streams or a DCB decider, and at least one is marked <c>.Inferred()</c>.</summary>
    public const string SeveralStreams = EventModelInferredHints.SeveralStreams;

    /// <summary>GH-6047. The slice's pattern is marked <c>.Inferred()</c>.</summary>
    public const string InferredPattern = EventModelInferredHints.InferredPattern;

    /// <summary>GH-6047. The slice's trigger (its kind or its label) is marked <c>.Inferred()</c>.</summary>
    public const string InferredTrigger = EventModelInferredHints.InferredTrigger;

    /// <summary>
    ///     GH-6621. Slices decide against an aggregate whose stream no slice of the model starts with
    ///     <c>.StartsStream&lt;T&gt;()</c>. Stream starts are never inferred, so every one of them was scaffolded to append to
    ///     a stream that has to exist already; the notice names the slice that most likely starts it, the one emitting the
    ///     aggregate's creation event.
    /// </summary>
    public const string StreamStartUndeclared = "stream-start-undeclared";

    /// <summary>
    ///     GH-6621 (GH-6610). A Translation slice's handler was written, but not the listener that brings the external
    ///     system's message in: that wiring is the application's, and the notice says what it looks like.
    /// </summary>
    public const string TranslationListener = "translation-listener";

    /// <summary>
    ///     A declared automation reacts to an event that a slice of this model appends, but the application's event store
    ///     does not forward appended events to Wolverine handlers (<c>UseFastEventForwarding</c> is off), so the
    ///     automation's handler would never run. The automation's own pending specification acts with the event itself
    ///     and passes either way, so nothing else would say so.
    /// </summary>
    public const string ForwardTriggerEvent = "forward-trigger-event";

    /// <summary>
    ///     GH-6649. <c>--documents immutable|mutable</c> (or <c>[assembly: ScaffoldDocuments(...)]</c>) asks for one shape of
    ///     projected document, but an aggregate or view that already exists is declared the other way, so it keeps its own
    ///     shape: a class gets <c>void Apply</c> methods, a record <c>Apply</c> methods that return the new state.
    /// </summary>
    public const string DocumentKeepsItsShape = "document-keeps-its-shape";

    /// <summary>
    ///     GH-6649. A query endpoint streams its view with the event store's <c>StreamAggregate&lt;T&gt;</c>, which lives in
    ///     the store's ASP.NET Core package (<c>Polecat.AspNetCore</c>, <c>Fisher.AspNetCore</c>, <c>Marten.AspNetCore</c>),
    ///     and the application does not reference it.
    /// </summary>
    public const string ReferenceStoreAspNetCore = "reference-store-aspnetcore";

    /// <summary>
    ///     GH-6684. No slice decides against an aggregate -- every slice appends to its stream without loading it, a
    ///     translation's <c>AppendEvents&lt;T&gt;</c> or <c>StartsOrAppendsTo&lt;T&gt;()</c> -- so it only names the stream: it
    ///     is written (or left) with its id alone, and gets no <c>Apply</c> methods that would copy what a view already folds.
    /// </summary>
    public const string AggregateNamesStreamOnly = "aggregate-names-stream-only";

    /// <summary>
    ///     GH-7024. A Command slice declared against an event-sourced actor: the actor decides, so the scaffold added a
    ///     <c>Handle</c> (or <c>Start</c>, or <c>StartOrHandle</c>) method for the command to the existing actor, instead
    ///     of writing a handler that loads the actor's stream with <c>[WriteModel]</c>.
    /// </summary>
    public const string ActorHandlerAdded = "actor-handler-added";

    /// <summary>
    ///     GH-7024. The same, when the actor's source file was not found: the notice carries the method to add by hand.
    /// </summary>
    public const string ActorHandlerByHand = "actor-handler-by-hand";

    /// <summary>GH-7024. The actor the Command slice is declared against handles the command already, so it was left as it is.</summary>
    public const string ActorHandlerExists = "actor-handler-exists";

    /// <summary>
    ///     GH-7024. A slice other than a Command slice (an automation's command, a translation) or one against an actor
    ///     that is not event sourced is declared against an actor: the handler the scaffold wrote decides against the actor
    ///     past its mailbox, so the actor's messages no longer run one at a time on the node that owns it.
    /// </summary>
    public const string SliceOnActor = "slice-on-actor";
}

/// <summary>
///     GH-6649. The shape <c>wolverine scaffold</c> writes the aggregates and views it declares itself in:
///     <c>--documents mutable|immutable</c>, or <c>[assembly: ScaffoldDocuments(...)]</c> in the application.
/// </summary>
public enum ScaffoldDocuments
{
    /// <summary>A class with settable properties and <c>void Apply(TEvent e)</c> methods that change it. The default.</summary>
    Mutable,

    /// <summary>
    ///     A record built by a static <c>Create(TEvent e)</c> from the event that starts it, with <c>Apply(TEvent e)</c>
    ///     methods that return the new state with a <c>with</c> expression. More allocations, and no state is ever changed
    ///     in place.
    /// </summary>
    Immutable
}

/// <summary>
///     GH-6649. The shape <c>wolverine scaffold</c> writes the aggregates and views it declares itself in, for an application
///     that always wants one: <c>[assembly: ScaffoldDocuments(ScaffoldDocuments.Immutable)]</c>. The command line's
///     <c>--documents</c> wins over it.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class ScaffoldDocumentsAttribute : Attribute
{
    public ScaffoldDocumentsAttribute(ScaffoldDocuments documents)
    {
        Documents = documents;
    }

    public ScaffoldDocuments Documents { get; }
}

/// <summary>
///     GH-6649. One HTTP endpoint's <c>Validate</c> method the scaffold wrote, with a guard per declared refusal, so the
///     pending unit tests can call it directly.
/// </summary>
/// <param name="Slice">The slice the endpoint belongs to.</param>
/// <param name="ClassName">The endpoint class that declares <c>Validate</c>.</param>
/// <param name="Namespace">The namespace of that class.</param>
/// <param name="Parameters">Each parameter's type, as the code names it (<c>RecipeStock?</c>), and its name.</param>
/// <param name="Refusals">The refusal messages, in the order their guards are written.</param>
/// <param name="Namespaces">The namespaces the parameter types are declared in.</param>
public sealed record ScaffoldValidation(
    string Slice,
    string ClassName,
    string Namespace,
    IReadOnlyList<(string Type, string Name)> Parameters,
    IReadOnlyList<string> Refusals,
    IReadOnlyList<string> Namespaces);

/// <summary>One line of the scaffold report.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Subject">The slice, aggregate or view it is about.</param>
/// <param name="Message">What happened, and — for <see cref="ScaffoldNoticeKind.Edit" /> — exactly what to add.</param>
/// <param name="Path">The file written, the file that exists, or the file to edit. Null when that file could not be found.</param>
public sealed record ScaffoldNotice(ScaffoldNoticeKind Kind, string Subject, string Message, string? Path = null)
{
    /// <summary>
    ///     GH-4928. What the notice is about, as a stable code from <see cref="ScaffoldNoticeCodes" /> that tooling
    ///     can group by and explain — the message may be reworded, the code is not.
    /// </summary>
    public string? Code { get; init; }

    public override string ToString()
    {
        var label = Kind switch
        {
            ScaffoldNoticeKind.Wrote => "WROTE",
            ScaffoldNoticeKind.Exists => "EXISTS",
            ScaffoldNoticeKind.Edit => "EDIT",
            ScaffoldNoticeKind.UnknownTrigger => "UNKNOWN",
            ScaffoldNoticeKind.Warning => "⚠ WARN",
            _ => "SKIPPED"
        };

        return Path is null ? $"{label} {Subject}: {Message}" : $"{label} {Path} -- {Subject}: {Message}";
    }
}

/// <summary>A file the scaffold plans to write, or a class it plans to append to an existing file.</summary>
/// <param name="RelativePath">
///     Path relative to the output directory -- or, when <see cref="AppendClass" /> is set, the existing
///     source file exactly as <see cref="SliceScaffoldOptions.FindSourceFile" /> reported it.
/// </param>
/// <param name="Code">The file's contents, or the class (and any stubs it needs) to append.</param>
public sealed record ScaffoldFile(string RelativePath, string Code)
{
    /// <summary>
    ///     GH-4891. Set when <see cref="Code" /> is a handler class to append to an existing file -- the
    ///     one declaring the slice's command -- rather than a new file. Names the class, so a second run
    ///     never appends it twice.
    /// </summary>
    public string? AppendClass { get; init; }

    /// <summary>
    ///     GH-4898. Set when <see cref="Code" /> is members -- the <c>Apply</c> methods an existing aggregate or
    ///     view is missing -- to insert into the class of this name in an existing file, rather than a new file
    ///     or a class appended after the others.
    /// </summary>
    public string? InsertInto { get; init; }

    /// <summary>The namespaces the appended code needs; added to the file's usings when missing.</summary>
    public IReadOnlyList<string> Usings { get; init; } = Array.Empty<string>();

    /// <summary>
    ///     GH-6714. Attributes, by name without brackets, to put on the declaration of the class
    ///     <see cref="InsertInto" /> names when it does not carry them already: <c>BoundaryAggregate</c> on a DCB decider
    ///     that gets its <c>Apply</c> methods.
    /// </summary>
    public IReadOnlyList<string> Attributes { get; init; } = Array.Empty<string>();

    /// <summary>
    ///     The namespace the appended code belongs in, used only when the file has no file-scoped
    ///     namespace for it to land in.
    /// </summary>
    public string? Namespace { get; init; }

    /// <summary>
    ///     GH-6009. How the file is written, as <c>wolverine scaffold --json</c> reports it, when neither
    ///     <see cref="AppendClass" /> nor <see cref="InsertInto" /> says: <c>write</c> when null, or <c>merge</c> for a
    ///     spec project file that gained what it lacked. Set only by an <see cref="IPendingSpecScaffolder" />, which
    ///     writes its own files.
    /// </summary>
    public string? Mode { get; init; }
}

/// <summary>GH-6621. When the scaffold advises a single-stream view's read model to be brought up to date.</summary>
public enum ScaffoldViewLifecycle
{
    /// <summary>In the transaction that appends the events.</summary>
    Inline,

    /// <summary>By the async daemon afterwards.</summary>
    Async,

    /// <summary>Not stored: folded from the events whenever it is read.</summary>
    Live
}

/// <summary>The planned files and the report.</summary>
public sealed record ScaffoldPlan(IReadOnlyList<ScaffoldFile> Files, IReadOnlyList<ScaffoldNotice> Notices)
{
    /// <summary>GH-6649. The HTTP endpoints' <c>Validate</c> methods the plan writes, one guard per declared refusal.</summary>
    public IReadOnlyList<ScaffoldValidation> Validations { get; init; } = [];
}

/// <summary>Everything <see cref="SliceScaffolder" /> needs to know about the world outside the model.</summary>
public sealed class SliceScaffoldOptions
{
    /// <summary>
    ///     Namespace of the scaffolded code. A slice with a chapter goes in <c>{RootNamespace}.{Chapter}</c>,
    ///     under <c>Features/{Chapter}/</c>; one without stays in the root namespace, under <c>Features/</c> --
    ///     the layout <c>bobcat import-event-model</c> writes (GH-4891).
    /// </summary>
    public string RootNamespace { get; set; } = "App";

    /// <summary>The CLR type behind a descriptor, when it exists. A null answer means "write a stub for it".</summary>
    public Func<TypeDescriptor, Type?> ResolveType { get; set; } = _ => null;

    /// <summary>Does a file already exist at this path, relative to the output directory?</summary>
    public Func<string, bool> FileExists { get; set; } = _ => false;

    /// <summary>The source file declaring an existing type, so an <see cref="ScaffoldNoticeKind.Edit" /> can say where.</summary>
    public Func<Type, string?> FindSourceFile { get; set; } = _ => null;

    /// <summary>
    ///     wolverine#4865. The event store's multi-stream projection base class, without its type arguments —
    ///     <c>Marten.Events.Projections.MultiStreamProjection</c>, say — for a view declared
    ///     <c>AsMultiStream()</c>. Null when the store is not known, and the scaffold then only says what to
    ///     write and register.
    /// </summary>
    public string? MultiStreamProjectionBase { get; set; }

    /// <summary>
    ///     GH-4975. Does the application map Wolverine.Http endpoints -- <c>WolverineFx.Http</c> referenced and
    ///     <c>MapWolverineEndpoints()</c> called? When it does not, an HTTP-triggered slice is reported rather
    ///     than written as an endpoint that would not compile. Defaults to true.
    /// </summary>
    public bool WolverineHttp { get; set; } = true;

    /// <summary>
    ///     GH-4883. Give every aggregate a strong-typed identity -- <c>public readonly record struct OrderId(Guid Value)</c>
    ///     -- unless its <see cref="AggregateDescriptor.IdentityType" /> or an existing aggregate class says otherwise.
    ///     <c>wolverine scaffold --strong-typed-ids</c>.
    /// </summary>
    public bool StrongTypedIds { get; set; }

    /// <summary>
    ///     GH-6531. How the application's event store keys its streams, which <c>wolverine scaffold</c> reads from the
    ///     host's event store. A store configured with <c>StreamIdentity.AsString</c> keys a stream by a string when
    ///     neither the model's <c>IdentifiedBy&lt;TId&gt;()</c> nor an existing aggregate class names its identity. Null
    ///     when the store is not known, and such a stream is keyed by a Guid.
    /// </summary>
    public JasperFx.Events.StreamIdentity? StreamIdentity { get; set; }

    /// <summary>
    ///     GH-6379. The consistency tag types the application's event store registers already, which
    ///     <c>wolverine scaffold</c> reads from the host's event stores. A DCB slice's <c>register-dcb-tags</c> notice
    ///     leaves these out. Null when the registrations are not known, and the notice then lists every tag type the
    ///     slice reads, to register if they are not registered already.
    /// </summary>
    public IReadOnlyCollection<Type>? RegisteredTagTypes { get; set; }

    /// <summary>
    ///     GH-6621. The application's project turns on <c>ImplicitUsings</c>, so a scaffolded file leaves out the usings the
    ///     SDK brings in already (<c>System</c>, <c>System.Collections.Generic</c>, <c>System.Linq</c>, ...).
    ///     <c>wolverine scaffold</c> reads it from the application's .csproj. False keeps every using, which compiles
    ///     either way.
    /// </summary>
    public bool ImplicitUsings { get; set; }

    /// <summary>
    ///     GH-6611. The folder, relative to the output directory, that holds the source file declaring an existing type, so a
    ///     slice's new files go beside its chapter's types. Null reads the folder off <see cref="FindSourceFile" />, which
    ///     is right when the output directory is the one that function reports paths from.
    /// </summary>
    public Func<Type, string?>? FolderFor { get; set; }
    /// <summary>
    ///     Does the application's event store integration forward the events it appends to Wolverine handlers after
    ///     commit -- <c>UseFastEventForwarding = true</c> inside <c>IntegrateWithWolverine(...)</c> on Marten, Polecat or
    ///     Fisher? <c>wolverine scaffold</c> reads it from the host. When it is false, an automation reacting to an event
    ///     this model appends gets a <c>forward-trigger-event</c> notice. Null when no event store integration is known,
    ///     and nothing is said.
    /// </summary>
    public bool? ForwardsEventsOnCommit { get; set; }

    /// <summary>
    ///     GH-6649. The shape of the aggregates and views the scaffold declares itself: mutable classes, or immutable records
    ///     folded with <c>with</c> expressions. An aggregate or view that already exists keeps its own shape; when this is
    ///     set and it disagrees, a <see cref="ScaffoldNoticeCodes.DocumentKeepsItsShape" /> notice says so. Null is
    ///     <see cref="ScaffoldDocuments.Mutable" />, with nothing said.
    /// </summary>
    public ScaffoldDocuments? Documents { get; set; }

    /// <summary>
    ///     GH-6649. The application's event store -- <c>marten</c>, <c>polecat</c> or <c>fisher</c> -- which
    ///     <c>wolverine scaffold</c> reads from the host. With one, a GET of a single-stream view or an aggregate streams it
    ///     with the store's <c>StreamAggregate&lt;T&gt;</c>; with none (the store is not known) it is a <c>[ReadModel]</c>.
    /// </summary>
    public string? EventStore { get; set; }

    /// <summary>
    ///     GH-6649. Does the application reference the store's ASP.NET Core package, where <c>StreamAggregate&lt;T&gt;</c>
    ///     lives? False adds a <see cref="ScaffoldNoticeCodes.ReferenceStoreAspNetCore" /> notice. Null when it is not known,
    ///     and nothing is said.
    /// </summary>
    public bool? StoreAspNetCoreReferenced { get; set; }

    /// <summary>
    ///     GH-6713. The projections the event store registers that name no document they write -- a batch
    ///     <c>IProjection</c> registered under a name that is not its view's -- which <c>wolverine scaffold</c> reads from the
    ///     host (<c>EventModelProjections.NamingNoDocument</c>). A declared-only view is given a
    ///     <see cref="ScaffoldNoticeCodes.DeclareViewProjection" /> notice naming them, since one may be what builds it.
    /// </summary>
    public IReadOnlyList<TypeDescriptor> ProjectionsNamingNoDocument { get; set; } = [];

    /// <summary>
    ///     GH-6748. The application's assembly, where the scaffolded handlers go. A DCB decider declared in another
    ///     assembly is marked <c>[BoundaryAggregate]</c> where the scaffold writes its <c>Apply</c> methods, because the
    ///     source generator infers a boundary model only from a <c>[DcbModel]</c> use in the model's own assembly. Null
    ///     treats every decider as the application's own.
    /// </summary>
    public System.Reflection.Assembly? ApplicationAssembly { get; set; }
}

/// <summary>
///     GH-4832. Writes implementation skeletons for the <em>declared-only</em> slices of an Event Model —
///     slices with a <see cref="EventModelProvenance.Declared" /> claim and no <see cref="EventModelProvenance.Derived" />
///     one, which only a running host can tell apart, because no code for them exists yet.
/// </summary>
/// <remarks>
///     <para>
///         <b>Purely through <see cref="ISourceWriter" />.</b> Every file is rendered by JasperFx's
///         <see cref="SourceWriter" />, the same writer Wolverine's runtime code generation uses.
///     </para>
///     <para>
///         <b>Always Wolverine's store-agnostic style</b> (decided 2026-10-05 on jasperfx#962):
///         <c>[WriteModel]</c>, <c>Storage.StartStream</c>, <c>Storage.AppendEvents</c>, <c>[Entity]</c>,
///         <c>IStorageAction&lt;T&gt;</c> and <see cref="Persistence.EventSourcing.EventsToAppend" /> — never a
///         store-specific attribute or <c>MartenOps</c>/<c>PolecatOps</c>/<c>FisherOps</c> — so the scaffolded
///         code runs unchanged on the in-memory prototyping store and on Marten, Polecat or Fisher.
///     </para>
///     <para>
///         <b>The signature says what it emits wherever it can</b> (GH-4889): one event onto the stream the
///         slice loads is a <c>TEvent</c> return (GH-6649: <c>TEvent?</c> only when the model has an example of the command recording nothing). Where the return type erases the events —
///         <c>StartStream</c>, <c>AppendEvents</c>, <c>EventsToAppend</c>, <c>IEventStream&lt;T&gt;</c> — the
///         source generator reads them from the body instead (GH-4914, jasperfx#990), so no shape gets
///         <c>[Emits]</c>. A new stream's id is a version 7 Guid (GH-4888).
///     </para>
///     <para>
///         <b>Every command decides against something</b> (GH-4895). One <c>.Against&lt;T&gt;()</c> is a
///         <c>[WriteModel] T</c>; two or more are one <c>[WriteModel] IEventStream&lt;T&gt;</c> each, every
///         stream identified by its own <c>{Aggregate}Id</c> member of the command. A stream with no
///         aggregate type (GH-4892) is only for a slice that purely starts one; any other slice whose model
///         names no aggregate gets a TODO and a <see cref="ScaffoldNoticeKind.Warning" />, never an append to
///         an untyped stream.
///     </para>
///     <para>
///         <b>One file per slice</b> (GH-4891): a handler is appended to the file that declares its command
///         when that file exists, and otherwise written under <c>Features/{Chapter}/</c> in
///         <c>{RootNamespace}.{Chapter}</c>, the layout <c>bobcat import-event-model</c> writes, so a file the
///         scaffold adds sits beside the ones Bobcat wrote. A domain is not a folder.
///     </para>
///     <para>
///         <b>Never overwrites a file.</b> An implemented slice is not declared-only, so re-running is a
///         no-op; a planned file that already exists is reported and left alone; and an aggregate or view
///         stub that already exists is never rewritten — the report says which <c>Apply</c> methods to add
///         and in which file.
///     </para>
///     <para>
///         <b>What a declaration says, not a heuristic.</b> A stream is started because the slice declares
///         <c>.StartsStream&lt;T&gt;()</c>; an aggregate is a non-nullable <c>[WriteModel]</c> because the
///         slice declares <c>.Against&lt;T&gt;()</c>; and a slice whose trigger neither the declaration nor
///         the code reveals is reported as <see cref="ScaffoldNoticeKind.UnknownTrigger" /> rather than
///         guessed. A guard is written only for a refusal the slice declares with <c>Refuses("...")</c>
///         (GH-6006): the message in place, the rule a TODO; nothing is read out of a specification.
///     </para>
///     <para>
///         <b>A hole in the behaviour, never in the syntax.</b> Each method body says the shape to fill in
///         and throws, so one unfilled slice never stops the rest of the application from compiling — the
///         rule Bobcat's scaffolder learned (bobcat#226) before it was retired in favour of this one.
///     </para>
/// </remarks>
public static class SliceScaffolder
{
    /// <summary>
    ///     GH-6716. Where the JSON casing of a store's streamed responses (<c>StreamAggregate&lt;T&gt;</c> and the other
    ///     <c>Stream*</c> results), against the casing of the responses Wolverine serializes, is documented.
    /// </summary>
    public const string StreamResponseCasingDocs = "https://wolverinefx.net/guide/http/marten.html#json-casing-of-streamed-responses";

    /// <summary>The folder every scaffolded file is written under, as Bobcat's <c>ModelLayout</c> does.</summary>
    public const string FeaturesFolder = "Features";

    // GH-4928: every notice carries a stable code, which is what tooling such as Stoat groups and explains by
    private static ScaffoldNotice notice(string code, ScaffoldNoticeKind kind, string subject, string message, string? path = null)
        => new(kind, subject, message, path) { Code = code };

    /// <summary>Is this slice declared, with nothing derived from code behind it yet?</summary>
    /// <remarks>
    ///     GH-6703: code behind a slice is a handler, an HTTP endpoint or gRPC service, or a registered projection, which
    ///     claim its handler, its aggregates, its events or its view. What an endpoint says about a slice is not: a
    ///     listener receiving the slice's command (<c>ReceiveRawJson&lt;T&gt;()</c>, <c>DefaultIncomingMessage&lt;T&gt;()</c>),
    ///     the external system it names, and the trigger, pattern and slice Wolverine derives from them claim only
    ///     <see cref="EdgeRoles" />, so a declared translation whose listener is wired but whose handler is not written
    ///     yet is still declared-only, and the scaffold still writes its skeleton and its pending specifications.
    /// </remarks>
    public static bool IsDeclaredOnly(EventModelSliceDescriptor slice)
    {
        if (implementationRungs(slice).Any(x => x.Outranks(EventModelProvenance.Declared))) return false;
        return Enum.GetValues<EventModelRole>().Any(role => slice.ProvenanceFor(role) is not null);
    }

    /// <summary>Is there code behind this slice: a handler, an HTTP endpoint or gRPC service, or a registered projection?</summary>
    /// <remarks>
    ///     GH-6706: the rule <see cref="IsDeclaredOnly" /> applies, read the other way up for the EM Spec export's
    ///     <c>Done</c>. A role outside <see cref="EdgeRoles" /> claimed by the code (the derived rung) or seen in a running
    ///     system (the observed rung) implements the slice; a listener and the external system it names do not, so a
    ///     declared translation whose listener is wired but whose handler is not written yet is not implemented.
    /// </remarks>
    public static bool IsImplemented(EventModelSliceDescriptor slice)
        => implementationRungs(slice).Any(x => x.Rank() >= EventModelProvenance.Derived.Rank());

    /// <summary>The rungs that claim the roles only code behind a slice can claim: every role but <see cref="EdgeRoles" />.</summary>
    private static IEnumerable<EventModelProvenance> implementationRungs(EventModelSliceDescriptor slice)
    {
        foreach (var role in Enum.GetValues<EventModelRole>())
        {
            if (EdgeRoles.Contains(role)) continue;
            if (slice.ProvenanceFor(role) is { } rung) yield return rung;
        }
    }

    /// <summary>
    ///     GH-6703. The roles a source above the declaration can claim on a slice with no code behind it: what a listener,
    ///     an <c>ExternalSystem(...)</c> on an endpoint, and the translation slice Wolverine derives from them say -- the
    ///     trigger, the pattern, the command the listener reads, the external system and its events, the source -- and the
    ///     merge's own hotspots. None of them makes a declared slice implemented.
    /// </summary>
    internal static readonly IReadOnlySet<EventModelRole> EdgeRoles = new HashSet<EventModelRole>
    {
        EventModelRole.TriggerLabel,
        EventModelRole.TriggerType,
        EventModelRole.TriggerKind,
        EventModelRole.TriggerOrigin,
        EventModelRole.TriggeredBy,
        EventModelRole.Pattern,
        EventModelRole.CommandType,
        EventModelRole.ExternalSystems,
        EventModelRole.ExternalEvents,
        EventModelRole.Origin,
        EventModelRole.Hotspots
    };

    /// <summary>Plan the skeletons for every declared-only slice of <paramref name="model" />.</summary>
    /// <summary>
    ///     GH-4928. The plan as <c>wolverine scaffold --json</c> writes it, for tooling such as Stoat: every file with
    ///     how it is written (<c>write</c>, <c>insert</c> into an existing type, or <c>append</c> to the file
    ///     declaring a command), and every notice with its kind and stable <see cref="ScaffoldNotice.Code" />.
    /// </summary>
    public static string ToJson(ScaffoldPlan plan, string model, string output, bool dryRun)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("model", model);
            json.WriteString("output", output);
            json.WriteBoolean("dryRun", dryRun);

            json.WriteStartArray("files");
            foreach (var file in plan.Files)
            {
                json.WriteStartObject();
                json.WriteString("path", file.RelativePath);
                json.WriteString("mode", file.InsertInto is not null ? "insert" : file.AppendClass is not null ? "append" : file.Mode ?? "write");
                if ((file.InsertInto ?? file.AppendClass) is { } type) json.WriteString("type", type);
                json.WriteEndObject();
            }

            json.WriteEndArray();

            json.WriteStartArray("notices");
            foreach (var notice in plan.Notices)
            {
                json.WriteStartObject();
                json.WriteString("kind", notice.Kind.ToString());
                if (notice.Code is not null) json.WriteString("code", notice.Code);
                json.WriteString("subject", notice.Subject);
                json.WriteString("message", notice.Message);
                if (notice.Path is not null) json.WriteString("path", notice.Path);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static ScaffoldPlan Plan(EventModelDescriptor model, SliceScaffoldOptions options)
    {
        var context = new ScaffoldContext(model, options);

        foreach (var slice in model.Slices.Where(IsDeclaredOnly).OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            // GH-6047 (jasperfx#1308): a hint the definition marks .Inferred() is a guess. The slice is scaffolded
            // all the same, but the report says so first, under the code the import gave the same guess
            foreach (var finding in EventModelInferredHints.For(model, slice))
            {
                context.Notices.Add(notice(finding.Code, ScaffoldNoticeKind.Warning, slice.Name, finding.Message));
            }

            context.Scaffold(slice);
        }

        context.ScaffoldStateTypes();
        context.ScaffoldIdentityTypes();

        // GH-6621: loud, so first -- every slice against such an aggregate was scaffolded to append to a stream that
        // nothing starts
        var notices = StreamStartNotices(model).Concat(context.Notices).Concat(ForwardTriggerEventNotices(model, options)).ToList();
        return new ScaffoldPlan(context.Files, notices) { Validations = context.Validations };
    }

    /// <summary>
    ///     An automation reacting to an event that a slice of this model appends runs only if the event store forwards
    ///     appended events to Wolverine. When the host says it does not (<see cref="SliceScaffoldOptions.ForwardsEventsOnCommit" />
    ///     false), one notice names those events and their automations, and says how to turn forwarding on. Events the
    ///     automation consumes from an external system (<c>.On&lt;T&gt;().External("...")</c>) arrive on a listener and
    ///     need no forwarding.
    /// </summary>
    public static IReadOnlyList<ScaffoldNotice> ForwardTriggerEventNotices(EventModelDescriptor model, SliceScaffoldOptions options)
    {
        if (options.ForwardsEventsOnCommit != false) return [];

        var triggers = model.Slices
            .Where(IsDeclaredOnly)
            .Where(x => x.Pattern == SlicePattern.Automation)
            .SelectMany(automation => automation.ConsumedEvents
                .Where(e => automation.ExternalSystemFor(e) is null)
                .Select(e => (Automation: automation, Event: e, Appenders: model.Slices
                    .Where(x => !ReferenceEquals(x, automation) && x.EmittedEvents.Any(emitted => EventModelSliceDescriptor.SameType(emitted, e)))
                    .Select(x => x.Name)
                    .Distinct()
                    .ToList())))
            .Where(x => x.Appenders.Count > 0)
            .ToList();

        if (triggers.Count == 0) return [];

        var events = triggers.Select(x => x.Event.Name).Distinct().ToList();
        var lines = triggers
            .GroupBy(x => x.Event.Name)
            .Select(g => $"{g.Key} (appended by {string.Join(", ", g.First().Appenders.Select(a => $"'{a}'"))}; " +
                         $"reacted to by {string.Join(", ", g.Select(x => $"'{x.Automation.Name}'").Distinct())})");

        var message =
            $"the automations react to events this application appends -- {string.Join("; ", lines)} -- but the event store does not forward " +
            "appended events to Wolverine handlers, so those automations would never run. Turn forwarding on inside IntegrateWithWolverine(...): " +
            "m.UseFastEventForwarding = true; or forward the events through a subscription (PublishEventsToWolverine(...)), and then ignore this. " +
            $"The automation's pending specification acts with {(events.Count == 1 ? "the event" : "each event")} itself, so it passes either way: " +
            "a specification that acts on the slice appending the event is the one that proves the wiring.";

        return [new ScaffoldNotice(ScaffoldNoticeKind.Edit, "event forwarding", message) { Code = ScaffoldNoticeCodes.ForwardTriggerEvent }];
    }

    /// <summary>
    ///     7.2 rehearsal, F5: an event that creates <paramref name="aggregate" />'s stream -- <c>{Aggregate}Created</c>, or
    ///     one named for the aggregate and a creation word (<c>CartStarted</c>) -- which a start-or-append slice appends
    ///     only when the stream is missing.
    /// </summary>
    public static bool IsCreationEvent(string eventName, string aggregate)
        => eventName == aggregate + "Created" ||
           (eventName.StartsWith(aggregate, StringComparison.Ordinal) && CreationWords.Any(w => eventName.EndsWith(w, StringComparison.Ordinal)));

    private static readonly string[] CreationWords =
        ["Created", "Started", "Opened", "Registered", "Initiated", "Begun", "Began", "Launched", "Submitted", "Placed", "Added"];

    /// <summary>
    ///     GH-6621. One notice per aggregate a declared-only slice decides against whose stream no slice of the model
    ///     starts with <c>.StartsStream&lt;T&gt;()</c>. Stream starts are never inferred; the notice names the slice that
    ///     likely starts it -- the one emitting the aggregate's creation event -- for the model to declare.
    /// </summary>
    public static IReadOnlyList<ScaffoldNotice> StreamStartNotices(EventModelDescriptor model)
    {
        var notices = new List<ScaffoldNotice>();
        // GH-6649: a translation appending with Storage.AppendEvents<T> starts the stream itself when it is missing
        var aggregates = model.Slices.Where(IsDeclaredOnly)
            .Where(x => x.AggregateDeclaration != AggregateDeclaration.DeciderModel && !AppendsWithoutLoading(x))
            .SelectMany(x => x.AggregateTypes)
            .DistinctBy(x => x.Name)
            .ToList();

        foreach (var aggregate in aggregates)
        {
            if (model.Slices.Any(x => x.StartsStream is { } started && EventModelSliceDescriptor.SameType(started, aggregate))) continue;

            var likely = LikelyStreamStart(model, aggregate);
            var name = aggregate.Name;
            var message = likely is { } found
                ? $"no slice declares .StartsStream<{name}>(), so every slice against {name} was scaffolded to append to a stream that must exist already. " +
                  $"Stream starts are never inferred: '{found.Slice.Name}' emits {found.Event.Name}, so it most likely starts the {name} stream. " +
                  $"Declare .StartsStream<{name}>() on it (or on whichever slice does start it) and scaffold again."
                : $"no slice declares .StartsStream<{name}>(), so every slice against {name} was scaffolded to append to a stream that must exist already. " +
                  $"Stream starts are never inferred: declare .StartsStream<{name}>() on the slice that starts it and scaffold again.";

            notices.Add(new ScaffoldNotice(ScaffoldNoticeKind.Warning, $"{name} (aggregate)", message) { Code = ScaffoldNoticeCodes.StreamStartUndeclared });
        }

        return notices;
    }

    /// <summary>
    ///     GH-6621. The slice that most likely starts <paramref name="aggregate" />'s stream although none declares it: one
    ///     deciding against it that emits its creation event -- <c>{Aggregate}Created</c>, else an event named for its
    ///     aggregate and a creation word, else any event with a creation word, first-declared first.
    /// </summary>
    public static (EventModelSliceDescriptor Slice, TypeDescriptor Event)? LikelyStreamStart(EventModelDescriptor model, TypeDescriptor aggregate)
    {
        var candidates = model.Slices
            .Where(x => x.AggregateTypes.Any(a => EventModelSliceDescriptor.SameType(a, aggregate)))
            .SelectMany(x => x.EmittedEvents.Select(e => (Slice: x, Event: e)))
            .ToList();

        bool creation(string name) => CreationWords.Any(w => name.EndsWith(w, StringComparison.Ordinal));

        var match = candidates.FirstOrDefault(x => x.Event.Name == aggregate.Name + "Created");
        if (match.Slice is null) match = candidates.FirstOrDefault(x => x.Event.Name.StartsWith(aggregate.Name, StringComparison.Ordinal) && creation(x.Event.Name));
        if (match.Slice is null) match = candidates.FirstOrDefault(x => x.Event.Name.EndsWith("Created", StringComparison.Ordinal));

        return match.Slice is null ? null : match;
    }

    /// <summary>
    ///     GH-4891. Append a planned handler class to the existing source file that declares its command:
    ///     the missing usings go after the file's own, and the class at the end of the file -- inside a
    ///     namespace block of its own when the file does not use a file-scoped namespace. Returns null,
    ///     changing nothing, when the file already declares the class.
    /// </summary>
    /// <summary>
    ///     GH-4898. Insert planned members -- the missing <c>Apply</c> methods -- at the end of the existing class
    ///     <see cref="ScaffoldFile.InsertInto" /> names, adding the usings they need. Returns null, changing
    ///     nothing, when the class is not there or has no body to insert into (a positional record), so the
    ///     caller says what to add by hand instead.
    /// </summary>
    public static string? InsertInto(string existing, ScaffoldFile file)
    {
        if (file.InsertInto is null) throw new ArgumentException("The file is not a planned insert.", nameof(file));

        var newline = existing.Contains("\r\n") ? "\r\n" : "\n";
        var text = existing.Replace("\r\n", "\n");

        var declaration = Regex.Match(text, $@"\b(class|record|struct)\s+{Regex.Escape(file.InsertInto)}\b");
        if (!declaration.Success) return null;

        var lineStart = text.LastIndexOf('\n', declaration.Index) + 1;
        var indent = new string(text.Skip(lineStart).TakeWhile(char.IsWhiteSpace).ToArray());

        // GH-6714: the attributes the class lacks, each on a line of its own above the declaration
        var attributes = file.Attributes.Where(x => !hasAttribute(text, lineStart, declaration.Index, x)).ToList();
        if (attributes.Count > 0)
        {
            var lines = string.Concat(attributes.Select(x => $"{indent}[{x}]\n"));
            text = text[..lineStart] + lines + text[lineStart..];
            declaration = Regex.Match(text, $@"\b(class|record|struct)\s+{Regex.Escape(file.InsertInto)}\b");
            lineStart += lines.Length;
        }
        var members = string.Join("\n", file.Code.Replace("\r\n", "\n").TrimEnd().Split('\n')
            .Select(x => x.Length == 0 ? x : indent + "    " + x));

        // The body's opening brace. A positional record with no body ends in ';' first: it gets one
        var open = -1;
        for (var i = declaration.Index; i < text.Length; i++)
        {
            if (text[i] == ';')
            {
                if (declaration.Groups[1].Value != "record") return null;
                return withUsings(text[..i].TrimEnd() + "\n" + indent + "{\n" + members + "\n" + indent + "}" + text[(i + 1)..], file, newline);
            }

            if (text[i] == '{')
            {
                open = i;
                break;
            }
        }

        if (open < 0 || closingBrace(text, open) is not { } close) return null;

        // A body written on one line -- { public Guid Id { get; set; } } -- is opened up first
        var body = text[(open + 1)..close];
        if (!body.Contains('\n'))
        {
            var reflowed = text[..open].TrimEnd() + "\n" + indent + "{"
                           + (body.Trim().Length > 0 ? "\n" + indent + "    " + body.Trim() : "")
                           + "\n" + indent + "}";
            text = reflowed + text[(close + 1)..];
            open = text.IndexOf('{', declaration.Index);
            close = closingBrace(text, open)!.Value;
        }

        var before = text[..close].TrimEnd();
        var inserted = before + (before.EndsWith('{') ? "\n" : "\n\n") + members + "\n" + indent + text[close..];
        return withUsings(inserted, file, newline);
    }

    // Whether the declaration already carries the attribute: before it on its line, or on a line of attributes above it
    private static bool hasAttribute(string text, int lineStart, int declaration, string attribute)
    {
        var pattern = new Regex($@"\[\s*(?:[\w.]+\.)?{Regex.Escape(attribute)}(?:Attribute)?\b");
        if (pattern.IsMatch(text[lineStart..declaration])) return true;

        var end = lineStart - 1;
        while (end > 0)
        {
            var start = text.LastIndexOf('\n', end - 1) + 1;
            var line = text[start..end].Trim();
            if (!line.StartsWith('[') && !line.StartsWith("//", StringComparison.Ordinal)) break;

            // A comment that names the attribute ("[BoundaryAggregate] goes on once it has Apply methods") is no attribute
            if (line.StartsWith('[') && pattern.IsMatch(line)) return true;
            end = start - 1;
        }

        return false;
    }

    private static string withUsings(string inserted, ScaffoldFile file, string newline)
    {
        var lines = inserted.Split('\n').ToList();
        var fileScoped = lines.Select(x => Regex.Match(x, @"^\s*namespace\s+([\w.]+)\s*;")).FirstOrDefault(x => x.Success);
        var ownNamespace = fileScoped?.Groups[1].Value;
        var missing = file.Usings
            .Where(u => u != ownNamespace)
            .Where(u => !lines.Any(x => Regex.IsMatch(x, $@"^\s*using\s+{Regex.Escape(u)}\s*;")))
            .Select(u => $"using {u};")
            .ToList();

        if (missing.Count > 0)
        {
            var lastUsing = lines.FindLastIndex(x => Regex.IsMatch(x, @"^\s*using\s+[\w.]+\s*;"));
            if (lastUsing < 0) missing.Add("");
            var at = lastUsing >= 0
                ? lastUsing + 1
                : Math.Max(0, lines.FindIndex(x => x.Trim().Length > 0 && !x.TrimStart().StartsWith("//")));
            lines.InsertRange(at, missing);
        }

        return string.Join(newline, lines);
    }

    // The '}' matching the '{' at open, skipping braces inside strings, characters and comments
    private static int? closingBrace(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                i = text.IndexOf('\n', i) is var end and >= 0 ? end : text.Length;
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i = text.IndexOf("*/", i + 2, StringComparison.Ordinal) is var end and >= 0 ? end + 1 : text.Length;
                continue;
            }

            if (c is '"' or '\'')
            {
                for (i++; i < text.Length && text[i] != c; i++)
                {
                    if (text[i] == '\\') i++;
                }

                continue;
            }

            if (c == '{') depth++;
            if (c == '}' && --depth == 0) return i;
        }

        return null;
    }

    public static string? AppendTo(string existing, ScaffoldFile file)
    {
        if (file.AppendClass is null) throw new ArgumentException("The file is not a planned append.", nameof(file));

        if (Regex.IsMatch(existing, $@"\bclass\s+{Regex.Escape(file.AppendClass)}\b")) return null;

        var newline = existing.Contains("\r\n") ? "\r\n" : "\n";
        var lines = existing.Replace("\r\n", "\n").Split('\n').ToList();

        var fileScoped = lines.Select(x => Regex.Match(x, @"^\s*namespace\s+([\w.]+)\s*;")).FirstOrDefault(x => x.Success);
        var blockScoped = !fileScoped?.Success ?? lines.Any(x => Regex.IsMatch(x, @"^\s*namespace\s+[\w.]+\s*(\{|$)"));
        var ownNamespace = fileScoped?.Groups[1].Value ?? file.Namespace;

        var missing = file.Usings
            .Where(u => u != ownNamespace)
            .Where(u => !lines.Any(x => Regex.IsMatch(x, $@"^\s*using\s+{Regex.Escape(u)}\s*;")))
            .Select(u => $"using {u};")
            .ToList();

        if (missing.Count > 0)
        {
            var lastUsing = lines.FindLastIndex(x => Regex.IsMatch(x, @"^\s*using\s+[\w.]+\s*;"));
            if (lastUsing < 0) missing.Add("");
            var at = lastUsing >= 0
                ? lastUsing + 1
                : Math.Max(0, lines.FindIndex(x => x.Trim().Length > 0 && !x.TrimStart().StartsWith("//")));
            lines.InsertRange(at, missing);
        }

        while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
        lines.Add("");

        var body = file.Code.Replace("\r\n", "\n").TrimEnd().Split('\n');
        if (blockScoped && file.Namespace is not null)
        {
            lines.Add($"namespace {file.Namespace}");
            lines.Add("{");
            lines.AddRange(body.Select(x => x.Length == 0 ? x : "    " + x));
            lines.Add("}");
        }
        else
        {
            lines.AddRange(body);
        }

        lines.Add("");
        return string.Join(newline, lines);
    }

    /// <summary>PascalCase identifier for a slice or domain name: <c>OrderPlaced (Billing)</c> → <c>OrderPlacedBilling</c>.</summary>
    public static string IdentifierFor(string name)
    {
        var builder = new StringBuilder();
        foreach (var word in name.Split(c => !char.IsLetterOrDigit(c)))
        {
            if (word.Length == 0) continue;
            builder.Append(char.ToUpperInvariant(word[0])).Append(word.AsSpan(1));
        }

        var identifier = builder.ToString();
        return identifier.Length == 0 || char.IsDigit(identifier[0]) ? "_" + identifier : identifier;
    }

    /// <summary>
    ///     GH-6666. Whether the bare name <paramref name="name" />, written in code inside namespace <paramref name="scope" />,
    ///     would bind to a namespace rather than to the type: C# looks a simple name up in the enclosing namespaces,
    ///     innermost first, before any using directive, and a namespace of that name inside one of them -- a chapter
    ///     <c>Cart</c> beside the aggregate <c>Cart</c> -- is found first (CS0118). That is any segment of
    ///     <paramref name="scope" /> itself, or any of <paramref name="namespaces" /> directly inside an enclosing one. Code
    ///     the scaffold writes names such a type <c>global::</c>-qualified (<see cref="GlobalName" />).
    /// </summary>
    /// <param name="name">The type's simple name.</param>
    /// <param name="scope">The namespace the code is in; null or empty for the global namespace.</param>
    /// <param name="namespaces">The other namespaces the compilation has, as far as the scaffold knows them.</param>
    public static bool NamesANamespace(string name, string? scope, IEnumerable<string> namespaces)
    {
        if (string.IsNullOrEmpty(name)) return false;

        scope ??= "";
        var known = namespaces.Append(scope).Where(x => x.Length > 0).ToList();

        // A namespace exists when it, or one inside it, is known
        bool exists(string ns) => known.Any(x => x == ns || x.StartsWith(ns + ".", StringComparison.Ordinal));

        var enclosing = scope;
        while (true)
        {
            if (exists(enclosing.Length == 0 ? name : enclosing + "." + name)) return true;
            if (enclosing.Length == 0) return false;

            var dot = enclosing.LastIndexOf('.');
            enclosing = dot < 0 ? "" : enclosing[..dot];
        }
    }

    /// <summary>GH-6666. <paramref name="name" /> in <paramref name="ns" />, written so no namespace can shadow it: <c>global::Shop.Carts.Cart</c>.</summary>
    public static string GlobalName(string name, string? ns)
        => string.IsNullOrEmpty(ns) ? $"global::{name}" : $"global::{ns}.{name}";

    /// <summary>
    /// GH-6602. Whether the scaffold writes an automation as two handlers: one for the events it reacts to, issuing the
    /// command the slice declares (<c>.Command&lt;T&gt;()</c>, a type other than those events), and one for that command,
    /// which decides -- against the aggregate (<c>.Against&lt;T&gt;()</c>), starting a stream, through a DCB decider model or
    /// appending what the slice emits, with a guard per declared refusal -- exactly as a command slice's handler would. The
    /// event need not identify the stream, so it is never given <c>[WriteModel]</c>. <c>scaffold --pending-specs</c> asks
    /// the same, so the automation's specification receives the event and expects the command it caused.
    /// </summary>
    public static bool HandsItsDecisionToACommand(EventModelSliceDescriptor slice)
    {
        var pattern = slice.Pattern ?? (slice.ConsumedEvents.Count > 0 ? SlicePattern.Automation
            : slice.CommandType is not null ? SlicePattern.Command : (SlicePattern?)null);
        if (pattern != SlicePattern.Automation || slice.ConsumedEvents.Count == 0) return false;
        if (slice.CommandType is not { } command || slice.ConsumedEvents.Any(x => EventModelSliceDescriptor.SameType(x, command))) return false;

        return slice.AggregateTypes.Count > 0 || slice.StartsStream is not null || slice.DeciderModel is not null ||
               slice.AggregateDeclaration == AggregateDeclaration.DeciderModel || slice.EmittedEvents.Count > 0;
    }

    /// <summary>
    ///     GH-6684. Does a refusal of the slice's command record nothing, rather than refuse? It does for a command only an
    ///     automation issues -- an <c>Automation(...).Command&lt;T&gt;()</c> slice, which no HTTP endpoint, person, external
    ///     system or other command slice issues -- that decides against state it loads. The automation reads its to-do list
    ///     before the command runs, so a refusal there is a race (the cart was submitted in between), not a caller to answer:
    ///     thrown, it would only put the message in the error queue. So the handler's guard returns nothing to append, and
    ///     <c>scaffold --pending-specs</c> asks the same, so the refusal's specification expects no events. A stream start
    ///     keeps its throw, having no state to race against.
    /// </summary>
    public static bool RefusalRecordsNothing(EventModelDescriptor model, EventModelSliceDescriptor slice)
    {
        static bool automation(EventModelSliceDescriptor x)
            => (x.Pattern ?? (x.ConsumedEvents.Count > 0 ? SlicePattern.Automation : null)) == SlicePattern.Automation;

        if (slice.RejectionReasons.Count == 0 || !automation(slice) || slice.CommandType is not { } command) return false;
        if (slice.TriggerKind is TriggerKind.Http or TriggerKind.Grpc or TriggerKind.External or TriggerKind.Human ||
            slice.IsTriggeredByHuman())
        {
            return false;
        }

        if (slice.StartsStream is not null && !slice.StartsOrAppends) return false;

        // Another slice that handles the command itself -- an endpoint, a person's command, a translation -- issues it too
        return !model.Slices.Any(x => !ReferenceEquals(x, slice) && x.CommandType is { } other &&
                                      EventModelSliceDescriptor.SameType(other, command) && !automation(x));
    }

    /// <summary>
    ///     GH-6649 (GH-6647). Is a return type the scaffold writes, by its name in the code, one Wolverine.HTTP never
    ///     writes as a response body, so an endpoint returning it first answers 204 without <c>[EmptyResponse]</c>? The
    ///     scaffold writes text, not types, so this mirrors Wolverine.HTTP's <c>HttpChain.IsNonBodyReturnType</c> for
    ///     the types it writes: <c>EventsToAppend</c>, a store's <c>Events</c>, <c>OutgoingMessages</c> and the side
    ///     effects (<c>StartStream</c>, <c>AppendEvents</c>, <c>AppendEvents&lt;T&gt;</c>, <c>IStorageAction&lt;T&gt;</c>,
    ///     <c>UnitOfWork&lt;T&gt;</c>), all <c>IWolverineReturnType</c>s, and an untyped collection of cascading messages.
    /// </summary>
    public static bool IsNonBodyReturn(string returnType)
    {
        var type = returnType.TrimEnd('?');
        var name = type.Split('<')[0];
        return name is "EventsToAppend" or "Events" or "OutgoingMessages" or "StartStream" or "AppendEvents" or "IStorageAction"
                   or "UnitOfWork" or "object[]"
               || type == "IEnumerable<object>";
    }

    /// <summary>
    ///     GH-6649 (GH-6648). Does the slice's handler append its events without loading the aggregate? A Translation records
    ///     what another system reports, as reported: it decides nothing against the aggregate's state, so a <c>[WriteModel] T</c>
    ///     it never reads is only a load (and, for the first report, a missing stream). Such a handler returns
    ///     <c>Storage.AppendEvents&lt;T&gt;(id, ...)</c> instead, which starts the stream when it is missing. Only for a
    ///     translation that appends to one aggregate's stream and declares no refusal (a refusal is a decision on state). A
    ///     translation declared <c>StartsOrAppendsTo&lt;T&gt;()</c> (F5) keeps F5's shape when it emits the stream's creation
    ///     event, which it appends only when the loaded stream is null; one that emits none never reads the aggregate either.
    ///     <c>scaffold --pending-specs</c> asks the same, so such a translation's specification arranges no stream. An
    ///     automation keeps its <c>[WriteModel]</c>: nothing in the model says it does not decide on the aggregate.
    /// </summary>
    public static bool AppendsWithoutLoading(EventModelSliceDescriptor slice) => AppendedStreamOf(slice) is not null;

    /// <summary>GH-6649. The aggregate whose stream a translation appends to without loading it; null when it loads it.</summary>
    public static TypeDescriptor? AppendedStreamOf(EventModelSliceDescriptor slice)
    {
        var pattern = slice.Pattern ?? (slice.ConsumedEvents.Count > 0 ? SlicePattern.Automation
            : slice.CommandType is not null ? SlicePattern.Command : (SlicePattern?)null);
        if (pattern != SlicePattern.Translation) return null;
        if (slice.RejectionReasons.Count > 0 || slice.EmittedEvents.Count == 0) return null;
        if (slice.DeciderModel is not null || slice.AggregateDeclaration == AggregateDeclaration.DeciderModel) return null;

        TypeDescriptor? stream;
        if (slice.StartsOrAppends && slice.StartsStream is { } started)
        {
            stream = started;
            if (slice.EmittedEvents.Any(x => IsCreationEvent(x.Name, started.Name))) return null;
        }
        else if (slice.StartsStream is null && slice.AggregateTypes.Count == 1)
        {
            stream = slice.AggregateTypes[0];
        }
        else
        {
            return null;
        }

        // Nothing else to decide against
        return slice.AggregateTypes.All(x => EventModelSliceDescriptor.SameType(x, stream)) ? stream : null;
    }

    /// <summary>
    /// Whether the scaffold writes a command or query slice with this trigger as an HTTP endpoint rather than a handler:
    /// an <see cref="TriggerKind.Http"/> trigger, or a person's (<see cref="TriggerKind.Human"/>, a screen, which is where
    /// <c>write-specs --acts board</c> posts its examples, GH-6085), in an application that maps Wolverine HTTP endpoints.
    /// <c>scaffold --pending-specs</c> asks the same, so a skeleton's act reaches what the scaffold wrote.
    /// </summary>
    public static bool ScaffoldsHttp(TriggerKind? trigger, bool wolverineHttp)
        => wolverineHttp && trigger is TriggerKind.Http or TriggerKind.Human;

    /// <summary>The route a scaffolded HTTP endpoint is given: <c>ConfirmAppointment</c> → <c>/api/confirm-appointment</c>.</summary>
    public static string RouteFor(string identifier)
    {
        var builder = new StringBuilder("/api/");
        for (var i = 0; i < identifier.Length; i++)
        {
            var c = identifier[i];
            if (char.IsUpper(c) && i > 0 && !char.IsUpper(identifier[i - 1])) builder.Append('-');
            builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }

    /// <summary>
    ///     GH-6370. The route a slice's name declares, when the name is a GET and a route -- <c>Query&lt;T&gt;("GET /api/availability")</c>,
    ///     the name Wolverine gives the slice an HTTP endpoint derives -- else null.
    /// </summary>
    public static string? RouteNamedBy(string sliceName)
    {
        var match = Regex.Match(sliceName ?? string.Empty, @"^\s*GET\s+(/\S*)\s*$", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    ///     GH-6670. The route the scaffold gives the GET of a Query slice it writes as an HTTP endpoint: the slice's own,
    ///     declared on its trigger or as its name (<c>Query&lt;T&gt;("GET /api/availability")</c>, GH-6370), else
    ///     <c>/api/{read-model}/{id}</c> for the first read model it reads -- the route a scaffolded stream start's
    ///     <c>Location</c> points at. Null for a slice that reads nothing and declares no route. The Event Model joins a
    ///     declared Query to the GET the code derives at this route (<see cref="EventModelSliceAlignment" />), so the
    ///     endpoint the scaffold wrote claims the slice it was written for.
    /// </summary>
    public static string? QueryRouteFor(EventModelSliceDescriptor slice)
        => slice.TriggerOrigin?.HttpRoute is { Length: > 0 } declared ? declared
            : RouteNamedBy(slice.Name)
              ?? (slice.ReadsFrom.Count > 0 ? RouteFor(IdentifierFor(slice.ReadsFrom[0].Name)) + "/{id}" : null);

    // GH-6621: the words an event that records a failure is named with
    private static readonly string[] FailureWords = ["Failed", "Failure", "Rejected", "Refused", "Denied", "Declined", "Errored", "TimedOut"];

    /// <summary>
    ///     GH-6621. Whether an event records that the slice failed -- <c>CartPublicationFailed</c> -- rather than succeeded:
    ///     the alternative to the slice's success, never appended beside it, so the skeleton's shape and the pending
    ///     specifications keep the two apart.
    /// </summary>
    public static bool IsFailureEvent(string name) => FailureWords.Any(x => name.Contains(x, StringComparison.Ordinal));

    /// <summary>
    ///     GH-6621. The lifecycle the model declares for a view (<c>View&lt;T&gt;().Inline()/.Async()/.Live()</c>), read off
    ///     the View slice that produces it; null when nothing declares one.
    /// </summary>
    public static ScaffoldViewLifecycle? DeclaredLifecycleOf(EventModelDescriptor model, TypeDescriptor view)
        => model.Slices
                .Where(x => x.ViewLifecycle is not null && x.ReadModelTypes.Any(v => EventModelSliceDescriptor.SameType(v, view)))
                .Select(x => x.ViewLifecycle)
                .FirstOrDefault() switch
            {
                ViewLifecycle.Inline => ScaffoldViewLifecycle.Inline,
                ViewLifecycle.Async => ScaffoldViewLifecycle.Async,
                ViewLifecycle.Live => ScaffoldViewLifecycle.Live,
                _ => null
            };

    /// <summary>
    ///     GH-6509. The raw type of an aggregate's stream id, which a store's <c>StartStream</c> and a specification's
    ///     <c>GivenEvents</c> take, read the way the scaffold reads the stream's identity (GH-4883): the
    ///     <c>IdentifiedBy&lt;TId&gt;()</c> the model declares, else the <c>Id</c> of the aggregate class that already exists,
    ///     unwrapped when it is a strong-typed id, else <see cref="string" /> when the application's event store keys streams
    ///     by a string (<paramref name="streamIdentity" />, GH-6531). A stream keyed by a <see cref="string" /> takes a key
    ///     the command carries; the answer is <see cref="Guid" /> when nothing says otherwise, including a declared identity
    ///     type the scaffold writes itself. <c>scaffold --pending-specs</c> asks it, so a specification arranges the stream
    ///     the way its handler starts it.
    /// </summary>
    public static Type StreamKeyOf(EventModelDescriptor model, TypeDescriptor aggregate, Func<TypeDescriptor, Type?> resolveType,
        JasperFx.Events.StreamIdentity? streamIdentity = null)
        => ScaffoldContext.KnownIdentityOf(model, aggregate, resolveType, streamIdentity).Type is { } type
            ? ScaffoldContext.RawIdentityOf(type)
            : typeof(Guid);

    private static string[] Split(this string text, Func<char, bool> separator)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var c in text)
        {
            if (separator(c))
            {
                words.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        words.Add(current.ToString());
        return words.ToArray();
    }

    private sealed class ScaffoldContext
    {
        private readonly SliceScaffoldOptions _options;

        // Name-only types are stubbed once, in the first file that needs them
        private readonly HashSet<string> _stubbed = new(StringComparer.Ordinal);

        // GH-6666: the namespace each name-only type was stubbed in
        private readonly Dictionary<string, string> _stubNamespaces = new(StringComparer.Ordinal);

        // GH-6666: every namespace the application will have, as far as the scaffold knows: the ones its new files go in
        // and the ones the model's existing types are in
        private List<string>? _namespaces;

        // Aggregates and views the scaffolded slices need Apply methods on, with the events to apply
        private readonly Dictionary<string, StateType> _stateTypes = new(StringComparer.Ordinal);

        // Aggregates and views get a class of their own, so they are never stubbed as a record
        private readonly HashSet<string> _stateTypeNames = new(StringComparer.Ordinal);

        private readonly EventModelDescriptor _model;

        public ScaffoldContext(EventModelDescriptor model, SliceScaffoldOptions options)
        {
            _options = options;
            _model = model;

            foreach (var slice in model.Slices.Where(IsDeclaredOnly))
            {
                foreach (var aggregate in slice.AggregateTypes) _stateTypeNames.Add(aggregate.Name);
                if (slice.StartsStream is { } stream) _stateTypeNames.Add(stream.Name);
                // A DCB decider model gets its Apply methods like an aggregate, so it is never stubbed as a record
                if (slice.DeciderModel is { } decider) _stateTypeNames.Add(decider.Name);
                if (slice.Pattern == SlicePattern.View)
                {
                    foreach (var view in slice.ReadModelTypes) _stateTypeNames.Add(view.Name);
                }
            }

            // Every slice, scaffolded or not: whatever starts a stream is the first event its aggregate
            // and views see
            foreach (var slice in model.Slices)
            {
                if (slice.StartsStream is not null) _startingEvents.AddRange(slice.EmittedEvents);
            }

            // GH-4883: a name-only command or event of an aggregate with a non-Guid identity is stubbed with
            // the member that carries it, so [WriteModel] can find the stream and the shapes compile
            foreach (var slice in model.Slices.Where(IsDeclaredOnly)) planIdentityMembers(slice);
        }

        // The events that start a stream: Apply methods for them come first, and a record builds itself
        // from them with a static Create
        private readonly List<TypeDescriptor> _startingEvents = new();

        private bool isStarting(TypeDescriptor e)
            => _startingEvents.Any(x => EventModelSliceDescriptor.SameType(x, e));

        public List<ScaffoldFile> Files { get; } = new();
        public List<ScaffoldNotice> Notices { get; } = new();
        public List<ScaffoldValidation> Validations { get; } = new();

        /// <summary>
        ///     GH-6666. Whether a bare <paramref name="name" /> in code in <paramref name="scope" /> binds to one of the
        ///     application's namespaces -- a chapter's, or one the model's types are in -- rather than to the type.
        /// </summary>
        public bool NamesANamespace(string name, string scope)
        {
            _namespaces ??= model().ToList();
            return SliceScaffolder.NamesANamespace(name, scope, _namespaces);

            IEnumerable<string> model()
            {
                yield return _options.RootNamespace;
                foreach (var slice in _model.Slices.Where(IsDeclaredOnly)) yield return homeOf(slice).Namespace;

                var types = _model.Aggregates.Select(x => x.Type).Concat(_model.Slices.SelectMany(typesOf));
                foreach (var type in types.DistinctBy(x => x.Name))
                {
                    if (_options.ResolveType(type)?.Namespace is { Length: > 0 } ns) yield return ns;
                }
            }

            static IEnumerable<TypeDescriptor> typesOf(EventModelSliceDescriptor slice)
            {
                if (slice.CommandType is { } command) yield return command;
                if (slice.StartsStream is { } started) yield return started;
                if (slice.DeciderModel is { } decider) yield return decider;
                foreach (var type in slice.AggregateTypes.Concat(slice.ReadModelTypes).Concat(slice.EmittedEvents)
                             .Concat(slice.PublishedMessages).Concat(slice.ConsumedEvents).Concat(slice.ReadsFrom))
                {
                    yield return type;
                }
            }
        }

        /// <summary>GH-6666. The namespace a name-only type is declared in: the file that stubbed it, or its aggregate's or view's home.</summary>
        public string? NamespaceOfNameOnly(string name)
            => _stubNamespaces.TryGetValue(name, out var stubbed) ? stubbed
                : _stateTypes.TryGetValue(name, out var state) ? state.Home.Namespace
                : null;

        public void Scaffold(EventModelSliceDescriptor slice)
        {
            var pattern = slice.Pattern ?? (slice.ConsumedEvents.Count > 0 ? SlicePattern.Automation
                : slice.CommandType is not null ? SlicePattern.Command : (SlicePattern?)null);

            switch (pattern)
            {
                case SlicePattern.View:
                    scaffoldView(slice);
                    break;

                case SlicePattern.Automation:
                    scaffoldAutomation(slice);
                    break;

                case SlicePattern.Command:
                    scaffoldCommand(slice);
                    break;

                case SlicePattern.Query:
                    scaffoldQuery(slice);
                    break;

                case SlicePattern.Translation:
                    scaffoldTranslation(slice);
                    break;

                default:
                    Notices.Add(notice(ScaffoldNoticeCodes.NothingToScaffold, ScaffoldNoticeKind.Skipped, slice.Name,
                        pattern is null
                            ? "the slice declares no pattern, command or trigger, so there is nothing to scaffold. Declare it with Command<T>(), Automation(...).On<T>(), View<T>() or Query<T>()."
                            : $"{pattern} slices are not scaffolded."));
                    break;
            }
        }

        private void scaffoldCommand(EventModelSliceDescriptor slice)
        {
            if (slice.CommandType is null)
            {
                Notices.Add(notice(ScaffoldNoticeCodes.NoCommandType, ScaffoldNoticeKind.Skipped, slice.Name,
                    "the Command slice declares no command type. Declare it with .Command<T>() or .Command(\"Name\")."));
                return;
            }

            switch (slice.TriggerKind)
            {
                case TriggerKind.Http when !_options.WolverineHttp:
                    httpUnavailable(slice);
                    break;

                case TriggerKind.Http:
                    writeCommand(slice, http: true);
                    break;

                case TriggerKind.MessageHandler:
                case TriggerKind.JobScheduler:
                    writeCommand(slice, http: false);
                    break;

                case TriggerKind.Human when _options.WolverineHttp:
                    // GH-6085: a person on a board acts through a screen, and write-specs' default (--acts board,
                    // GH-6004) POSTs a screen-triggered command at RouteFor(command), "the route scaffold writes for
                    // it". So the endpoint at that route is what the generated specs can reach. GH-4884 made this a
                    // message handler when the generated specs still sent every command through the bus.
                    writeCommand(slice, http: true,
                        note: " Triggered by a person (TriggerKind.Human), so it is scaffolded as the HTTP endpoint a screen posts to, at the route write-specs --acts board posts to; declare .TriggeredBy(TriggerKind.MessageHandler) instead for a message handler the UI sends.");
                    break;

                case TriggerKind.Human:
                    writeCommand(slice, http: false,
                        note: " Triggered by a person (TriggerKind.Human), and the application maps no Wolverine HTTP endpoints, so it is scaffolded as a message handler the UI sends to. Specs from write-specs --acts board post to it: write them with --acts message, or reference WolverineFx.Http, call AddWolverineHttp() and MapWolverineEndpoints(), and scaffold again.");
                    break;

                case TriggerKind.Grpc:
                    Notices.Add(notice(ScaffoldNoticeCodes.GrpcNotScaffolded, ScaffoldNoticeKind.Skipped, slice.Name,
                        $"gRPC services are not scaffolded. Write the RPC by hand; it forwards {slice.CommandType.Name} to the message bus."));
                    break;

                case null:
                    Notices.Add(notice(ScaffoldNoticeCodes.UnknownTrigger, ScaffoldNoticeKind.UnknownTrigger, slice.Name,
                        $"trigger Unknown -- no HTTP endpoint, message handler or gRPC service handles {slice.CommandType.Name} yet, and the declaration does not say which it will be. Declare .TriggeredBy(TriggerKind.Http) or .TriggeredBy(TriggerKind.MessageHandler) and run the scaffold again."));
                    break;

                default:
                    Notices.Add(notice(ScaffoldNoticeCodes.TriggerNotScaffolded, ScaffoldNoticeKind.Skipped, slice.Name,
                        $"{slice.TriggerKind} triggers are not scaffolded."));
                    break;
            }
        }

        // GH-7024: a Command slice against an event-sourced actor is the actor's to decide
        private void writeCommand(EventModelSliceDescriptor slice, bool http, string? note = null)
        {
            if (eventSourcedActorOf(slice) is { } actor)
            {
                writeActorCommand(slice, actor.Descriptor, actor.Type, http, note);
                return;
            }

            writeSlice(slice, slice.CommandType!, http, note);
        }

        /// <summary>
        ///     GH-7024. The one stream a slice decides against or starts, when it is an existing <c>EventSourcedActor</c>.
        ///     A DCB slice, or one against several streams, is never an actor's.
        /// </summary>
        private (TypeDescriptor Descriptor, Type Type)? eventSourcedActorOf(EventModelSliceDescriptor slice)
        {
            if (slice.AggregateDeclaration == AggregateDeclaration.DeciderModel || slice.DeciderModel is not null) return null;

            var streams = slice.AggregateTypes.Concat(slice.StartsStream is { } started ? [started] : Array.Empty<TypeDescriptor>())
                .DistinctBy(x => x.Name).ToList();
            if (streams.Count != 1) return null;

            return _options.ResolveType(streams[0]) is { } type && ActorTypes.IsEventSourcedActorType(type)
                ? (streams[0], type)
                : null;
        }

        /// <summary>
        ///     GH-7024. A Command slice declared against an event-sourced actor. The actor decides, in its own mailbox on the
        ///     node that owns it: the command gets a <c>Handle</c> method on the actor (<c>Start</c> when it starts the
        ///     actor's stream, <c>StartOrHandle</c> when it starts or appends to it) returning the events the actor appends.
        ///     Over HTTP an endpoint cascades the command to the actor and answers 202 Accepted. A message needs no handler of
        ///     its own: Wolverine routes it to the actor, and a message type an actor handles can't be handled by anything
        ///     else.
        /// </summary>
        private void writeActorCommand(EventModelSliceDescriptor slice, TypeDescriptor actorDescriptor, Type actor, bool http,
            string? note)
        {
            var command = slice.CommandType!;
            var identifier = IdentifierFor(slice.Name);
            var className = identifier + "Endpoint";

            // The endpoint goes where any slice's handler goes: into the file declaring the command when there is one
            var appendTo = http ? appendTargetFor(slice, command) : null;
            var path = appendTo ?? pathFor(slice, identifier);
            if (http && appendTo is null && _options.FileExists(path))
            {
                Notices.Add(notice(ScaffoldNoticeCodes.FileExists, ScaffoldNoticeKind.Exists, slice.Name,
                    "the file already exists and was left exactly as it is.", path));
                return;
            }

            // The actor folds what it appends, like any aggregate
            planEmittedEvents(slice);

            var file = new SliceFile(this, appendTo is null ? namespaceFor(slice) : null,
                appendTo is null ? null : namespaceOf(slice, command));

            // Stub what exists by name only first, so the actor's method knows where those types are declared
            var commandName = file.Use(command);
            foreach (var type in slice.EmittedEvents.Concat(slice.PublishedMessages)) file.Use(type);

            var starts = slice.StartsStream is { } started && EventModelSliceDescriptor.SameType(started, actorDescriptor);
            var methodName = !starts ? SagaChain.Handle : slice.StartsOrAppends ? SagaChain.StartOrHandle : SagaChain.Start;
            var routing = http
                ? $" The {className} endpoint sends it {command.Name} and answers 202 Accepted."
                : $" Wolverine routes {command.Name} to the actor's mailbox on the node that owns it, so no handler of its own was " +
                  $"written: a message type an actor handles can't be handled by anything else. Send it with " +
                  $"bus.SendAsync(new {command.Name}(...)).";

            if (handlesAlready(actor, command))
            {
                Notices.Add(notice(ScaffoldNoticeCodes.ActorHandlerExists, ScaffoldNoticeKind.Exists, slice.Name,
                    $"{actor.Name} is an actor and handles {command.Name} already, so it was left as it is.{routing}",
                    _options.FindSourceFile(actor)));
            }
            else
            {
                planActorHandler(slice, actor, methodName, routing);
            }

            if (http)
            {
                writeActorEndpoint(slice, file, actor, className, commandName, methodName);

                if (appendTo is not null)
                {
                    Files.Add(new ScaffoldFile(appendTo, file.RenderBody())
                    {
                        AppendClass = className,
                        Usings = file.UsingsToAppend(),
                        Namespace = namespaceOf(slice, command)
                    });
                    Notices.Add(notice(ScaffoldNoticeCodes.HandlerAppended, ScaffoldNoticeKind.Wrote, slice.Name,
                        $"{className} appended to the file that declares {command.Name}.{note}", appendTo));
                    return;
                }

                add(slice.Name, path, file, note);
                return;
            }

            // A message slice writes no handler: only the types it declares by name, when there are any
            if (file.HasStubs && !_options.FileExists(path))
            {
                add(slice.Name, path, file,
                    $" Only the types the slice declares by name: {actor.Name} handles {command.Name} itself.{note}");
            }
        }

        // GH-7024: a method of the actor's that takes the command already
        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path, run against a built-but-not-started host; never dispatch.")]
        private static bool handlesAlready(Type actor, TypeDescriptor command)
            => actor.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                .Any(x => x.GetParameters() is [var first, ..] && first.ParameterType.Name == command.Name);

        /// <summary>
        ///     GH-7024. The method the actor decides the command in, inserted into the actor's source file the way the
        ///     missing <c>Apply</c> methods of an existing aggregate are (GH-4898), or given in an Edit notice when that
        ///     file is not found.
        /// </summary>
        private void planActorHandler(EventModelSliceDescriptor slice, Type actor, string methodName, string routing)
        {
            var usings = new SortedSet<string>(StringComparer.Ordinal);

            // Each type as the actor's own file names it
            string nameOf(TypeDescriptor type)
            {
                if (_options.ResolveType(type) is { } resolved)
                {
                    if (resolved.Namespace is { } ns && ns != actor.Namespace) usings.Add(ns);
                    return resolved.ShortNameInCode();
                }

                if (NamespaceOfNameOnly(type.Name) is { } stubbed && stubbed != actor.Namespace) usings.Add(stubbed);
                return type.Name;
            }

            var commandName = nameOf(slice.CommandType!);
            var emitted = slice.EmittedEvents.Select(nameOf).ToList();
            var outgoing = slice.PublishedMessages.Select(nameOf).ToList();

            // An event-sourced actor appends the events its handler returns (GH-7025), and sends an OutgoingMessages
            var parts = emitted.Select(x => (Type: x, Value: $"new {x}(...)")).ToList();
            if (outgoing.Count > 0)
            {
                usings.Add("Wolverine");
                parts.Add(("OutgoingMessages", $"new OutgoingMessages {{ {string.Join(", ", outgoing.Select(x => $"new {x}(...)"))} }}"));
            }

            var returnType = parts.Count switch
            {
                0 => "void",
                1 => parts[0].Type,
                _ => $"({string.Join(", ", parts.Select(x => x.Type))})"
            };
            var shape = parts.Count switch
            {
                0 => $"change the {actor.Name}'s state",
                1 => $"return {parts[0].Value};",
                _ => $"return ({string.Join(", ", parts.Select(x => x.Value))});"
            };

            var declaration = $"public {(methodName == SagaChain.Start ? "static " : "")}{returnType} {methodName}({commandName} command)";

            var members = new SourceWriter();
            members.Write($"BLOCK:{declaration}");

            // The actor runs the command as a message, so a refusal throws, and ThenRefusedWith("...") reads its message
            if (slice.RejectionReasons.Count > 0)
            {
                writeRefusalGuards(members, slice.RejectionReasons, reason => $"throw new InvalidOperationException({literal(reason)});");
                members.BlankLine();
            }

            foreach (var todo in EventModelInferredHints.TodoLines(slice)) members.WriteLine($"// {todo}");
            foreach (var line in throwing(null, TodoMessage(slice.Name, [shape]), 8)) members.WriteLine(line);
            members.FinishBlock();

            if (!_options.ImplicitUsings) usings.Add("System");

            var source = _options.FindSourceFile(actor);
            if (source is not null)
            {
                Files.Add(new ScaffoldFile(source, members.Code())
                {
                    InsertInto = actor.Name,
                    Usings = usings.ToArray()
                });
                Notices.Add(notice(ScaffoldNoticeCodes.ActorHandlerAdded, ScaffoldNoticeKind.Wrote, slice.Name,
                    $"{actor.Name} is an actor, so it decides {slice.CommandType!.Name} in its own mailbox: added {declaration} to it.{routing}",
                    source));
                return;
            }

            Notices.Add(notice(ScaffoldNoticeCodes.ActorHandlerByHand, ScaffoldNoticeKind.Edit, slice.Name,
                $"{actor.Name} is an actor, so it decides {slice.CommandType!.Name} in its own mailbox. Its source file was not found, so " +
                $"add this method to it by hand{(usings.Count > 0 ? $" (using {string.Join(", ", usings)})" : "")}:{Environment.NewLine}" +
                $"{members.Code().TrimEnd()}{Environment.NewLine}{routing.TrimStart()}"));
        }

        /// <summary>
        ///     GH-7024. The endpoint of an HTTP command an actor decides: it cascades the command, which Wolverine sends to
        ///     the actor's mailbox once the endpoint is done, and answers 202 Accepted at once. No async, no bus: the command
        ///     is the second item of the tuple, as an endpoint that starts an actor cascades its starting message.
        /// </summary>
        private void writeActorEndpoint(EventModelSliceDescriptor slice, SliceFile file, Type actor, string className,
            string commandName, string methodName)
        {
            file.Namespaces.Add("Microsoft.AspNetCore.Http");
            file.Namespaces.Add("Microsoft.AspNetCore.Http.HttpResults");
            file.Namespaces.Add("Wolverine.Http");

            var writer = file.Body;
            writer.Write($"BLOCK:public static class {className}");
            writer.WriteLine($"// {actor.Name} decides {commandName} in its {methodName} method, one message at a time, in its own mailbox");
            writer.WriteLine($"// on the node that owns it. The command is sent to {actor.Name} once the endpoint returns, and the caller");
            writer.WriteLine("// gets 202 Accepted at once");
            if (slice.RejectionReasons.Count > 0)
            {
                writer.WriteLine($"// The refusals are {actor.Name}'s to throw, so they never reach the caller, who has its 202 already");
            }

            writer.WriteLine($"[WolverinePost(\"{RouteFor(IdentifierFor(slice.Name))}\")]");
            writer.WriteLine($"public static (Accepted, {commandName}) Post({commandName} command)");
            writer.WriteLine("    => (TypedResults.Accepted((string?)null), command);");
            writer.FinishBlock();
        }

        /// <summary>
        ///     GH-6621 (GH-6610). A Translation takes an external system's message in and records what it means here: a
        ///     message handler of the message (its <c>.Command&lt;T&gt;()</c>), deciding against what it declares and
        ///     emitting what it declares, as a command slice's handler would. The listener that brings the message in is
        ///     the application's wiring, so it is a notice, never generated.
        /// </summary>
        private void scaffoldTranslation(EventModelSliceDescriptor slice)
        {
            var message = slice.CommandType ?? (slice.ConsumedEvents.Count == 1 ? slice.ConsumedEvents[0] : null);
            if (message is null)
            {
                Notices.Add(notice(ScaffoldNoticeCodes.NoCommandType, ScaffoldNoticeKind.Skipped, slice.Name,
                    "the Translation slice declares no message it takes in. Declare it with .Command<T>()."));
                return;
            }

            writeSlice(slice, message, http: false);

            // A listener the model already sees -- .ExternalSystem(...) on it -- needs no word
            if (slice.ExternalSystems.Any(x => x.Direction == ExternalSystemDirection.Inbound && !string.IsNullOrEmpty(x.EndpointUri))) return;

            // GH-6636: no interop mapper in the example. The system on the other end may be another Wolverine service
            // sending envelopes; ReceiveRawJson<T>() is right only for plain JSON from something that is not Wolverine
            var system = slice.ExternalSystems.FirstOrDefault(x => x.Direction == ExternalSystemDirection.Inbound)?.Name ?? "the external system";
            Notices.Add(notice(ScaffoldNoticeCodes.TranslationListener, ScaffoldNoticeKind.Edit, slice.Name,
                $"the handler takes {message.Name} in, but the listener that receives it from {system} is not generated. Listen where it arrives and " +
                $"name the system, e.g. opts.ListenToKafkaTopic(\"...\").ExternalSystem(\"{(system == "the external system" ? "..." : system)}\"). " +
                $"If {system} is not a Wolverine application, choose how its messages are read (ReceiveRawJson<{message.Name}>(), CloudEvents, " +
                "NServiceBus or MassTransit interop) before wiring it."));
        }

        // GH-4975: an HTTP slice in an application that maps no Wolverine.Http endpoints would not compile
        private void httpUnavailable(EventModelSliceDescriptor slice)
            => Notices.Add(notice(ScaffoldNoticeCodes.HttpEndpointsUnavailable, ScaffoldNoticeKind.Skipped, slice.Name,
                "the slice is triggered by HTTP, but this application does not map Wolverine.Http endpoints, so no endpoint was written. " +
                "Reference WolverineFx.Http, call AddWolverineHttp() and MapWolverineEndpoints(), and scaffold again -- or declare .TriggeredBy(TriggerKind.MessageHandler)."));

        // GH-4975 (jasperfx#1003): a Query reads a read model, aggregate or document and changes no state
        private void scaffoldQuery(EventModelSliceDescriptor slice)
        {
            if (slice.ReadsFrom.Count == 0)
            {
                Notices.Add(notice(ScaffoldNoticeCodes.QueryWithoutReadModel, ScaffoldNoticeKind.Skipped, slice.Name,
                    "the Query slice declares nothing it reads. Declare it with Query<T>() or .Reads<T>()."));
                return;
            }

            switch (slice.TriggerKind)
            {
                case TriggerKind.Http when !_options.WolverineHttp:
                    httpUnavailable(slice);
                    break;

                case TriggerKind.Http:
                    writeQuery(slice, http: true);
                    break;

                case TriggerKind.MessageHandler:
                case TriggerKind.JobScheduler:
                    writeQuery(slice, http: false);
                    break;

                case TriggerKind.Human when _options.WolverineHttp:
                    // GH-6085: write-specs reads a query over HTTP at RouteFor(query), so the GET endpoint is what it reaches
                    writeQuery(slice, http: true,
                        note: " Triggered by a person (TriggerKind.Human), so it is scaffolded as the GET endpoint a screen reads, at the route write-specs reads it from; declare .TriggeredBy(TriggerKind.MessageHandler) instead for a query handler the UI invokes.");
                    break;

                case TriggerKind.Human:
                    writeQuery(slice, http: false,
                        note: " Triggered by a person (TriggerKind.Human), and the application maps no Wolverine HTTP endpoints, so it is scaffolded as a query handler the UI invokes. Specs from write-specs read it over HTTP: reference WolverineFx.Http, call AddWolverineHttp() and MapWolverineEndpoints(), and scaffold again.");
                    break;

                case TriggerKind.Grpc:
                    // The RPC's generated wrapper forwards its request to the bus, so the handler is what to write
                    writeQuery(slice, http: false,
                        note: " Triggered by gRPC: the RPC forwards its request to the message bus, so this is the query handler behind it; the RPC itself is not scaffolded.");
                    break;

                case null:
                    Notices.Add(notice(ScaffoldNoticeCodes.QueryWithoutTrigger, ScaffoldNoticeKind.UnknownTrigger, slice.Name,
                        "trigger Unknown -- nothing says whether the query is an HTTP GET or a message the application sends. Declare .TriggeredBy(TriggerKind.Http) or .TriggeredBy(TriggerKind.MessageHandler) and run the scaffold again."));
                    break;

                default:
                    Notices.Add(notice(ScaffoldNoticeCodes.TriggerNotScaffolded, ScaffoldNoticeKind.Skipped, slice.Name,
                        $"{slice.TriggerKind} triggers are not scaffolded."));
                    break;
            }
        }

        private void writeQuery(EventModelSliceDescriptor slice, bool http, string? note = null)
        {
            var identifier = IdentifierFor(slice.Name);
            var reads = slice.ReadsFrom.ToList();

            // GH-6621: an endpoint is named for the view it reads, CartItemsEndpoint, unless another query reads the same
            // view or the application already has a type by that name
            var className = http ? queryEndpointClassFor(slice, reads[0]) : identifier + "Handler";

            // The message a query handler answers: the declared query type, else one named for the slice. A
            // stub of it carries the identity of what it reads, so [ReadModel] / [Entity] can find it
            TypeDescriptor? query = null;
            if (!http)
            {
                query = slice.CommandType;
                if (query is null)
                {
                    var name = reads.Any(x => x.Name == identifier) ? "Get" + identifier : identifier;
                    query = new TypeDescriptor(name, name, string.Empty);
                }

                foreach (var read in reads)
                {
                    stubMember(query.Name, readIdentity(read), reads.Count == 1 ? "Id" : read.Name + "Id");
                }
            }

            var appendTo = query is null ? null : appendTargetFor(slice, query);
            var path = appendTo ?? pathFor(slice, http ? className : identifier);
            if (appendTo is null && _options.FileExists(path))
            {
                Notices.Add(notice(ScaffoldNoticeCodes.FileExists, ScaffoldNoticeKind.Exists, slice.Name,
                    "the file already exists and was left exactly as it is.", path));
                return;
            }

            var file = new SliceFile(this, appendTo is null ? namespaceFor(slice) : null,
                appendTo is null ? null : _options.ResolveType(query!)?.Namespace);
            var writer = file.Body;
            var parameters = new List<string>();
            if (query is not null) parameters.Add($"{file.Use(query)} query");

            // The slice's own route when one is declared -- on its trigger, or as its name, "GET /api/availability",
            // the name Wolverine gives the slice an endpoint derives (GH-6370) -- else the one a scaffolded stream
            // start's Location points at, /api/{read-model}/{id}, so a 201 can be followed straight to this GET
            var route = !http ? null : QueryRouteFor(slice);
            var routeParameters = route is null
                ? new List<string>()
                : Regex.Matches(route, @"\{\*{0,2}([A-Za-z_]\w*)").Select(x => x.Groups[1].Value).ToList();

            // GH-6649: one aggregate or single-stream view, read over HTTP from an application whose event store is known, is
            // streamed straight from the store by its StreamAggregate<T> -- 200 with the view's JSON, or 404 -- instead of
            // being loaded, deserialized and serialized again
            if (http && reads.Count == 1 && streamAggregateOf(reads[0], routeParameters) is { } streamed)
            {
                writeStreamAggregate(slice, file, className, route!, reads[0], streamed.Parameter, streamed.IdType);
                _streamingQueries.Add(slice);
                add(slice.Name, path, file, note);
                return;
            }

            string? response = null;
            string? responseArgument = null;
            var unidentified = new List<(string Name, string Attribute)>();
            foreach (var read in reads)
            {
                var name = file.Use(read);
                var argument = argumentFor(name);

                // GH-6621: an aggregate, or a view projected from one stream, is fetched by its events ([ReadModel],
                // FetchLatest, whatever its lifecycle -- a live view included); a multi-stream view or any other document
                // is loaded by id ([Entity]). Both find "{Type}Id" or "Id" by themselves; any other route parameter is named
                var fetched = isAggregate(read) || isSingleStreamView(read);
                var attribute = fetched ? "ReadModel" : "Entity";
                response ??= name;

                string? source = null;
                if (http)
                {
                    var parameter = routeParameters.FirstOrDefault(x => x.Equals(read.Name + "Id", StringComparison.OrdinalIgnoreCase))
                                    ?? (reads.Count == 1 && routeParameters.Count == 1 ? routeParameters[0] : null);

                    // GH-6370: a declared route with nothing in it to load the read model by -- GET /api/availability,
                    // a list or a search -- can't take it as [Entity] or [ReadModel], which Wolverine would refuse at
                    // startup (InvalidEntityLoadUsageException). The endpoint says to query it instead
                    if (parameter is null)
                    {
                        unidentified.Add((name, attribute));
                        continue;
                    }

                    if (!parameter.Equals("id", StringComparison.OrdinalIgnoreCase) &&
                        !parameter.Equals(read.Name + "Id", StringComparison.Ordinal))
                    {
                        source = $"\"{parameter}\"";
                    }
                }
                else if (reads.Count > 1)
                {
                    source = $"\"{read.Name}Id\"";
                }

                file.Namespaces.Add(fetched ? "Wolverine.Persistence.EventSourcing" : "Wolverine.Persistence");
                parameters.Add(source is null ? $"[{attribute}] {name} {argument}" : $"[{attribute}({source})] {name} {argument}");

                // The response is the first thing read; when that one is queried by hand, so is the response
                if (response == name) responseArgument ??= argument;
            }

            writer.Write($"BLOCK:public static class {className}");

            if (http)
            {
                file.Namespaces.Add("Wolverine.Http");
                writer.WriteLine(slice.TriggerOrigin?.HttpRouteName is { Length: > 0 } routeName
                    ? $"[WolverineGet(\"{route}\", RouteName = \"{routeName}\")]"
                    : $"[WolverineGet(\"{route}\")]");
            }

            var method = $"public static {response} {(http ? "Get" : "Handle")}";
            var oneLine = $"{method}({string.Join(", ", parameters)})";

            // A query changes no state: what it read is the response, shaped here if it needs to be
            if (responseArgument is not null && unidentified.Count == 0 && oneLine.Length + responseArgument.Length + 5 <= MaxSignatureLength)
            {
                writer.WriteLine($"{oneLine} => {responseArgument};");
            }
            else
            {
                writer.Write(signature(method, parameters));
                foreach (var (name, attribute) in unidentified)
                {
                    writer.WriteLine($"// TODO: nothing in the route identifies the {name}: query it in a Load method, or add a {{{argumentFor(name)}Id}} route parameter for [{attribute}]");
                }

                if (responseArgument is null)
                {
                    foreach (var line in throwing(null, $"TODO: {slice.Name} -- return the {response} the query reads", 8)) writer.WriteLine(line);
                }
                else
                {
                    writer.WriteLine($"return {responseArgument};");
                }

                writer.FinishBlock();
            }

            writer.FinishBlock();

            if (unidentified.Count > 0)
            {
                Notices.Add(notice(ScaffoldNoticeCodes.ReadWithoutIdentity, ScaffoldNoticeKind.Warning, slice.Name,
                    $"nothing in the route {route} identifies the {string.Join(", ", unidentified.Select(x => x.Name))} the query reads, so it is not loaded " +
                    "by id ([Entity] or [ReadModel] would be refused at startup with InvalidEntityLoadUsageException). The endpoint says where to query it.",
                    appendTo ?? path));
            }

            if (appendTo is not null)
            {
                Files.Add(new ScaffoldFile(appendTo, file.RenderBody())
                {
                    AppendClass = className,
                    Usings = file.UsingsToAppend(),
                    Namespace = _options.ResolveType(query!)?.Namespace
                });
                Notices.Add(notice(ScaffoldNoticeCodes.HandlerAppended, ScaffoldNoticeKind.Wrote, slice.Name,
                    $"{className} appended to the file that declares {query!.Name}.{note}", appendTo));
                return;
            }

            add(slice.Name, path, file, note);
        }

        // GH-6621: CartItemsEndpoint, for the view the query reads, unless that name is taken
        private string queryEndpointClassFor(EventModelSliceDescriptor slice, TypeDescriptor read)
        {
            var named = IdentifierFor(read.Name) + "Endpoint";
            var shared = _model.Slices.Any(x => !ReferenceEquals(x, slice) && IsDeclaredOnly(x) && x.Pattern == SlicePattern.Query &&
                                                x.ReadsFrom.Count > 0 && EventModelSliceDescriptor.SameType(x.ReadsFrom[0], read));
            var taken = _options.ResolveType(new TypeDescriptor(named, named, string.Empty)) is not null;

            return shared || taken ? IdentifierFor(slice.Name) + "Endpoint" : named;
        }

        /// <summary>
        ///     GH-6649. The route parameter and the raw id type a GET streams <paramref name="read" /> by with the store's
        ///     <c>StreamAggregate&lt;T&gt;</c>: an aggregate or a view projected from one stream, a Guid or string key, a store
        ///     the scaffold knows. Null for anything else, which is loaded with <c>[ReadModel]</c> or <c>[Entity]</c> as before.
        /// </summary>
        private (string Parameter, string IdType)? streamAggregateOf(TypeDescriptor read, IReadOnlyList<string> routeParameters)
        {
            if (sessionFor(_options.EventStore) is null) return null;
            if (!isAggregate(read) && !isSingleStreamView(read)) return null;

            var parameter = routeParameters.FirstOrDefault(x => x.Equals(read.Name + "Id", StringComparison.OrdinalIgnoreCase))
                            ?? (routeParameters.Count == 1 ? routeParameters[0] : null);
            if (parameter is null) return null;

            // StreamAggregate<T> takes a Guid or a string; a strong-typed or numeric key keeps [ReadModel]
            var identity = readIdentity(read);
            return identity.TypeName is "Guid" or "string" && !identity.Strong ? (parameter, identity.TypeName) : null;
        }

        // GH-6684: the query slices whose GET the scaffold wrote as a StreamAggregate<T> in this run, by reference
        private readonly HashSet<EventModelSliceDescriptor> _streamingQueries = new(ReferenceEqualityComparer.Instance);

        // GH-6649: the session type each store's StreamAggregate<T> takes, and the namespaces of it and of StreamAggregate<T>.
        // GH-6684: a query only reads, so IQuerySession wherever the store's StreamAggregate<T> takes one -- Polecat's and
        // Fisher's do. Marten's takes only an IDocumentSession (Marten.AspNetCore 10.2/10.3: it streams through
        // IEventStoreOperations, which a query session does not have), so a Marten endpoint keeps IDocumentSession
        private static (string Session, string Namespace, string Package)? sessionFor(string? store) => store?.ToLowerInvariant() switch
        {
            "marten" => ("IDocumentSession", "Marten", "Marten.AspNetCore"),
            "polecat" => ("IQuerySession", "Polecat", "Polecat.AspNetCore"),
            "fisher" => ("IQuerySession", "Fisher", "Fisher.AspNetCore"),
            _ => null
        };

        private void writeStreamAggregate(EventModelSliceDescriptor slice, SliceFile file, string className, string route, TypeDescriptor read,
            string parameter, string idType)
        {
            var (session, storeNamespace, package) = sessionFor(_options.EventStore)!.Value;
            var writer = file.Body;
            var name = file.Use(read);

            file.Namespaces.Add("Wolverine.Http");
            file.Namespaces.Add(storeNamespace);
            file.Namespaces.Add(package);

            writer.Write($"BLOCK:public static class {className}");
            writer.WriteLine(slice.TriggerOrigin?.HttpRouteName is { Length: > 0 } routeName
                ? $"[WolverineGet(\"{route}\", RouteName = \"{routeName}\")]"
                : $"[WolverineGet(\"{route}\")]");
            writer.WriteLine($"public static StreamAggregate<{name}> Get({idType} {parameter}, {session} session) => new(session, {parameter});");
            writer.FinishBlock();

            // GH-6716: the endpoint writes the store's JSON, not Wolverine's. Said once per endpoint, and nothing configured
            var casing = storeNamespace == "Marten"
                ? "PascalCase by default on Marten, where a response Wolverine serializes is camelCase"
                : $"camelCase by default on {storeNamespace}, as a response Wolverine serializes is, until either is configured otherwise";
            Notices.Add(notice(ScaffoldNoticeCodes.StreamResponseCasing, ScaffoldNoticeKind.Wrote, slice.Name,
                $"GET {route} writes the {name} as the event store stores its JSON ({casing}). To make the two match, see {StreamResponseCasingDocs}"));

            if (_options.StoreAspNetCoreReferenced == false)
            {
                Notices.Add(notice(ScaffoldNoticeCodes.ReferenceStoreAspNetCore, ScaffoldNoticeKind.Edit, slice.Name,
                    $"the endpoint streams the {name} with StreamAggregate<{name}> from the {package} package, which the application does not " +
                    $"reference. Add <PackageReference Include=\"{package}\" /> to the application's project."));
            }
        }

        /// <summary>
        ///     GH-6621. A view some View slice of the model projects from one stream: declared <c>AsSingleStream()</c>, or
        ///     undeclared and not folded only from events appended through a DCB boundary (the scaffold's own default).
        /// </summary>
        private bool isSingleStreamView(TypeDescriptor read)
            => _model.Slices.Any(x => x.Pattern == SlicePattern.View && x.ReadModelTypes.Any(v => EventModelSliceDescriptor.SameType(v, read)) &&
                                      (x.ViewProjection ?? (foldsOnlyBoundaryEvents(x) ? ViewProjection.MultiStream : ViewProjection.SingleStream)) ==
                                      ViewProjection.SingleStream);

        private void scaffoldAutomation(EventModelSliceDescriptor slice)
        {
            // GH-6602: an automation that reacts to events and issues a command of its own, which decides
            if (HandsItsDecisionToACommand(slice))
            {
                scaffoldAutomationAndItsCommand(slice);
                return;
            }

            // An automation reacts to its events -- one Handle per event on a single handler class -- or,
            // Automation<TCommand>(), is fired by the job scheduler
            if (slice.ConsumedEvents.Count > 1)
            {
                writeSlice(slice, slice.ConsumedEvents, http: false);
                return;
            }

            var trigger = slice.ConsumedEvents.Count == 1 ? slice.ConsumedEvents[0] : slice.CommandType;

            if (trigger is null)
            {
                Notices.Add(notice(ScaffoldNoticeCodes.AutomationTrigger, ScaffoldNoticeKind.UnknownTrigger, slice.Name,
                    "trigger Unknown -- the automation declares no event it reacts to. Declare it with .On<T>()."));
                return;
            }

            writeSlice(slice, trigger, http: false);
        }

        // GH-6602: the commands whose handler an automation's scaffold has written already, so a second automation
        // issuing the same command does not write another
        private readonly HashSet<string> _automationCommandHandlers = new(StringComparer.Ordinal);

        /// <summary>
        ///     GH-6602. <c>Automation("ArchiveItem").On&lt;PriceChanged&gt;().Command&lt;ArchiveItem&gt;().Against&lt;Cart&gt;()</c>:
        ///     the event's handler issues the command, and the command's handler decides against the aggregate, as a
        ///     command slice's would. The event, which need not identify any cart, is never given <c>[WriteModel]</c>.
        /// </summary>
        private void scaffoldAutomationAndItsCommand(EventModelSliceDescriptor slice)
        {
            var command = slice.CommandType!;
            var identifier = IdentifierFor(slice.Name);

            // The event's handler is named for the event, PriceChangedHandler, and the command's for the command
            var triggerClass = triggerHandlerClassFor(slice);
            var commandClass = IdentifierFor(command.Name) + "Handler";

            // GH-6611: beside the command, whose file the command's handler is appended to -- so the event's handler is
            // named for its class when the slice's own name is the command's file
            var path = pathFor(slice, identifier);
            if (appendTargetFor(slice, command) is { } commandSource && samePath(commandSource, path)) path = pathFor(slice, triggerClass);

            if (_options.FileExists(path))
            {
                Notices.Add(notice(ScaffoldNoticeCodes.FileExists, ScaffoldNoticeKind.Exists, slice.Name,
                    "the file already exists and was left exactly as it is.", path));
                return;
            }

            var file = new SliceFile(this, namespaceFor(slice));
            writeHandlerClass(file, slice, slice.ConsumedEvents, http: false, triggerClass, path, HandlerPart.IssuesCommand);

            // The command has a handler of its own already, or will have: another slice handles it, or an automation
            // scaffolded before this one wrote it
            if (otherSliceHandling(slice, command) is { } other)
            {
                add(slice.Name, path, file,
                    $" {triggerClass} issues {command.Name}; its handler is the '{other.Name}' slice's, so none was written here.");
                return;
            }

            if (!_automationCommandHandlers.Add(command.Name))
            {
                add(slice.Name, path, file,
                    $" {triggerClass} issues {command.Name}, whose handler another automation's skeleton has, so none was written here.");
                return;
            }

            planEmittedEvents(slice);

            // GH-4891: the command's handler goes into the file that declares the command, when there is one
            var appendTo = appendTargetFor(slice, command);
            if (appendTo is not null)
            {
                var commandFile = new SliceFile(this, null, namespaceOf(slice, command));
                writeHandlerClass(commandFile, slice, [command], http: false, commandClass, appendTo, HandlerPart.DecidesCommand);
                Files.Add(new ScaffoldFile(appendTo, commandFile.RenderBody())
                {
                    AppendClass = commandClass,
                    Usings = commandFile.UsingsToAppend(),
                    Namespace = namespaceOf(slice, command)
                });
                Notices.Add(notice(ScaffoldNoticeCodes.HandlerAppended, ScaffoldNoticeKind.Wrote, slice.Name,
                    $"{commandClass} appended to the file that declares {command.Name}.", appendTo));
            }
            else
            {
                file.Body.BlankLine();
                writeHandlerClass(file, slice, [command], http: false, commandClass, path, HandlerPart.DecidesCommand);
            }

            add(slice.Name, path, file, $" {triggerClass} reacts to {string.Join(", ", slice.ConsumedEvents.Select(x => x.Name))} by issuing {command.Name}, and {commandClass} decides.");
        }

        /// <summary>
        ///     GH-6602. The class of the handler an automation's event gets: named for the event, <c>PriceChangedHandler</c>,
        ///     as a hand-written handler of it would be. Named for the automation, <c>{Automation}AutomationHandler</c>, when
        ///     it reacts to several events, and -- with a notice -- when the event's name is taken: the application already
        ///     has a type by that name, or another automation that issues a command of its own reacts to the same event.
        /// </summary>
        private string triggerHandlerClassFor(EventModelSliceDescriptor slice)
        {
            var identifier = IdentifierFor(slice.Name);
            var automationClass = identifier + (identifier.EndsWith("Automation", StringComparison.Ordinal) ? "Handler" : "AutomationHandler");
            if (slice.ConsumedEvents.Count != 1) return automationClass;

            var trigger = slice.ConsumedEvents[0];
            var eventClass = IdentifierFor(trigger.Name) + "Handler";

            var sharing = _model.Slices
                .Where(x => !ReferenceEquals(x, slice) && IsDeclaredOnly(x) && HandsItsDecisionToACommand(x) &&
                            x.ConsumedEvents.Count == 1 && EventModelSliceDescriptor.SameType(x.ConsumedEvents[0], trigger))
                .Select(x => $"'{x.Name}'")
                .ToList();

            string? why = null;
            if (sharing.Count > 0)
            {
                why = $"the automation(s) {string.Join(", ", sharing)} react to {trigger.Name} as well, and each issues a command of its own";
            }
            else if (_options.ResolveType(new TypeDescriptor(eventClass, eventClass, string.Empty)) is { } existing)
            {
                why = $"the application already has a type named {eventClass} ({existing.FullName})";
            }

            if (why is null) return eventClass;

            Notices.Add(notice(ScaffoldNoticeCodes.TriggerHandlerNamedForAutomation, ScaffoldNoticeKind.Warning, slice.Name,
                $"{trigger.Name}'s handler is named {automationClass}, not {eventClass}: {why}. Rename it if you like; Wolverine finds it by its Handler suffix."));
            return automationClass;
        }

        // GH-6602: a slice other than this automation that handles the command itself -- a Command slice, or an
        // automation the job scheduler fires with it -- declared only, so scaffolded there, or with code behind it
        private EventModelSliceDescriptor? otherSliceHandling(EventModelSliceDescriptor slice, TypeDescriptor command)
            => _model.Slices.FirstOrDefault(x => !ReferenceEquals(x, slice) && x.CommandType is { } handled &&
                                                 EventModelSliceDescriptor.SameType(handled, command) &&
                                                 x.ConsumedEvents.Count == 0 &&
                                                 (x.Pattern ?? SlicePattern.Command) is SlicePattern.Command or SlicePattern.Automation);

        private void scaffoldView(EventModelSliceDescriptor slice)
        {
            if (slice.ReadModelTypes.Count == 0)
            {
                Notices.Add(notice(ScaffoldNoticeCodes.ViewWithoutReadModel, ScaffoldNoticeKind.Skipped, slice.Name,
                    "the View slice declares no read model. Declare it with View<T>() or .Produces<T>()."));
                return;
            }

            // GH-6713: the model says which projection builds the view, so the projection folds the events, not the view,
            // and the slice stays declared-only only until that projection is registered
            if (slice.ProjectionTypes.Count > 0)
            {
                foreach (var view in slice.ReadModelTypes) adviseDeclaredProjection(slice, view);
                return;
            }

            foreach (var view in slice.ReadModelTypes)
            {
                // GH-6720: the application has a projection class named for the view, which folds it. The view itself
                // gets no Apply methods -- they would be dead code beside the projection's -- only the advice to register it
                if (existingProjectionOf(view) is { } existing)
                {
                    stateType(view, slice, isView: true);
                    adviseExistingProjection(slice, view, existing);
                    continue;
                }

                adviseUnnamedProjections(view);

                var state = stateType(view, slice, isView: true);

                // Undeclared is the default, a single-stream view -- unless every event it folds is appended through
                // a DCB boundary, so belongs to no stream of its own and a single-stream snapshot of it can't be (GH-6370)
                switch (slice.ViewProjection ?? (foldsOnlyBoundaryEvents(slice) ? ViewProjection.MultiStream : ViewProjection.SingleStream))
                {
                    // GH-6720: a multi-stream view is built by a projection class, which folds the events, so the Apply
                    // methods go on that class and none on the view
                    case ViewProjection.MultiStream:
                        state.MultiStream = true;
                        scaffoldMultiStreamProjection(slice, view);
                        break;

                    // GH-6124: nothing else registers a single-stream view, and until something does the slice
                    // stays declared-only however many of its methods the scaffold has written. A snapshot folds the
                    // view through its own Apply methods, so they go on the view
                    case ViewProjection.SingleStream:
                        state.Events.AddRange(slice.ConsumedEvents);
                        state.Snapshot = true;
                        break;
                }
            }

            if (slice.ConsumedEvents.Count == 0)
            {
                Notices.Add(notice(ScaffoldNoticeCodes.ViewWithoutEvents, ScaffoldNoticeKind.Skipped, slice.Name,
                    "the View slice declares no events it folds, so its view gets no Apply methods. Declare them with .From<T>()."));
            }
        }

        // GH-6370: the view folds only events the model's slices append through a DCB boundary -- slices that decide
        // through a decider model, and work against no aggregate stream -- so the events belong to no one stream
        private bool foldsOnlyBoundaryEvents(EventModelSliceDescriptor view)
        {
            if (view.ConsumedEvents.Count == 0) return false;

            return view.ConsumedEvents.All(e =>
            {
                var emitters = _model.Slices.Where(s => s.EmittedEvents.Any(x => EventModelSliceDescriptor.SameType(x, e))).ToList();
                return emitters.Count > 0 && emitters.All(appendsThroughABoundary);
            });
        }

        // GH-6713: a slice deciding through a DCB boundary. Declared, it says Decides<T>(); once its handler is written, the
        // code derives the boundary model as its aggregate (a [DcbModel] parameter, AggregateKind.BoundaryModel), which
        // GH-6370's test read as an aggregate stream, so a view of an implemented DCB slice's events was advised a
        // single-stream Snapshot<T>()
        private bool appendsThroughABoundary(EventModelSliceDescriptor slice)
        {
            if (slice.StartsStream is not null) return false;

            var declared = slice.AggregateDeclaration == AggregateDeclaration.DeciderModel;
            if (!declared && slice.Reads.Count == 0) return false;

            return slice.AggregateTypes.All(a =>
                slice.DeciderModel is { } decider && EventModelSliceDescriptor.SameType(decider, a) ||
                slice.Reads.Any(r => EventModelSliceDescriptor.SameType(r.Type, a)) ||
                _model.Aggregates.Any(x => x.Kind == AggregateKind.BoundaryModel && EventModelSliceDescriptor.SameType(x.Type, a)));
        }

        // GH-6713: the projection the view declares, to register. Not the view's own Apply methods: the projection folds
        private void adviseDeclaredProjection(EventModelSliceDescriptor slice, TypeDescriptor view)
        {
            var viewName = _options.ResolveType(view)?.ShortNameInCode() ?? IdentifierFor(view.Name);
            var (lifecycle, why) = lifecycleOf(view);
            var registeredAs = lifecycle == ScaffoldViewLifecycle.Inline ? "Inline" : "Async";

            foreach (var projection in slice.ProjectionTypes)
            {
                var name = _options.ResolveType(projection)?.ShortNameInCode() ?? IdentifierFor(projection.Name);
                var write = _options.ResolveType(projection) is null
                    ? $"write {name}, the projection the model declares builds {viewName}, and register it"
                    : $"register {name}, the projection the model declares builds {viewName},";

                Notices.Add(notice(ScaffoldNoticeCodes.RegisterDeclaredProjection, ScaffoldNoticeKind.Edit, $"{view.Name} (view)",
                    $"{write} with the event store{why}: opts.Projections.Add(new {name}(), ProjectionLifecycle.{registeredAs}). " +
                    $"The view gets no Apply methods, because {name} folds the events. Until {name} is registered, the model sees no code behind its slice."));
            }
        }

        // GH-6713: the store registers projections that name no document, and this view is joined to none of them; one of
        // them may be what builds it, in which case a snapshot of the view is the wrong advice
        private void adviseUnnamedProjections(TypeDescriptor view)
        {
            if (_options.ProjectionsNamingNoDocument.Count == 0) return;

            var viewName = _options.ResolveType(view)?.ShortNameInCode() ?? IdentifierFor(view.Name);
            var names = _options.ProjectionsNamingNoDocument.Select(x => x.Name).Distinct(StringComparer.Ordinal).ToList();
            var example = names[0];

            Notices.Add(notice(ScaffoldNoticeCodes.DeclareViewProjection, ScaffoldNoticeKind.Edit, $"{view.Name} (view)",
                $"the event store registers {string.Join(", ", names)}, which name{(names.Count == 1 ? "s" : "")} no document {(names.Count == 1 ? "it writes" : "they write")}, so the model " +
                $"cannot tell whether {(names.Count == 1 ? "it builds" : "one of them builds")} {viewName}. If {(names.Count == 1 ? "it does" : "one does")}, declare it on the view, " +
                $"model.View<{viewName}>().Projects<{example}>(), or name the document at registration, " +
                $"opts.Projections.Add(new {example}(), lifecycle, asyncConfiguration: x => x.DeleteViewTypeOnTeardown<{viewName}>()), " +
                "and the advice below to register the view as a projection of its own does not apply."));
        }

        /// <summary>
        ///     GH-6720. The application's projection class named for a view, <c>{View}Projection</c>: a type that derives from
        ///     or implements a projection type of the store (<c>MultiStreamProjection</c>, <c>SingleTagProjection</c>,
        ///     <c>EventProjection</c>, <c>IProjection</c>, ...), or declares fold methods of its own. A class of that name that
        ///     is neither is not taken for the view's projection.
        /// </summary>
        private Type? existingProjectionOf(TypeDescriptor view)
        {
            var name = IdentifierFor(view.Name) + "Projection";
            if (_options.ResolveType(new TypeDescriptor(name, name, string.Empty)) is not { IsClass: true, IsAbstract: false } type) return null;

            return isProjectionType(type) || foldMethodsOf(type).Any() ? type : null;
        }

        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path, run against a built-but-not-started host; never dispatch.")]
        private static bool isProjectionType(Type type)
        {
            for (var current = type.BaseType; current is not null && current != typeof(object); current = current.BaseType)
            {
                if (current.Name.Contains("Projection", StringComparison.Ordinal)) return true;
            }

            return type.GetInterfaces().Any(x => x.Name.Contains("Projection", StringComparison.Ordinal));
        }

        // GH-6720: the conventional methods a projection class folds events with, declared on the class itself
        private static readonly string[] FoldMethodNames =
            ["Apply", "ApplyAsync", "Create", "CreateAsync", "Project", "ProjectAsync", "ShouldDelete", "Evolve", "EvolveAsync", "DetermineAction", "DetermineActionAsync"];

        // GH-6720: methods that fold whatever event comes, rather than one event type each
        private static readonly string[] FoldEveryEventMethodNames =
            ["Evolve", "EvolveAsync", "DetermineAction", "DetermineActionAsync"];

        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path, run against a built-but-not-started host; never dispatch.")]
        private static IEnumerable<MethodInfo> foldMethodsOf(Type type)
            => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(x => FoldMethodNames.Contains(x.Name) && x.GetParameters().Length > 0);

        /// <summary>
        ///     GH-6720. The events of <paramref name="events" /> no fold method of <paramref name="projection" /> takes: none when
        ///     it folds with a catch-all (<c>Evolve</c>, a batch <c>IProjection</c>'s <c>ApplyAsync(..., IReadOnlyList&lt;IEvent&gt;, ...)</c>),
        ///     since what that folds is its own code's business.
        /// </summary>
        private static List<TypeDescriptor> eventsNotFoldedBy(Type projection, IReadOnlyList<TypeDescriptor> events)
        {
            var methods = foldMethodsOf(projection).ToList();
            if (methods.Any(x => FoldEveryEventMethodNames.Contains(x.Name))) return [];

            var folded = new List<Type>();
            foreach (var parameter in methods.SelectMany(x => x.GetParameters()))
            {
                var type = parameter.ParameterType;
                if (type.IsGenericType && type.GetGenericArguments() is [var argument] && type.Name.StartsWith("IEvent", StringComparison.Ordinal))
                {
                    type = argument;
                }

                // a batch projection's ApplyAsync(IDocumentOperations, IReadOnlyList<IEvent>, CancellationToken) folds every event
                if (type != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(type)) return [];

                folded.Add(type);
            }

            return events.Where(e => !folded.Any(f => EventModelSliceDescriptor.SameType(TypeDescriptor.For(f), e))).ToList();
        }

        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path, run against a built-but-not-started host; never dispatch.")]
        private static bool hasParameterlessConstructor(Type type) => type.GetConstructor(Type.EmptyTypes) is not null;

        // GH-6720: the view has a projection class of the application's, which folds it, so the view gets no Apply methods
        private void adviseExistingProjection(EventModelSliceDescriptor slice, TypeDescriptor view, Type projection)
        {
            var viewName = _options.ResolveType(view)?.ShortNameInCode() ?? IdentifierFor(view.Name);
            var name = projection.ShortNameInCode();
            var (lifecycle, why) = lifecycleOf(view);
            var registeredAs = lifecycle == ScaffoldViewLifecycle.Inline ? "Inline" : "Async";

            // What neither the projection nor the view folds yet
            var appliedByView = _options.ResolveType(view) is { } viewType ? EventModelRoles.AppliedEventsOf(viewType) : [];
            var missing = eventsNotFoldedBy(projection, slice.ConsumedEvents)
                .Where(e => !appliedByView.Any(a => EventModelSliceDescriptor.SameType(a, e)))
                .ToList();
            var parameter = argumentFor(viewName);
            var toAdd = missing.Count == 0
                ? ""
                : $" It folds none of {string.Join(", ", missing.Select(x => x.Name))} yet: give it " +
                  string.Join("; ", missing.Select(e => $"public void Apply({e.Name} e, {viewName} {parameter})")) + ".";

            Notices.Add(notice(ScaffoldNoticeCodes.RegisterExistingProjection, ScaffoldNoticeKind.Edit, $"{view.Name} (view)",
                $"{name} builds {viewName}, so the view gets no Apply methods: {name} folds the events. Register it with the event store{why}, " +
                $"if it is not registered yet: opts.Projections.Add(new {name}({(hasParameterlessConstructor(projection) ? "" : "...")}), ProjectionLifecycle.{registeredAs}). " +
                $"Until it is, the model sees no code behind its slice.{toAdd}",
                _options.FindSourceFile(projection)));
        }

        // wolverine#4865: a view declared AsMultiStream() is one read model per identity that many streams'
        // events group into. What a multi-stream projection adds is the identity rule, which the model cannot say, and
        // an Async registration. GH-6720: the projection folds the events too, through the Apply methods the scaffold
        // writes on it, so the view itself gets none
        private void scaffoldMultiStreamProjection(EventModelSliceDescriptor slice, TypeDescriptor view)
        {
            var name = IdentifierFor(view.Name) + "Projection";
            var registration = $"opts.Projections.Add<{name}>(ProjectionLifecycle.Async)";

            // GH-6714 (jasperfx#1420): a view of boundary events keyed by one tag they all carry is a SingleTagProjection
            var singleTag = slice.ViewProjection is null && foldsOnlyBoundaryEvents(slice) ? singleTagProjectionOf(slice, view) : null;

            // GH-6720: what the projection folds: every event the view consumes, but those an existing view applies itself
            var existingView = _options.ResolveType(view);
            var appliedByView = existingView is null ? [] : EventModelRoles.AppliedEventsOf(existingView);
            var folds = slice.ConsumedEvents
                .GroupBy(x => x.Name, StringComparer.Ordinal).Select(x => x.First())
                .Where(e => !appliedByView.Any(a => EventModelSliceDescriptor.SameType(a, e)))
                .ToList();
            folds = folds.Where(isStarting).Concat(folds.Where(e => !isStarting(e))).ToList();

            var immutable = existingView is not null ? isRecord(existingView) : (_options.Documents ?? ScaffoldDocuments.Mutable) == ScaffoldDocuments.Immutable;
            var viewIdentifier = existingView?.ShortNameInCode() ?? IdentifierFor(view.Name);
            var parameter = argumentFor(viewIdentifier);

            // A record has nothing to fold its first event into, so the projection creates it from that event -- the one
            // that starts its stream, or the first it folds -- unless the view has a Create of its own
            var creates = immutable && folds.Count > 0 && (existingView is null || !hasCreate(existingView)) ? folds[0] : null;

            List<(string Declaration, string Message)> foldMethods(Func<TypeDescriptor, string> eventName, string viewType) => folds.Select(e =>
            {
                var type = eventName(e);
                return ReferenceEquals(e, creates)
                    ? ($"public {viewType} Create({type} e)", $"TODO: {name}.Create({type}) -- return new {viewIdentifier}(...);")
                    : immutable
                        ? ($"public {viewType} Apply({type} e, {viewType} {parameter})", $"TODO: {name}.Apply({type}) -- return {parameter} with {{ ... }};")
                        : ($"public void Apply({type} e, {viewType} {parameter})", $"TODO: {name}.Apply({type})");
            }).ToList();

            if (_options.MultiStreamProjectionBase is not { } baseType)
            {
                var signatures = foldMethods(e => e.Name, viewIdentifier).Select(x => x.Declaration).ToList();
                Notices.Add(notice(ScaffoldNoticeCodes.WriteMultiStreamProjection, ScaffoldNoticeKind.Edit, $"{view.Name} (view)",
                    $"the view is a multi-stream projection. Write {name}, a multi-stream projection of {view.Name} that says which {view.Name} each event belongs to, and register it with an Async lifecycle: {registration}." +
                    (signatures.Count == 0 ? "" : $" It folds the events, so the view gets no Apply methods: give {name} {string.Join("; ", signatures)}.") +
                    (singleTag is null ? "" : $" Or, keyed by the {singleTag.Value.Tag} tag every event it folds carries, derive {name} from the store's {singleTag.Value.Projection} in place of the identity rules.")));
                return;
            }

            var path = pathFor(slice, name);
            if (_options.FileExists(path))
            {
                Notices.Add(notice(ScaffoldNoticeCodes.FileExists, ScaffoldNoticeKind.Exists, $"{name} (projection)",
                    "the file already exists and was left exactly as it is.", path));
                return;
            }

            var file = new SliceFile(this, namespaceFor(slice));
            var writer = file.Body;
            var viewName = file.Use(view);
            var idType = identityTypeOf(_options.ResolveType(view));

            writer.Write($"BLOCK:public class {name} : {baseType}<{viewName}, {idType}>");
            writer.Write($"BLOCK:public {name}()");
            writer.WriteLine($"// TODO: which {viewName} each event belongs to, one rule per event the view folds:");
            foreach (var e in slice.ConsumedEvents)
            {
                writer.WriteLine($"//     Identity<{file.Use(e)}>(e => e.{viewName}Id);");
            }

            // GH-6370: events appended through a DCB boundary carry tags, and a view keyed by one needs no rule per event
            if (slice.ViewProjection is null && foldsOnlyBoundaryEvents(slice))
            {
                writer.WriteLine("// or, keyed by a DCB tag the events carry, one rule for them all:");
                writer.WriteLine("//     IdentityFromTag<TTag>();");

                // GH-6714 (jasperfx#1420): or the store's SingleTagProjection as the base, when one tag keys the view.
                // GH-6720: as a base class, not registered bare, so the Apply methods below keep folding the view
                if (singleTag is { } fit)
                {
                    writer.WriteLine($"// or, since every event the view folds carries the {fit.Tag} tag, derive this class from the store's");
                    writer.WriteLine($"//     {fit.Projection}");
                    writer.WriteLine($"// in place of the identity rules: it keys each {viewName} by that tag");
                }
            }

            writer.FinishBlock();

            // GH-6720: the projection folds the events, so its Apply methods are here and the view has none. Each throws
            // until it is filled in, so a spec over the view fails loudly (GH-6621)
            var methods = foldMethods(e => file.Use(e), viewName);
            if (methods.Count > 0) writer.BlankLine();
            foreach (var (declaration, message) in methods)
            {
                foreach (var line in throwing(declaration, message, 4)) writer.WriteLine(line);
            }

            writer.FinishBlock();
            add($"{name} (projection)", path, file);

            Notices.Add(notice(ScaffoldNoticeCodes.RegisterMultiStreamProjection, ScaffoldNoticeKind.Edit, $"{view.Name} (view)",
                $"register {name} with an Async lifecycle: {registration}.", path));
        }

        /// <summary>
        ///     GH-6714 (jasperfx#1420). The <c>SingleTagProjection&lt;TDoc, TTag&gt;</c> base a view of DCB boundary events fits: one
        ///     document per value of the one tag every event it folds carries, as the model reports their tags. Null when the
        ///     events share no tag, or more than one, or one the model has no type for.
        /// </summary>
        private (string Tag, string Projection)? singleTagProjectionOf(EventModelSliceDescriptor slice, TypeDescriptor view)
        {
            var known = EventModelBoundaryQueries.KnownEventTags(_model);
            IEnumerable<string>? shared = null;
            foreach (var e in slice.ConsumedEvents)
            {
                if (known.FirstOrDefault(x => EventModelSliceDescriptor.SameType(x.Event, e)) is not { } tags) return null;
                shared = shared is null ? tags.Tags.ToList() : shared.Intersect(tags.Tags, StringComparer.Ordinal).ToList();
            }

            if (shared?.ToList() is not [var tag]) return null;
            if (_model.Tags.FirstOrDefault(x => string.Equals(x.Name, tag, StringComparison.Ordinal))?.Type is not { Name.Length: > 0 } tagType) return null;

            var store = (_options.EventStore ?? "marten").Trim().ToLowerInvariant() switch
            {
                "polecat" => "Polecat.Projections",
                "fisher" => "Fisher.Projections",
                _ => "Marten.Events.Projections"
            };
            // GH-6720: the base class to derive the view's projection from, which keeps the Apply methods the scaffold writes on it
            return (tagType.Name, $"{store}.SingleTagProjection<{IdentifierFor(view.Name)}, {tagType.Name}>");
        }

        // GH-4883: the identity of each aggregate, decided once, and the strong-typed ids the scaffold writes
        private readonly Dictionary<string, Identity> _identities = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, List<string>> _writtenIdentities = new(StringComparer.Ordinal);

        // GH-4883: the members a name-only type is stubbed with -- the id of the aggregate it belongs to
        private readonly Dictionary<string, List<(string Member, Identity Identity)>> _stubMembers = new(StringComparer.Ordinal);

        /// <summary>
        ///     The identity of an aggregate's stream (GH-4883), in order of precedence: the
        ///     <see cref="AggregateDescriptor.IdentityType" /> the model carries -- declared with
        ///     <c>IdentifiedBy&lt;TId&gt;()</c>, or derived from its single-stream projection -- then the <c>Id</c> of an
        ///     aggregate class that already exists, then the store's <see cref="SliceScaffoldOptions.StreamIdentity" /> when it
        ///     keys streams by a string (GH-6531), then <see cref="SliceScaffoldOptions.StrongTypedIds" />, then Guid.
        /// </summary>
        private Identity identityOf(TypeDescriptor aggregate)
        {
            if (_identities.TryGetValue(aggregate.Name, out var known)) return known;

            Identity identity;
            var (declared, existing, type) = KnownIdentityOf(_model, aggregate, _options.ResolveType, _options.StreamIdentity);
            if (declared is not null)
            {
                // A declared identity type the application does not have yet is one the scaffold writes
                identity = type is null ? written(declared.Name, aggregate) : identityFrom(type);
            }
            else if (existing is not null && idPropertyOf(existing) is not null && type is not null)
            {
                identity = identityFrom(type);

                // GH-4883: the flag never contradicts a class that already exists, but it says so
                if (_options.StrongTypedIds && !identity.Strong)
                {
                    Notices.Add(notice(ScaffoldNoticeCodes.ExistingAggregateKeepsIdentity, ScaffoldNoticeKind.Warning, $"{existing.Name} (aggregate)",
                        $"{existing.Name} keeps {identity.TypeName} Id because the class already exists; declare " +
                        $"IdentifiedBy<{existing.Name}Id>() on the aggregate or change the class to switch to a strong-typed id."));
                }
            }
            else if (type is not null)
            {
                // GH-6531: the store keys its streams by a string, and nothing else names this one's identity
                identity = identityFrom(type);

                if (_options.StrongTypedIds)
                {
                    Notices.Add(notice(ScaffoldNoticeCodes.StoreKeysStreamsByString, ScaffoldNoticeKind.Warning, $"{aggregate.Name} (aggregate)",
                        $"the event store keys streams by a string (StreamIdentity.AsString), so the {aggregate.Name} stream is keyed by a " +
                        $"string its commands carry rather than a strong-typed Guid; declare IdentifiedBy<TId>() on the aggregate to name another identity."));
                }
            }
            else if (_options.StrongTypedIds)
            {
                identity = written(aggregate.Name + "Id", aggregate);
            }
            else
            {
                identity = Identity.Default;
            }

            _identities[aggregate.Name] = identity;
            return identity;
        }

        /// <summary>
        ///     What the application already says an aggregate's stream identity is (GH-4883), in the order
        ///     <see cref="identityOf" /> reads it: the <see cref="AggregateDescriptor.IdentityType" /> the model carries
        ///     (<c>Declared</c>, and <c>Type</c> its CLR type when one exists), else the aggregate class that already exists
        ///     (<c>Existing</c>, and <c>Type</c> the type of its <c>Id</c>), else <see cref="string" /> when
        ///     <paramref name="streamIdentity" /> says the store keys streams by a string (GH-6531). <c>Type</c> is null when
        ///     none of them names one. <c>Existing</c> is null whenever the model declares the identity, so a caller that
        ///     needs the class resolves it itself. <see cref="SliceScaffolder.StreamKeyOf" /> reads the same, so a pending
        ///     specification arranges a stream the way the handler skeleton starts it (GH-6509).
        /// </summary>
        internal static (TypeDescriptor? Declared, Type? Existing, Type? Type) KnownIdentityOf(EventModelDescriptor model,
            TypeDescriptor aggregate, Func<TypeDescriptor, Type?> resolveType, JasperFx.Events.StreamIdentity? streamIdentity = null)
        {
            if (model.Aggregates.FirstOrDefault(x => EventModelSliceDescriptor.SameType(x.Type, aggregate))?.IdentityType is { } declared)
            {
                // The raw identity types by name, whatever a resolver makes of the BCL
                var raw = declared.FullName switch
                {
                    "System.Guid" => typeof(Guid),
                    "System.String" => typeof(string),
                    "System.Int32" => typeof(int),
                    "System.Int64" => typeof(long),
                    _ => null
                };

                return (declared, null, raw ?? resolveType(declared));
            }

            var existing = resolveType(aggregate);
            if (existing is not null && idPropertyOf(existing) is { } id) return (null, existing, id);

            // GH-6531: nothing in the application names it, so the store's own stream identity is the last word before Guid
            return (null, existing, streamIdentity == JasperFx.Events.StreamIdentity.AsString ? typeof(string) : null);
        }

        /// <summary>The raw Guid or string a strong-typed id wraps, or the type itself when it is not one.</summary>
        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path, run against a built-but-not-started host; never dispatch.")]
        internal static Type RawIdentityOf(Type type)
            => isStrongTypedId(type) ? type.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance)!.PropertyType : type;

        /// <summary>
        ///     The member of a real command that carries a stream's key, by the rule the aggregate handler workflow reads
        ///     it with at runtime (GH-6505, GH-6520). GH-6521: the identity the application already names for the stream
        ///     -- the model's <c>IdentifiedBy&lt;TId&gt;()</c>, an existing class's <c>Id</c>, or the store's string key --
        ///     types the match, so a declared strong-typed id is found by its type before the aggregate class is written.
        ///     <see cref="KnownIdentityOf" /> leaves the class out when the model declares the identity, so it is resolved
        ///     here as well.
        /// </summary>
        private string? streamIdMemberOf(TypeDescriptor stream, Type carrierType)
        {
            var (_, _, known) = KnownIdentityOf(_model, stream, _options.ResolveType, _options.StreamIdentity);
            return Wolverine.Persistence.EventSourcing.AggregateHandling.TryDetermineAggregateIdMember(stream.Name,
                _options.ResolveType(stream), known, carrierType)?.Name;
        }

        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path, run against a built-but-not-started host; never dispatch.")]
        private static Identity identityFrom(Type type)
        {
            if (type == typeof(Guid)) return Identity.Default;
            if (type == typeof(string)) return new Identity("string", null, Strong: false, Minted: false);

            if (isStrongTypedId(type))
            {
                var inner = type.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance)!.PropertyType;
                return new Identity(type.ShortNameInCode(), type.Namespace, Strong: true, Minted: inner == typeof(Guid));
            }

            return new Identity(type == typeof(int) ? "int" : type == typeof(long) ? "long" : type.ShortNameInCode(),
                type.IsPrimitive ? null : type.Namespace, Strong: false, Minted: false);
        }

        // A strong-typed id the scaffold writes: public readonly record struct {name}(Guid Value)
        private Identity written(string name, TypeDescriptor aggregate)
        {
            if (!_writtenIdentities.TryGetValue(name, out var owners)) _writtenIdentities[name] = owners = new List<string>();
            if (!owners.Contains(aggregate.Name)) owners.Add(aggregate.Name);
            return new Identity(name, _options.RootNamespace, Strong: true, Minted: true);
        }

        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path, run against a built-but-not-started host; never dispatch.")]
        private static Type? idPropertyOf(Type type)
            => type.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance)?.PropertyType;

        // What a Query reads is identified like an aggregate when it is one, else like the document it is
        private Identity readIdentity(TypeDescriptor read)
        {
            if (isAggregate(read)) return identityOf(read);
            return _options.ResolveType(read) is { } type && idPropertyOf(type) is { } id ? identityFrom(id) : Identity.Default;
        }

        private bool isAggregate(TypeDescriptor type)
            => _model.Aggregates.Any(x => EventModelSliceDescriptor.SameType(x.Type, type)) ||
               _model.Slices.Any(x => x.AggregateTypes.Any(a => EventModelSliceDescriptor.SameType(a, type)) ||
                                      (x.StartsStream is { } started && EventModelSliceDescriptor.SameType(started, type)));

        private void stubMember(string typeName, Identity identity, string member)
        {
            if (!_stubMembers.TryGetValue(typeName, out var members)) _stubMembers[typeName] = members = new();
            if (members.All(x => x.Member != member)) members.Add((member, identity));
        }

        private bool stubHasMember(string typeName, string member)
            => _stubMembers.TryGetValue(typeName, out var members) && members.Any(x => x.Member == member);

        // GH-4883: what a name-only stub carries. The message that carries the slice's identifiers -- the command,
        // or the event an automation reacts to -- gets one member per stream it identifies, in Guid and strong-typed
        // mode alike: a lone "Id", which [WriteModel] / [ReadModel] find by convention, or "{Aggregate}Id" each when
        // it identifies several. A stream the slice starts with an id it mints is not carried. Events carry an id
        // only where they must: a multi-stream slice's carry each stream's, a DCB slice's carry its tag
        private void planIdentityMembers(EventModelSliceDescriptor slice)
        {
            var aggregates = slice.AggregateTypes.ToList();
            if (slice.StartsStream is { } started && !aggregates.Any(x => EventModelSliceDescriptor.SameType(x, started)))
            {
                aggregates.Add(started);
            }

            // GH-6602: an automation that hands its decision to a command of its own: the command carries the ids
            var splits = HandsItsDecisionToACommand(slice);
            var carrier = splits ? slice.CommandType : slice.ConsumedEvents.Count == 1 ? slice.ConsumedEvents[0] : slice.CommandType;

            bool mintedHere(TypeDescriptor aggregate)
                => slice.StartsStream is { } stream && EventModelSliceDescriptor.SameType(stream, aggregate) && identityOf(aggregate).Minted;

            var carried = aggregates.Where(x => !mintedHere(x)).ToList();
            if (carrier is not null)
            {
                foreach (var aggregate in carried) stubMember(carrier.Name, identityOf(aggregate), IdMemberFor(carried.Count, aggregate));
            }

            if (aggregates.Count > 1)
            {
                foreach (var e in slice.EmittedEvents)
                {
                    foreach (var aggregate in aggregates) stubMember(e.Name, identityOf(aggregate), aggregate.Name + "Id");
                }
            }

            // GH-6370: a stub command carries the id of each read model it reads, so [Entity] can load it. Only a
            // command: an automation reacts to an event, and its todo list is a query, not a load by id. A Query
            // slice's message is stubbed by the query itself
            if (slice.Pattern != SlicePattern.Query && !splits && slice.CommandType is { } command && carrier is not null &&
                EventModelSliceDescriptor.SameType(command, carrier) && _options.ResolveType(carrier) is null)
            {
                // GH-6621: by the member the model keys the read with, when it says
                foreach (var read in slice.ReadsFrom) stubMember(carrier.Name, readIdentity(read), slice.ReadKeyFor(read) ?? read.Name + "Id");
            }

            // GH-6672: an automation's stub command carries the key of each read its handler loads by it
            if (splits && carrier is not null && _options.ResolveType(carrier) is null)
            {
                foreach (var read in slice.ReadsFrom.Where(x => ReadByTheCommand(slice, x)))
                {
                    stubMember(carrier.Name, readIdentity(read), slice.ReadKeyFor(read)!);
                }
            }

            // GH-6370: a stub command carries each tag its declared reads select by -- .Decides<T>().ByTag<TTag>(member)
            // -- as the member the declaration names, typed as the tag, so Load can return the query as declared
            if (slice.AggregateDeclaration == AggregateDeclaration.DeciderModel && slice.DeciderModel is not null &&
                carrier is not null && _options.ResolveType(carrier) is null && slice.Reads.Count > 0 &&
                slice.Reads.All(x => tagTypeOf(x) is { } tag && _options.ResolveType(tag) is not null))
            {
                foreach (var read in slice.Reads)
                {
                    var tagType = _options.ResolveType(tagTypeOf(read)!)!;
                    stubMember(carrier.Name, new Identity(tagType.ShortNameInCode(), tagType.Namespace, Strong: true, Minted: false),
                        read.Member ?? memberNameFor(read.Tag));
                }

                return;
            }

            // A DCB tag is a strong-typed id: the decider model's, declared with IdentifiedBy<TId>() or from the flag.
            // Only for a stub command; a real one names its own tag members
            if (slice.AggregateDeclaration == AggregateDeclaration.DeciderModel && slice.DeciderModel is { } model &&
                carrier is not null && _options.ResolveType(carrier) is null)
            {
                var tag = identityOf(model);
                if (tag.Strong)
                {
                    _dcbTags[slice.Name] = tag;
                    stubMember(carrier.Name, tag, "Id");
                    foreach (var e in slice.EmittedEvents) stubMember(e.Name, tag, "Id");
                }
            }
        }

        // GH-4883: the DCB tag a stub command of each slice carries as its Id
        private readonly Dictionary<string, Identity> _dcbTags = new(StringComparer.Ordinal);

        /// <summary>GH-4883. The member a stub names an identifier by: <c>Id</c> when it carries one, else <c>{Aggregate}Id</c>.</summary>
        private static string IdMemberFor(int identifiers, TypeDescriptor aggregate) => identifiers == 1 ? "Id" : aggregate.Name + "Id";

        // GH-6370: the tag type a declared read selects by, from the model's tag catalogue; null for a tag declared
        // by name only, which no type answers to
        private TypeDescriptor? tagTypeOf(BoundaryReadDescriptor read)
            => _model.Tags.FirstOrDefault(x => string.Equals(x.Name, read.Tag, StringComparison.Ordinal))?.Type is { Name.Length: > 0 } type
                ? type
                : null;

        /// <summary>
        ///     GH-6714. One tag term of a DCB slice's boundary as the scaffold writes it: the events the term reads, which
        ///     <c>Load</c> narrows the tag to with <c>AndEventsOfType</c> and the decider gets <c>Apply</c> methods for, and the
        ///     events the model tags with the same tag that were left out, which the <c>Load</c> TODO names.
        /// </summary>
        /// <param name="Tag">The tag, as the model's tag catalogue names it.</param>
        /// <param name="Reads">The events the term reads. Empty when nothing narrows it: the term then reads every event carrying the tag.</param>
        /// <param name="LeftOut">The events carrying the tag that <paramref name="Reads" /> leaves out.</param>
        /// <param name="Declared">The read named its own events (jasperfx#1382), so nothing was left out by the scaffold.</param>
        internal sealed record BoundaryTerm(string Tag, IReadOnlyList<TypeDescriptor> Reads, IReadOnlyList<TypeDescriptor> LeftOut, bool Declared);

        /// <summary>
        ///     GH-6714 (was GH-6379). What a DCB slice's boundary reads by <paramref name="tag" />. When the read names the
        ///     events it selects (<see cref="BoundaryReadDescriptor.EventTypes" />: a declared
        ///     <c>.Decides&lt;T&gt;().ByTag&lt;TTag&gt;(...).Of&lt;E1, E2&gt;()</c>, GH-6728 / jasperfx#1445, or an import,
        ///     jasperfx#1382), the term reads exactly those. Otherwise the term is narrowed
        ///     to what the slice's own declarations show it reads: the events it appends, the events its examples arrange
        ///     before the act (<c>GivenEvents</c>), and the events a decider that exists already applies -- each only when it
        ///     can carry the tag. Every other event the model tags with the tag is left out, for the <c>Load</c> TODO to
        ///     name. Before GH-6714 the term read every one of them, so a booking raced every roll and cleaning of the room.
        /// </summary>
        private BoundaryTerm boundaryTermOf(EventModelSliceDescriptor slice, TypeDescriptor decider, string tag)
        {
            static void take(List<TypeDescriptor> found, TypeDescriptor type)
            {
                if (!found.Any(x => EventModelSliceDescriptor.SameType(x, type))) found.Add(type);
            }

            // jasperfx#1382, GH-6728 (jasperfx#1445): a read that names the events it selects -- .ByTag<TTag>(...).Of<E1, E2>()
            // -- says it all. The term reads exactly that set, whichever tags the model says the events carry, and nothing
            // was left out by the scaffold, so there is no TODO
            var declaredReads = slice.Reads
                .Where(x => string.Equals(x.Tag, tag, StringComparison.Ordinal) && x.EventTypes.Count > 0)
                .ToList();
            if (declaredReads.Count > 0)
            {
                var declared = new List<TypeDescriptor>();
                foreach (var e in declaredReads.SelectMany(x => x.EventTypes)) take(declared, e);
                return new BoundaryTerm(tag, declared, [], true);
            }

            var known = EventModelBoundaryQueries.KnownEventTags(_model);
            var query = EventModelBoundaryQueries.For(_model, slice).Terms
                .Where(x => string.Equals(x.Tag, tag, StringComparison.Ordinal))
                .SelectMany(x => x.EventTypes)
                .ToList();

            var candidates = new List<TypeDescriptor>();
            foreach (var e in query) take(candidates, e);
            foreach (var tagged in known.Where(x => x.Tags.Contains(tag, StringComparer.Ordinal))) take(candidates, tagged.Event);

            var evidence = new List<TypeDescriptor>();
            foreach (var e in slice.EmittedEvents) take(evidence, e);
            foreach (var e in arrangedEventsOf(slice)) take(evidence, e);
            if (_options.ResolveType(decider) is { } existing)
            {
                foreach (var e in EventModelRoles.AppliedEventsOf(existing)) take(evidence, e);
            }

            var reads = evidence.Where(e => carries(known, e, tag)).ToList();
            var leftOut = candidates.Where(e => !reads.Any(x => EventModelSliceDescriptor.SameType(x, e))).ToList();
            return new BoundaryTerm(tag, reads, leftOut, false);
        }

        // An event no slice reports tags for may carry any of them, as EventModelBoundaryQueries reads it
        private static bool carries(IReadOnlyList<EmittedEventTags> known, TypeDescriptor eventType, string tag)
            => known.FirstOrDefault(x => EventModelSliceDescriptor.SameType(x.Event, eventType)) is not { } tags ||
               tags.Tags.Contains(tag, StringComparer.Ordinal);

        /// <summary>
        ///     GH-6714. The events the slice's examples arrange before the act (<c>GivenEvents</c>), by the names the model
        ///     knows, in the order they first appear. An automation's example acting on the event it reacts to is the event
        ///     handler's, not the command's, and is left out.
        /// </summary>
        private IEnumerable<TypeDescriptor> arrangedEventsOf(EventModelSliceDescriptor slice)
        {
            var events = _model.Slices
                .SelectMany(x => x.EmittedEvents.Concat(x.ConsumedEvents).Concat(x.EventTags.Select(t => t.Event)))
                .ToList();

            foreach (var body in slice.Specifications.Select(x => x.Body).OfType<SpecificationBody>())
            {
                if (body.Act?.Subject is { } subject && slice.ConsumedEvents.Any(x => x.Name == subject)) continue;

                foreach (var given in body.GivenEvents)
                {
                    if (events.FirstOrDefault(x => x.Name == given.Event) is { } type) yield return type;
                }
            }
        }

        /// <summary>
        ///     GH-6714. The tag term of each query term <c>Load</c> writes, keyed by the term's tag type: the model's tag of
        ///     that type, if the model has one.
        /// </summary>
        private string? tagNameOf(string tagType)
            => _model.Tags.FirstOrDefault(x => x.Type is { } type && string.Equals(type.Name, tagType, StringComparison.Ordinal))?.Name;

        /// <summary>
        ///     GH-6714. The body of a DCB slice's <c>Load</c>: the query, each tag narrowed with <c>AndEventsOfType</c> to the
        ///     events its <see cref="BoundaryTerm" /> reads, under one TODO naming the events carrying each tag that were
        ///     left out. One line when it fits, else one term per line.
        /// </summary>
        private IReadOnlyList<string> boundaryLoad(EventModelSliceDescriptor slice, IReadOnlyList<(string Expression, string Type, Type? Clr)> tags,
            IReadOnlyDictionary<string, BoundaryTerm> boundary, SliceFile file)
        {
            var terms = new List<string>();
            var leftOut = new List<string>();
            for (var i = 0; i < tags.Count; i++)
            {
                var (expression, type, _) = tags[i];
                var head = i == 0 ? $"For({expression})" : $"Or({expression})";
                if (tagNameOf(type) is not { } tag || !boundary.TryGetValue(tag, out var term))
                {
                    terms.Add(head);
                    continue;
                }

                // AndEventsOfType takes up to six types, and a second call adds to the first
                var reads = term.Reads.Select(file.Use).ToList();
                terms.Add(head + string.Concat(reads.Chunk(6).Select(x => $".AndEventsOfType<{string.Join(", ", x)}>()")));

                if (term.LeftOut.Count == 0) continue;
                var names = string.Join(", ", term.LeftOut.Select(x => x.Name));
                leftOut.Add(term.Reads.Count == 0
                    ? $"by {type}, which reads every event carrying it until it is narrowed: {names}"
                    : $"by {type}: {names}");
            }

            var lines = new List<string>();
            if (leftOut.Count > 0)
            {
                // GH-6728 (jasperfx#1445): the model can declare them now, with .Of<...>() after the read
                var todo = "TODO: the events this boundary reads. The model does not say (declare them with " +
                           $".Decides<T>().ByTag<TTag>(...).Of<E1, E2>()), so each tag reads only what {slice.Name} appends, what its " +
                           $"examples arrange and what the decider applies already. Add any of these the decision also needs -- {string.Join("; ", leftOut)}";
                lines.AddRange(commentLines(todo, 112));
            }

            var single = $"return EventTagQuery.{string.Join(".", terms)};";
            if (single.Length + 8 <= 120)
            {
                lines.Add(single);
                return lines;
            }

            lines.Add("return EventTagQuery");
            for (var i = 0; i < terms.Count; i++) lines.Add($"    .{terms[i]}{(i == terms.Count - 1 ? ";" : "")}");
            return lines;
        }

        // A comment wrapped at word boundaries, each line starting "// "
        private static IEnumerable<string> commentLines(string text, int width)
        {
            var line = new StringBuilder();
            foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Length > 0 && line.Length + 1 + word.Length > width)
                {
                    yield return "// " + line;
                    line.Clear();
                }

                if (line.Length > 0) line.Append(' ');
                line.Append(word);
            }

            if (line.Length > 0) yield return "// " + line;
        }

        // GH-6370: a read bound by convention takes its value from the command member named like the tag --
        // roomNumber is RoomNumber
        private static string memberNameFor(string tag)
            => tag.Length == 0 ? tag : char.ToUpperInvariant(tag[0]) + tag[1..];

        /// <summary>
        ///     GH-6370. The terms of a DCB slice's <c>EventTagQuery</c>, written from the reads it declares --
        ///     <c>.Decides&lt;T&gt;().ByTag&lt;TTag&gt;(nameof(Command.Member))</c> -- one per tag: the member itself when
        ///     it is the tag, or the tag built around it when it is the plain value the tag wraps. Null when the slice
        ///     declares no read by tag, or one the scaffold cannot bind to a member, so the caller falls back.
        /// </summary>
        private IReadOnlyList<(string Expression, string Type, Type? Clr)>? declaredTagTermsOf(EventModelSliceDescriptor slice,
            TypeDescriptor command, Type? commandType, string argument, SliceFile file)
        {
            if (slice.Reads.Count == 0) return null;

            var terms = new List<(string Expression, string Type, Type? Clr)>();
            foreach (var read in slice.Reads)
            {
                if (tagTypeOf(read) is not { } tag) return null;
                var member = read.Member ?? memberNameFor(read.Tag);

                // A stub command was given the member, typed as the tag, when the identities were planned
                var expression = commandType is null
                    ? stubHasMember(command.Name, member) ? $"{argument}.{member}" : null
                    : tagExpression(commandType, member, tag, argument, file);
                if (expression is null) return null;

                var tagType = _options.ResolveType(tag);
                var tagName = tagType?.ShortNameInCode() ?? tag.Name;
                if (terms.All(x => x.Expression != expression)) terms.Add((expression, tagName, tagType));
            }

            return terms;
        }

        /// <summary>
        ///     GH-6808. The <c>[ReadsBoundaryBy(...)]</c> line above a DCB slice's <c>Load</c>, when the query is written from
        ///     the slice's declared reads and the command carries a strong-typed id of a tag type none of them reads by.
        ///     Null otherwise: with no declaration, or when every tag the command carries is read, the derived model
        ///     already reads the boundary the way <c>Load</c> does.
        /// </summary>
        private static string? readsBoundaryByFor(IReadOnlyList<(string Expression, string Type, Type? Clr)>? declaredTerms,
            Type? commandType, SliceFile file)
        {
            if (declaredTerms is not { Count: > 0 } || commandType is null || declaredTerms.Any(x => x.Clr is null)) return null;

            var read = declaredTerms.Select(x => x.Clr!).Distinct().ToList();
            if (strongTypedIdMembers(commandType).All(x => read.Contains(x.Type))) return null;

            file.Namespaces.Add("Wolverine.Persistence.EventSourcing");
            return $"[ReadsBoundaryBy({string.Join(", ", read.Select(x => $"typeof({file.Use(TypeDescriptor.For(x))})"))})]";
        }

        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path; never dispatch. The command and tag types are the application's own, loaded to write code against them.")]
        [UnconditionalSuppressMessage("Trimming", "IL2072",
            Justification = "CLI scaffold path; never dispatch. The command and tag types are the application's own, loaded to write code against them.")]
        [UnconditionalSuppressMessage("Trimming", "IL2075",
            Justification = "CLI scaffold path; never dispatch. The command and tag types are the application's own, loaded to write code against them.")]
        private string? tagExpression(Type commandType, string member, TypeDescriptor tag, string argument, SliceFile file)
        {
            // The member the declaration names, or for a read bound by convention the one named like the tag
            var found = (MemberInfo?)commandType.GetProperty(member, BindingFlags.Public | BindingFlags.Instance)
                        ?? (MemberInfo?)commandType.GetField(member, BindingFlags.Public | BindingFlags.Instance)
                        ?? commandType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                            .FirstOrDefault(x => x.Name.Equals(member, StringComparison.OrdinalIgnoreCase));
            var memberType = found switch
            {
                PropertyInfo property => property.PropertyType,
                FieldInfo field => field.FieldType,
                _ => null
            };
            if (found is null || memberType is null) return null;

            memberType = Nullable.GetUnderlyingType(memberType) ?? memberType;
            var value = $"{argument}.{found.Name}";

            var tagType = _options.ResolveType(tag);
            if (tagType is null) return memberType.Name == tag.Name ? value : null;
            if (memberType == tagType) return value;

            // The plain value the tag wraps -- an int RoomNumber member for a RoomNumber(int Value) tag
            return tagType.GetConstructors().Any(x => x.GetParameters() is [var parameter] && parameter.ParameterType.IsAssignableFrom(memberType))
                ? $"new {file.Use(tag)}({value})"
                : null;
        }

        // GH-6370: the DCB guidance registers no live aggregation for a [BoundaryAggregate], which the source
        // generator writes an evolver for. GH-6748: nor for one the generator inferred from a [DcbModel] use
        private static bool isBoundaryAggregate(Type type)
            => JasperFx.Events.Aggregation.BoundaryAggregates.IsBoundaryAggregate(type);

        /// <summary>
        ///     GH-6748. Since JasperFx 3.36 (jasperfx#1454) the source generator writes the evolver of a type used as a
        ///     <c>[DcbModel]</c> model with no <c>[BoundaryAggregate]</c> on it, but only from a use in the type's own
        ///     assembly. A decider declared in another assembly than the application's, where the scaffold writes the
        ///     handler that takes it, still needs the attribute.
        /// </summary>
        private bool needsBoundaryAggregateMark(Type decider)
            => !isBoundaryAggregate(decider) && _options.ApplicationAssembly is { } application &&
               decider.Assembly != application;

        /// <summary>
        ///     GH-6672. Whether an automation that hands its decision to a command of its own reads <paramref name="read" />
        ///     in the command's handler rather than the event's: a read keyed by a member of the command --
        ///     <c>Reads&lt;SubmittedCartData, PublishCart&gt;(x =&gt; x.CartId)</c>, or a key declared by name alone, which
        ///     names the slice's command (jasperfx#1427). Any other read -- unkeyed, the automation's todo list, or keyed by
        ///     the event it reacts to -- belongs to the event's handler.
        /// </summary>
        internal static bool ReadByTheCommand(EventModelSliceDescriptor slice, TypeDescriptor read)
        {
            if (slice.CommandType is not { } command) return false;
            if (slice.ReadKeys.FirstOrDefault(x => EventModelSliceDescriptor.SameType(x.ReadModel, read)) is not { } key) return false;

            return key.Message is null || EventModelSliceDescriptor.SameType(key.Message, command);
        }

        // GH-6370: does the message a handler receives carry the id [Entity] loads this read model by --
        // {ReadModel}Id, or a lone Id when nothing else the slice works against could own it?
        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path; never dispatch. The message type is the application's own, loaded to write code against it.")]
        [UnconditionalSuppressMessage("Trimming", "IL2075",
            Justification = "CLI scaffold path; never dispatch. The message type is the application's own, loaded to write code against it.")]
        private bool identifiesRead(EventModelSliceDescriptor slice, TypeDescriptor trigger, TypeDescriptor read)
        {
            var message = _options.ResolveType(trigger);
            var idType = _options.ResolveType(read) is { } document ? idPropertyOf(document) : null;

            bool carries(string member)
            {
                if (message is null) return stubHasMember(trigger.Name, member);

                var type = message.GetProperty(member)?.PropertyType ?? message.GetField(member)?.FieldType;
                return type is not null && (idType is null || type == idType);
            }

            if (carries(read.Name + "Id")) return true;

            return slice.ReadsFrom.Count == 1 && slice.AggregateTypes.Count == 0 && slice.StartsStream is null &&
                   slice.DeciderModel is null && carries("Id");
        }

        /// <summary>The strong-typed ids the scaffolded code names and nothing declares yet (GH-4883).</summary>
        public void ScaffoldIdentityTypes()
        {
            foreach (var (name, owners) in _writtenIdentities)
            {
                var subject = $"{name} (identity)";
                var path = pathFor(Array.Empty<string>(), name);
                if (_options.FileExists(path))
                {
                    Notices.Add(notice(ScaffoldNoticeCodes.FileExists, ScaffoldNoticeKind.Exists, subject,
                        "the file already exists and was left exactly as it is.", path));
                    continue;
                }

                // In the root namespace, so every chapter's namespace sees it
                var file = new SliceFile(this, _options.RootNamespace);
                var writer = file.Body;
                file.Namespaces.Add("System.Diagnostics.CodeAnalysis");
                file.Namespaces.Add("System.Text.Json");
                file.Namespaces.Add("System.Text.Json.Serialization");
                var converter = name + "JsonConverter";
                writer.WriteLine("// Stored as the Guid it wraps, and carried in JSON as that bare Guid");
                writer.WriteLine($"[JsonConverter(typeof({name}.{converter}))]");
                writer.Write($"BLOCK:public readonly record struct {name}(Guid Value) : IParsable<{name}>");
                writer.WriteLine($"public static {name} Parse(string s, IFormatProvider? provider) => new(Guid.Parse(s, provider));");
                writer.BlankLine();
                writer.WriteLine("// The overload Wolverine.Http's generated code binds a route or query string value with");
                writer.Write($"BLOCK:public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out {name} result)");
                writer.WriteLine("var parsed = Guid.TryParse(s, provider, out var value);");
                writer.WriteLine($"result = new {name}(value);");
                writer.WriteLine("return parsed;");
                writer.FinishBlock();
                writer.BlankLine();
                writer.WriteLine("public override string ToString() => Value.ToString();");
                writer.BlankLine();
                writer.WriteLine("// The bare Guid in System.Text.Json -- bodies, messages, documents, events -- and as a dictionary key");
                writer.Write($"BLOCK:public sealed class {converter} : JsonConverter<{name}>");
                writer.WriteLine($"public override {name} Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)");
                writer.WriteLine("    => new(reader.GetGuid());");
                writer.BlankLine();
                writer.WriteLine($"public override void Write(Utf8JsonWriter writer, {name} value, JsonSerializerOptions options)");
                writer.WriteLine("    => writer.WriteStringValue(value.Value);");
                writer.BlankLine();
                writer.WriteLine($"public override {name} ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)");
                writer.WriteLine("    => new(Guid.Parse(reader.GetString()!));");
                writer.BlankLine();
                writer.WriteLine($"public override void WriteAsPropertyName(Utf8JsonWriter writer, {name} value, JsonSerializerOptions options)");
                writer.WriteLine("    => writer.WritePropertyName(value.Value.ToString());");
                writer.FinishBlock();
                writer.FinishBlock();
                add(subject, path, file);
            }
        }

        /// <summary>An aggregate's stream identity, as the scaffolded code spells it (GH-4883).</summary>
        /// <param name="TypeName">The type to write: <c>Guid</c>, <c>string</c> or a strong-typed id such as <c>OrderId</c>.</param>
        /// <param name="Namespace">The namespace that type is declared in, when a file needs a using for it.</param>
        /// <param name="Strong">A wrapper whose <c>Value</c> is the raw stream id.</param>
        /// <param name="Minted">
        ///     A new stream's id is a sequential Guid the handler mints (GH-4888). Otherwise it is a key
        ///     the command has to carry.
        /// </param>
        private sealed record Identity(string TypeName, string? Namespace, bool Strong, bool Minted)
        {
            public static readonly Identity Default = new("Guid", "System", Strong: false, Minted: true);

            public bool IsDefault => this == Default;

            public string Mint => Strong ? $"new {TypeName}(Guid.CreateVersion7())" : "Guid.CreateVersion7()";

            /// <summary>The raw Guid or string a store's StartStream takes.</summary>
            public string Raw(string expression) => Strong ? expression + ".Value" : expression;
        }

        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path, run against a built-but-not-started host; never dispatch.")]
        private static string identityTypeOf(Type? view)
        {
            var id = view?.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance)?.PropertyType;
            return id is null ? "Guid" : id == typeof(Guid) ? "Guid" : id == typeof(string) ? "string" : id.Name;
        }

        private StateType stateType(TypeDescriptor type, EventModelSliceDescriptor slice, bool isView)
        {
            var key = type.Name;
            if (!_stateTypes.TryGetValue(key, out var state))
            {
                _stateTypes[key] = state = new StateType(type, homeOf(slice), isView);
            }

            return state;
        }

        // GH-5360: the stream an emitted event goes to, of the slice's streams: its declared lane, or else the one
        // stream whose existing class already applies (or creates from) it. Null when neither settles it.
        private TypeDescriptor? streamLaneOf(EventModelSliceDescriptor slice, TypeDescriptor emitted,
            IReadOnlyList<TypeDescriptor> streams)
        {
            if (slice.StreamFor(emitted) is { } lane)
            {
                return streams.FirstOrDefault(x => EventModelSliceDescriptor.SameType(x, lane)) ?? lane;
            }

            var applying = streams
                .Where(stream => _options.ResolveType(stream) is { } existing &&
                                 EventModelRoles.AppliedEventsOf(existing)
                                     .Any(applied => EventModelSliceDescriptor.SameType(applied, emitted)))
                .ToList();

            return applying.Count == 1 ? applying[0] : null;
        }

        [UnconditionalSuppressMessage("Trimming", "IL2075",
            Justification = "CLI scaffold path; never dispatch. The command type is the application's own, loaded to write code against it.")]
        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path; never dispatch. The command type is the application's own, loaded to write code against it.")]
        private static bool commandHasMember(Type? type, string name)
            => type is not null && (type.GetProperty(name) is not null || type.GetField(name) is not null);

        private void writeSlice(EventModelSliceDescriptor slice, TypeDescriptor trigger, bool http, string? note = null)
            => writeSlice(slice, [trigger], http, note);

        // GH-5361: an automation that reacts to several events is one handler class with a Handle per event
        private void writeSlice(EventModelSliceDescriptor slice, IReadOnlyList<TypeDescriptor> triggers, bool http, string? note = null)
        {
            var firstTrigger = triggers[0];
            var identifier = IdentifierFor(slice.Name);
            var className = identifier + (http ? "Endpoint" : "Handler");

            // GH-4891: the handler lives in the same file as the command it handles, when that file
            // exists -- one file per slice, the way `bobcat import-event-model` writes them
            var appendTo = appendTargetFor(slice, firstTrigger);
            var path = appendTo ?? pathFor(slice, identifier);

            if (appendTo is null && _options.FileExists(path))
            {
                Notices.Add(notice(ScaffoldNoticeCodes.FileExists, ScaffoldNoticeKind.Exists, slice.Name,
                    "the file already exists and was left exactly as it is.", path));
                return;
            }

            planEmittedEvents(slice);

            var file = new SliceFile(this, appendTo is null ? namespaceFor(slice) : null,
                appendTo is null ? null : namespaceOf(slice, firstTrigger));
            writeHandlerClass(file, slice, triggers, http, className, path, HandlerPart.Whole);

            if (appendTo is not null)
            {
                Files.Add(new ScaffoldFile(appendTo, file.RenderBody())
                {
                    AppendClass = className,
                    Usings = file.UsingsToAppend(),
                    Namespace = namespaceOf(slice, firstTrigger)
                });
                Notices.Add(notice(ScaffoldNoticeCodes.HandlerAppended, ScaffoldNoticeKind.Wrote, slice.Name,
                    $"{className} appended to the file that declares {triggerTypeFor(slice, firstTrigger).Name}.{note}", appendTo));
                return;
            }

            add(slice.Name, path, file, note);
        }

        private void planEmittedEvents(EventModelSliceDescriptor slice)
        {
            // The events this slice appends belong to the aggregates it works against. With more than one stream on
            // the slice, an event could belong to any of them, and planning it as an Apply on all of them is a cross
            // product, most of it wrong (GH-5360). So each event goes to its declared stream lane,
            // .Emits<T>().OnStream<TAggregate>() (jasperfx#1203), or else to the one aggregate whose class already
            // applies it. An event neither settles gets no Apply at all, and a notice says so.
            var emitTargets = slice.AggregateTypes.ToList();
            if (slice.StartsStream is { } startedStream &&
                !emitTargets.Any(x => EventModelSliceDescriptor.SameType(x, startedStream)))
            {
                emitTargets.Add(startedStream);
            }

            // A slice that only decides against several streams, and names no lane, keeps its Applies (GH-4895); it is
            // the slice that also STARTS a stream of another type, or names lanes, whose events are told apart
            var routeEachEvent = emitTargets.Count > 1 && slice.EmittedEvents.Count > 0 &&
                                 (slice.EmittedEventStreams.Count > 0 ||
                                  (slice.StartsStream is not null && slice.AggregateTypes.Count > 0));

            if (routeEachEvent)
            {
                var unplaced = new List<TypeDescriptor>();
                foreach (var emitted in slice.EmittedEvents)
                {
                    var target = streamLaneOf(slice, emitted, emitTargets);
                    if (target is null)
                    {
                        unplaced.Add(emitted);
                    }
                    else
                    {
                        stateType(target, slice, isView: false).Events.Add(emitted);
                    }
                }

                if (unplaced.Count > 0)
                {
                    Notices.Add(notice(ScaffoldNoticeCodes.EmittedEventStreamAmbiguous, ScaffoldNoticeKind.Warning, slice.Name,
                        $"the slice works against {emitTargets.Count} streams ({string.Join(", ", emitTargets.Select(x => x.Name))}), " +
                        $"and nothing says which one {string.Join(", ", unplaced.Select(x => x.Name))} belong(s) to, so no Apply " +
                        "methods were written for those events. Name the stream with .Emits<T>().OnStream<TAggregate>(), " +
                        "or add the Apply/Create methods to the aggregate each event belongs to by hand."));
                }
            }
            else
            {
                foreach (var aggregate in slice.AggregateTypes)
                {
                    stateType(aggregate, slice, isView: false).Events.AddRange(slice.EmittedEvents);
                }

                if (slice.StartsStream is { } started)
                {
                    stateType(started, slice, isView: false).Events.AddRange(slice.EmittedEvents);
                }
            }
        }

        /// <summary>
        ///     One handler (or endpoint) class of a slice, written into <paramref name="file" />: the whole slice, or GH-6602
        ///     one half of an automation that issues a command of its own.
        /// </summary>
        private void writeHandlerClass(SliceFile file, EventModelSliceDescriptor slice, IReadOnlyList<TypeDescriptor> triggers,
            bool http, string className, string path, HandlerPart part)
        {
            var writer = file.Body;
            var identifier = IdentifierFor(slice.Name);

            // GH-6602: the half of an automation that reacts to its events only issues the command; the command's own
            // handler decides, appends and refuses
            var issuesCommand = part == HandlerPart.IssuesCommand;

            // 7.2 rehearsal, F5 (jasperfx#1430): a slice declared StartsOrAppendsTo<T>() starts its stream when it is
            // missing and appends to it when it exists -- a cart that begins with its first item. It loads the stream as
            // a nullable write model, which starts it on the first append, rather than a StartStream that collides
            var startsOrAppends = !issuesCommand && slice.StartsOrAppends && slice.StartsStream is not null;

            // GH-6649 (GH-6648): a translation records what another system reports and never reads the aggregate, so it
            // appends with Storage.AppendEvents<T>(id, ...) -- which starts the stream when it is missing -- rather than
            // taking a [WriteModel] it does not use. Only when the message carries the stream's id
            var appendedStream = part == HandlerPart.Whole && triggers.Count == 1 ? AppendedStreamOf(slice) : null;
            var appendedId = appendedStream is null ? null : appendedStreamIdOf(slice, appendedStream, triggers[0], file);
            var appendOnly = appendedId is not null;
            if (appendOnly) startsOrAppends = false;

            // A stream the slice only starts has no aggregate to load yet, so it is never a [WriteModel]
            var aggregates = issuesCommand || appendOnly
                ? new List<TypeDescriptor>()
                : slice.AggregateTypes
                    .Where(x => slice.StartsStream is null || startsOrAppends || !EventModelSliceDescriptor.SameType(x, slice.StartsStream))
                    .ToList();
            // GH-4895: two or more aggregates are one IEventStream<T> each, so there is no single
            // aggregate for the typed shapes or for Validate
            var multiStream = aggregates.Count > 1;
            var aggregateType = multiStream ? null : aggregates.FirstOrDefault();

            // GH-7024: a Command slice against an event-sourced actor gets the actor path (writeActorCommand). Any other
            // slice declared against an actor -- an automation's command, a translation, an actor that is not event
            // sourced -- still gets the handler an aggregate would, which decides against the actor past its mailbox.
            // Said in a TODO above the handler and in a warning
            var actorTodos = new List<string>();
            if (!issuesCommand)
            {
                var actorStreams = slice.AggregateTypes.Concat(slice.StartsStream is { } startedStream ? [startedStream] : Array.Empty<TypeDescriptor>())
                    .DistinctBy(x => x.Name).ToList();
                foreach (var actor in actorStreams.Where(x => _options.ResolveType(x) is { } resolved && ActorTypes.IsActorType(resolved)))
                {
                    var command = slice.CommandType?.Name ?? slice.Name;
                    actorTodos.Add($"// TODO: {actor.Name} is an actor, and this handler decides against it past the actor's mailbox. " +
                                   $"Handle {command} on {actor.Name} instead, and send {command} to the actor");
                    Notices.Add(notice(ScaffoldNoticeCodes.SliceOnActor, ScaffoldNoticeKind.Warning, slice.Name,
                        $"the slice is declared against {actor.Name}, which is an actor. The handler the scaffold wrote decides against it " +
                        $"itself, past the actor's mailbox, so the actor's messages no longer run one at a time on the node that owns it. " +
                        $"Move the decision into a Handle({command}) method on {actor.Name}, and send {command} to the actor. Only a Command " +
                        "slice against an event-sourced actor gets that from the scaffold.",
                        path));
                }
            }

            writer.Write($"BLOCK:public static class {className}");
            var firstMethod = true;

            // GH-6370: the reads no trigger identifies, so the handler queries them rather than loading them by id
            var unidentifiedReads = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var trigger in triggers)
            {
                if (!firstMethod) writer.BlankLine();
                firstMethod = false;

                var triggerName = file.Use(trigger);
                // The command is just `command`, whatever its type is called; an event that triggers an
                // automation keeps its own name
                var triggerArgument = slice.CommandType is { } sliceCommand && EventModelSliceDescriptor.SameType(sliceCommand, trigger)
                    ? "command"
                    : argumentFor(triggerName);

                var parameters = new List<string> { $"{triggerName} {triggerArgument}" };
                var shape = new List<string>();

                // GH-6370: the read models the handler queries rather than loads, said above the shape
                var readTodos = new List<string>(actorTodos);

                // The documents the handler loads with [Entity], as an HTTP endpoint's Validate takes them: the same type
                // and name with no attribute, so its guards see what the body sees (7.2 rehearsal, F10). Wolverine passes
                // the value the endpoint already loaded
                // GH-6684: and whether the slice publishes it, so only passes it on
                var loadedReads = new List<(string Parameter, bool PassedOn)>();

                // GH-6602: [WriteModel] finds the stream by an id the message carries, and Wolverine refuses a handler
                // whose message carries none when it compiles it -- the host stops, and every specification fails. An
                // event an automation reacts to often identifies no stream (a price change fans out to every cart), so
                // the handler is not given the aggregate it cannot load: it says to issue a command that carries the id
                var withheld = aggregateType is not null && part == HandlerPart.Whole && reactsToEvent(slice, trigger) &&
                               !carriesStreamId(trigger, aggregateType);
                var decided = withheld ? null : aggregateType;
                var decides = !issuesCommand && !withheld;

                string? aggregateName = null;
                string? aggregateArgument = null;
                if (decided is not null)
                {
                    file.Namespaces.Add("Wolverine.Persistence.EventSourcing");
                    aggregateName = file.Use(decided);
                    aggregateArgument = argumentFor(aggregateName);

                    // F5: null when the stream does not exist yet; the first append starts it
                    if (startsOrAppends) aggregateName += "?";
                    parameters.Add($"[WriteModel] {aggregateName} {aggregateArgument}");
                }
                else if (withheld)
                {
                    var name = file.Use(aggregateType!);
                    readTodos.Add($"// TODO: nothing on {triggerName} identifies the {name} stream: declare the .Command<T>() the automation issues, or give {triggerName} a {aggregateType!.Name}Id");
                    shape.Add($"issue a command carrying the {name}'s id, and append {(slice.EmittedEvents.Count == 0 ? "its events" : string.Join(", ", slice.EmittedEvents.Select(x => x.Name)))} in that command's handler");
                    Notices.Add(notice(ScaffoldNoticeCodes.TriggerWithoutStreamId, ScaffoldNoticeKind.Warning, slice.Name,
                        $"nothing on {triggerName} identifies the {name} stream the automation decides against, so its handler takes no [WriteModel] {name} " +
                        "(Wolverine would refuse the handler when it compiles it, and the host would not start) and its body is a TODO. " +
                        $"Declare the command the automation issues, .Command<T>() carrying the {name}'s id, and scaffold again: " +
                        $"the automation's handler then issues it, and the command's handler decides against the {name}.", path));
                }

                // GH-4895: a command that decides against several streams takes each as an IEventStream<T>,
                // found by its own {Aggregate}Id member of the command -- the same [WriteModel(name)] lookup
                // the multi-stream aggregate handler workflow already uses
                var streams = new List<(string Argument, string Event)>();
                if (multiStream)
                {
                    file.Namespaces.Add("JasperFx.Events");
                    file.Namespaces.Add("Wolverine.Persistence.EventSourcing");
                    var commandType = _options.ResolveType(triggerTypeFor(slice, trigger));
                    foreach (var aggregate in aggregates)
                    {
                        var name = file.Use(aggregate);
                        var argument = argumentFor(name) + "Stream";
                        var idMember = aggregate.Name + "Id";
                        var hasMember = commandHasMember(commandType, idMember) ||
                                        (commandType is null && stubHasMember(triggerTypeFor(slice, trigger).Name, idMember));
                        var source = hasMember ? $"nameof({triggerName}.{idMember})" : $"\"{idMember}\"";
                        if (!hasMember)
                        {
                            shape.Add($"// TODO: {triggerName} needs a {idMember} member identifying the {name} stream");
                            Notices.Add(notice(ScaffoldNoticeCodes.MissingStreamIdMember, ScaffoldNoticeKind.Warning, slice.Name,
                                $"the command decides against {aggregates.Count} streams, and {triggerName} has no {idMember} member to identify the {name} one. Add it to the command."));
                        }

                        parameters.Add($"[WriteModel({source})] IEventStream<{name}> {argument}");
                        streams.Add((argument, name));
                    }
                }

                // GH-6370: [Entity] loads a document by an id the message carries -- {ReadModel}Id, or a lone Id -- and
                // Wolverine refuses a handler whose message carries neither (InvalidEntityLoadUsageException) the moment
                // it compiles it. An automation's todo list is a query over a read model rather than a load by id, so
                // a read the trigger does not identify is not a parameter: the handler says how to read it instead
                // GH-6672: an automation's two handlers share its reads. A read keyed by the command it issues --
                // Reads<SubmittedCartData, PublishCart>(x => x.CartId) -- is the command's handler's, which needs it to
                // decide; every other read, the automation's todo list among them, is the event's handler's
                var reads = slice.ReadsFrom.Where(read => part switch
                {
                    HandlerPart.DecidesCommand => ReadByTheCommand(slice, read),
                    HandlerPart.IssuesCommand => !ReadByTheCommand(slice, read),
                    _ => true
                });
                foreach (var read in reads)
                {
                    var name = file.Use(read);

                    // GH-6621: the model says which member of the message keys the read -- Reads<T, TMessage>(x => x.Key),
                    // jasperfx#1427 -- so [Entity] loads it by that member. Nullable, for a key that may find nothing:
                    // [Entity] reads Required off the nullability (GH-6625), so a missing document is a null, not a 404
                    if (slice.ReadKeyFor(read) is { Length: > 0 } key)
                    {
                        file.Namespaces.Add("Wolverine.Persistence");
                        parameters.Add($"[Entity(nameof({triggerName}.{key}))] {name}? {argumentFor(name)}");
                        loadedReads.Add(($"{name}? {argumentFor(name)}", publishes(slice, read)));
                        continue;
                    }

                    if (identifiesRead(slice, trigger, read))
                    {
                        file.Namespaces.Add("Wolverine.Persistence");
                        parameters.Add($"[Entity] {name} {argumentFor(name)}");
                        loadedReads.Add(($"{name} {argumentFor(name)}", publishes(slice, read)));
                        continue;
                    }

                    readTodos.Add($"// TODO: read the {name}: query it in a Load method on this class, or give {triggerName} a {read.Name}Id for [Entity]");
                    unidentifiedReads.Add(name);
                }

                var emitted = decides ? slice.EmittedEvents.Select(x => file.Use(x)).ToList() : new List<string>();

                // GH-6621: said after the shape, when the slice emits a failure event as the alternative to its success
                string? failureNote = null;
                var startsStream = issuesCommand || startsOrAppends || appendOnly ? null : slice.StartsStream;

                // GH-6602: the half that issues the command issues nothing else; what the slice publishes, its command's
                // handler does
                var outgoing = issuesCommand ? new List<TypeDescriptor>() : slice.PublishedMessages.ToList();
                if (!issuesCommand && slice.CommandType is { } command && !EventModelSliceDescriptor.SameType(command, trigger))
                {
                    // an automation issues its command
                    outgoing.Insert(0, command);
                }

                // GH-4889: a slice that appends at most one event to the stream it loads, and does nothing
                // else, says what it emits in its signature -- TEvent, or TEvent? (GH-6649) -- so it needs no [Emits]. Returning
                // null appends nothing (GH-4309).
                // GH-6006 (jasperfx#1297): one guard per refusal the slice declares with Refuses("..."), the message
                // in place, so a specification's ThenRefusedWith("...") has something to bind to on day one. The
                // RULE behind each guard is the one thing the model cannot say, so it is a TODO.
                var refusals = slice.RejectionReasons.Count > 0 &&
                               (http || (slice.CommandType is { } guarded && EventModelSliceDescriptor.SameType(guarded, trigger)))
                    ? slice.RejectionReasons
                    : Array.Empty<string>();

                // GH-6684: a command only an automation issues records nothing when a guard holds, rather than throwing
                var refusalRecordsNothing = !http && !issuesCommand && refusals.Count > 0 && RefusalRecordsNothing(_model, slice);

                var typedEvent = decided is not null && !multiStream && startsStream is null && emitted.Count == 1 &&
                                 outgoing.Count == 0 && slice.ReadModelTypes.Count == 0;

                // What the handler returns, in the store-agnostic vocabulary
                var returns = new List<string>();

                // GH-4865: a DCB slice's Load body, the EventTagQuery its decision reads; null for a TODO
                IReadOnlyList<string>? deciderLoad = null;
                string? readsBoundaryBy = null;

                // GH-6369: the decider as Validate takes it -- null when no event matched the query yet
                string? deciderParameter = null;
                var isDecider = !issuesCommand && slice.AggregateDeclaration == AggregateDeclaration.DeciderModel && slice.DeciderModel is not null;

                if (appendOnly)
                {
                    // GH-6649 (GH-6648): no load, no version check -- the events go onto the stream as reported
                    file.Namespaces.Add("Wolverine.Persistence");
                    var name = file.Use(appendedStream!);
                    returns.Add($"AppendEvents<{name}>");

                    var failures = emitted.Where(IsFailureEvent).ToList();
                    var successes = failures.Count == emitted.Count ? emitted : emitted.Except(failures).ToList();
                    shape.Add($"// No optimistic concurrency check: use [WriteModel] {name} or [WriteAggregate] if the decision needs one");
                    shape.Add($"return Storage.AppendEvents<{name}>({appendedId}, {string.Join(", ", successes.Select(x => $"new {x}(...)"))});");
                    if (failures.Count > 0 && failures.Count < emitted.Count) failureNote = $"{string.Join(" or ", failures)} instead when it fails";
                }
                else if (startsStream is { } stream)
                {
                    file.Namespaces.Add("Wolverine.Persistence");
                    returns.Add("StartStream");
                    var events = emitted.Count == 0 ? "/* the events that start it */" : string.Join(", ", emitted.Select(x => $"new {x}(...)"));

                    // GH-4883: the stream's identity -- Guid, a string or other key, or a strong-typed id wrapping either
                    var identity = identityOf(stream);
                    var idType = file.Use(identity);

                    // A command that already carries the stream's id -- by the rule the aggregate handler workflow reads
                    // it with at runtime: [Identity], {Aggregate}Id, Id -- starts the stream under that id. AddItem(CartId, ...)
                    // starts the cart its caller named, and a translation's ExternalInventoryChanged(ProductId, ...) the
                    // product's own stream, not a new random one per message (7.2 rehearsal, F9)
                    var carried = identity.Minted && _options.ResolveType(trigger) is { } carrier
                        ? streamIdMemberOf(stream, carrier)
                        : null;

                    if (carried is not null)
                    {
                        shape.Add($"var id = {triggerArgument}.{carried};");
                    }
                    else if (identity.Minted)
                    {
                        // GH-4888: a sequential (version 7) Guid, never Guid.NewGuid() -- a random stream id
                        // fragments the event store's indexes. Only when the command carries no id of its own
                        shape.Add($"var id = {identity.Mint};");
                    }
                    else
                    {
                        // A key that is not a Guid cannot be made up in the handler: the message has to carry it. GH-6505: a
                        // real message carries it where the aggregate handler workflow reads a stream id at runtime --
                        // [Identity], then {Aggregate}Id, then Id, each of the stream id's type (GH-6520), then the one member
                        // of the stream's strong-typed id -- so the skeleton and the next [WriteModel] handler on the stream
                        // agree. A stub carries what the scaffold gives it: a lone Id, or {Aggregate}Id when it identifies
                        // several streams
                        var carrierType = _options.ResolveType(trigger);
                        var member = carrierType is null
                            ? new[] { stream.Name + "Id", "Id" }.FirstOrDefault(x => stubHasMember(trigger.Name, x))
                            : streamIdMemberOf(stream, carrierType);
                        if (member is null)
                        {
                            member = stream.Name + "Id";
                            shape.Add($"// TODO: {triggerName} needs a member carrying the {stream.Name}'s key ({idType}): mark it [Identity], or name it {member}");
                            Notices.Add(notice(ScaffoldNoticeCodes.MissingStreamIdMember, ScaffoldNoticeKind.Warning, slice.Name,
                                $"the {stream.Name} stream is keyed by a {idType}, which the handler cannot make up, and {triggerName} has no member to carry it: none is marked [Identity] or is a {idType} named {member} or Id. Mark the member that carries it with [Identity], or add a {member} member to the message."));
                        }

                        shape.Add($"var id = {triggerArgument}.{member};");
                    }

                    var raw = identity.Raw("id");
                    if (http)
                    {
                        // GH-4927: an HTTP caller learns the id the endpoint assigned, from a 201 and its Location
                        returns.Insert(0, $"CreationResponse<{idType}>");
                        var location = RouteFor(IdentifierFor(stream.Name));
                        shape.Add($"return (new CreationResponse<{idType}>($\"{location}/{{{raw}}}\", id), Storage.StartStream<{file.Use(stream)}>({raw}, {events}));");
                    }
                    else
                    {
                        shape.Add($"return Storage.StartStream<{file.Use(stream)}>({raw}, {events});");
                    }
                }
                else if (typedEvent)
                {
                    // GH-6649: the event the command records whenever it is accepted, so not nullable -- unless the model's
                    // own examples say the command can be accepted and record nothing (a NothingEmitted outcome)
                    if (mayRecordNothing(slice) || refusalRecordsNothing)
                    {
                        returns.Add($"{emitted[0]}?");
                        shape.Add($"return new {emitted[0]}(...); or null to record nothing");
                    }
                    else
                    {
                        returns.Add(emitted[0]);
                        shape.Add($"return new {emitted[0]}(...);");
                    }
                }
                else if (emitted.Count > 0 && decided is not null)
                {
                    file.Namespaces.Add("Wolverine.Persistence.EventSourcing");
                    returns.Add("EventsToAppend");

                    // GH-6621: an event recording a failure is the alternative to the success, never appended beside it
                    var failures = emitted.Where(IsFailureEvent).ToList();
                    var successes = failures.Count == emitted.Count ? emitted : emitted.Except(failures).ToList();
                    // F5: the events that create the stream go first, and only when there is no stream yet
                    var creating = startsOrAppends
                        ? successes.Where(x => IsCreationEvent(x, decided.Name)).ToList()
                        : [];
                    if (creating.Count > 0 && creating.Count < successes.Count)
                    {
                        shape.Add("var events = new EventsToAppend();");
                        foreach (var e in creating) shape.Add($"if ({aggregateArgument} is null) events += new {e}(...);");
                        foreach (var e in successes.Except(creating)) shape.Add($"events += new {e}(...);");
                        shape.Add("return events;");
                    }
                    else
                    {
                        shape.AddRange(eventsToAppend(successes));
                    }
                    if (failures.Count > 0 && failures.Count < emitted.Count) failureNote = $"{string.Join(" or ", failures)} instead when it fails";
                }
                else if (multiStream)
                {
                    // Each event goes onto the stream it belongs to; the generator reads which from the body
                    shape.Add($"append each event to the stream it belongs to ({string.Join(", ", streams.Select(x => x.Argument))}):");
                    foreach (var e in emitted)
                    {
                        shape.Add($"{streams[0].Argument}.AppendOne(new {e}(...));");
                    }
                }
                else if (!issuesCommand && slice.AggregateDeclaration == AggregateDeclaration.DeciderModel && slice.DeciderModel is { } model)
                {
                    // GH-4865: a DCB decider model (jasperfx#994) is a self-aggregate. The handler takes it through
                    // [DcbModel], fetched by the EventTagQuery its Load method returns, and whatever it returns is
                    // appended through that boundary. The decider folds what the slice emits
                    file.Namespaces.Add("JasperFx.Events.Tags");
                    file.Namespaces.Add("Wolverine.Persistence.EventSourcing");
                    var decider = file.Use(model);

                    // GH-6379: [DcbModel] is not Required, so Wolverine passes null until an event matches the query;
                    // the skeleton says so, as the Validate method's parameter already did (GH-6369)
                    parameters.Add($"[DcbModel] {decider}? {argumentFor(decider)}");
                    deciderParameter = $"{decider}? {argumentFor(decider)}";

                    // The decider folds what the slice emits and, GH-6379, what its boundary reads. GH-6714: only the
                    // events the slice's declarations show it reads (boundaryTermOf), not every event carrying the tag.
                    // GH-6748: a boundary model the source generator infers from the [DcbModel] use (GH-6714 marked it
                    // [BoundaryAggregate]; now only a decider in another assembly is)
                    var deciderState = stateType(model, slice, isView: false);
                    deciderState.Boundary = true;

                    if (emitted.Count == 1 && outgoing.Count == 0 && !refusalRecordsNothing)
                    {
                        returns.Add(emitted[0]);
                        shape.Add($"return new {emitted[0]}(...); appended through the {decider} boundary");
                    }
                    else if (emitted.Count > 0)
                    {
                        returns.Add("EventsToAppend");
                        shape.AddRange(eventsToAppend(emitted));
                    }

                    // GH-6370: the reads the slice declares -- .Decides<T>().ByTag<TTag>(member) -- say which command
                    // member each tag's value comes from, so the query is written from the declaration. Without
                    // one, the tags the decision reads are the command's strong-typed ids, each a tag
                    var commandType = _options.ResolveType(triggerTypeFor(slice, trigger));
                    var declaredTerms = declaredTagTermsOf(slice, triggerTypeFor(slice, trigger), commandType, triggerArgument, file);
                    var tags = declaredTerms
                               ?? (commandType is not null
                                   ? strongTypedIdMembers(commandType).Select(x => ($"{triggerArgument}.{x.Member}", x.Type.Name, (Type?)x.Type)).ToList()
                                   // GH-4883: a stub command carries the decider model's tag as its Id, a type the
                                   // scaffold writes, so no store has registered it yet
                                   : _dcbTags.TryGetValue(slice.Name, out var tag) && stubHasMember(triggerTypeFor(slice, trigger).Name, "Id")
                                       ? [($"{triggerArgument}.Id", tag.TypeName, null)]
                                       : (IReadOnlyList<(string Expression, string Type, Type? Clr)>)[]);
                    // GH-6714: each tag the decision reads -- the declared reads, and the tag of each term Load writes --
                    // narrowed to the events the slice's declarations show it reads
                    var termTags = slice.Reads
                        .Where(x => x.Kind == BoundaryReadKind.Model && EventModelSliceDescriptor.SameType(x.Type, model))
                        .Select(x => x.Tag)
                        .Concat(tags.Select(x => tagNameOf(x.Type)).OfType<string>())
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    var boundary = termTags.ToDictionary(x => x, x => boundaryTermOf(slice, model, x), StringComparer.Ordinal);

                    // GH-6728 (jasperfx#1445): when every read of the decider declares its events (.Of<...>()), the decider
                    // folds exactly those -- an Apply for an event the boundary never reads would be dead code, and the
                    // derived model would report it as a boundary disagreement. Otherwise it folds what the slice emits too
                    if (boundary.Count == 0 || boundary.Values.Any(x => !x.Declared)) deciderState.Events.AddRange(slice.EmittedEvents);
                    foreach (var term in boundary.Values) deciderState.Events.AddRange(term.Reads);

                    deciderLoad = tags.Count == 0 ? null : boundaryLoad(slice, tags, boundary, file);

                    // GH-6808: a Load written from declared reads that leave out a tag the command carries says so, or the
                    // derived model, which can't read Load(), reads the boundary by that tag too and disagrees with the
                    // declaration it was written from
                    readsBoundaryBy = readsBoundaryByFor(declaredTerms, commandType, file);

                    if (tags.Count == 0)
                    {
                        Notices.Add(notice(ScaffoldNoticeCodes.DcbWithoutTagMembers, ScaffoldNoticeKind.Warning, slice.Name,
                            $"the slice decides through the DCB decider model {decider}, but {triggerName} has no strong-typed id member to tag the query with, " +
                            "and the slice declares no read by tag the scaffold can bind to a member of it (.Decides<T>().ByTag<TTag>(nameof(Command.Member))), " +
                            "so its Load method is a TODO. A DCB tag is a strong-typed identifier (GH-4883)."));
                    }

                    // GH-6370: a boundary model is folded by the evolver the source generator writes for it, so
                    // registering it as a live aggregation is advice the DCB guidance says not to follow. GH-6748: the
                    // generator writes it from the [DcbModel] use, with no [BoundaryAggregate], unless the decider is
                    // declared in another assembly, which the scaffold marks where it writes the Apply methods
                    var deciderNeedsMark = _options.ResolveType(model) is { } deciderType && needsBoundaryAggregateMark(deciderType);
                    var markDecider = $"{decider} is declared in another assembly than the handler, where the source generator cannot see its [DcbModel] use, " +
                                      "so it is marked [BoundaryAggregate] (JasperFx.Events.Aggregation) where the scaffold writes its Apply methods " +
                                      "-- mark it yourself if it has them all already -- so the source generator writes the evolver [DcbModel] " +
                                      "fetches it with, and it needs no registration of its own: no live single-stream aggregation.";
                    var registerDecider = deciderNeedsMark
                        ? ". " + markDecider
                        : $". {decider} is a DCB boundary model, folded by the evolver the source generator writes for its [DcbModel] use, " +
                          "so it needs no [BoundaryAggregate] and no registration of its own.";

                    // GH-6379: only the tag types the store does not register already, when the scaffold can see the
                    // store's registrations (run against a host); otherwise every one, "if you haven't already"
                    var registered = _options.RegisteredTagTypes;
                    bool isRegistered((string Expression, string Type, Type? Clr) tag)
                        => registered is not null && tag.Clr is not null && registered.Contains(tag.Clr);

                    var toRegister = tags.Where(x => !isRegistered(x)).Select(x => x.Type).Distinct().ToList();
                    var alreadyRegistered = tags.Where(isRegistered).Select(x => x.Type).Distinct().ToList();

                    if (tags.Count > 0 && toRegister.Count == 0)
                    {
                        // Every tag the decision reads is registered: the decider is all that may be left to say
                        if (deciderNeedsMark)
                        {
                            Notices.Add(notice(ScaffoldNoticeCodes.RegisterDcbTags, ScaffoldNoticeKind.Edit, slice.Name,
                                $"the event store registers the tag type(s) the decision reads ({string.Join(", ", alreadyRegistered)}) already. " +
                                markDecider));
                        }
                    }
                    else
                    {
                        Notices.Add(notice(ScaffoldNoticeCodes.RegisterDcbTags, ScaffoldNoticeKind.Edit, slice.Name,
                            $"register each tag type{(toRegister.Count == 0 ? "" : $" ({string.Join(", ", toRegister)})")} with the event store" +
                            (registered is null ? " if you haven't already" : "") +
                            registerDecider +
                            // GH-4883: the registration itself, the same call on Marten, Polecat and Fisher
                            (toRegister.Count == 0 ? "" : " In the store's configuration: " +
                                string.Join(" ", toRegister.Select(x => $"opts.Events.RegisterTagType<{x}>();"))) +
                            (alreadyRegistered.Count == 0 ? "" : $" The store registers {string.Join(", ", alreadyRegistered)} already.")));
                    }
                }
                else if (!issuesCommand && slice.AggregateDeclaration == AggregateDeclaration.DeciderModel)
                {
                    // A decider model declared by a name no type answers to: nothing to take or fold
                    shape.Add("// TODO: this slice decides through a DCB decider model the scaffold cannot resolve.");
                    Notices.Add(notice(ScaffoldNoticeCodes.DcbModelUnresolved, ScaffoldNoticeKind.Warning, slice.Name,
                        "the slice declares a DCB decider model the scaffold cannot resolve, so its handler is a TODO."));
                }
                else if (slice.AggregateDeclaration == AggregateDeclaration.None && emitted.Count > 0)
                {
                    // GH-4919: deliberately no aggregate (.NoAggregate()) -- legitimate only for a slice that purely
                    // starts a stream, so the shape is a stream with no aggregate type (GH-4892), and no warning
                    file.Namespaces.Add("Wolverine.Persistence");
                    returns.Add("StartStream");
                    shape.Add("var id = Guid.CreateVersion7();");
                    shape.Add($"return Storage.StartStream(id, {string.Join(", ", emitted.Select(x => $"new {x}(...)"))});");
                }
                else if (emitted.Count > 0)
                {
                    // GH-4895: the model names no aggregate. A stream with no aggregate type (GH-4892) is only
                    // right for a slice that purely starts one, which the model has not said this one does --
                    // so no append to an untyped stream is guessed. The handler says what to declare.
                    var events = string.Join(", ", emitted.Select(x => $"new {x}(...)"));
                    shape.Add("// TODO: declare the aggregate this decides against -- .Against<T>(), or .StartsStream<T>() -- and scaffold again");
                    shape.Add($"decide against an aggregate, or purely start a stream: return Storage.StartStream(Guid.CreateVersion7(), {events});");
                    Notices.Add(notice(ScaffoldNoticeCodes.NoAggregate, ScaffoldNoticeKind.Warning, slice.Name,
                        "the model names no aggregate this command decides against, so its handler is a TODO. Declare .Against<T>() (or .StartsStream<T>() if it only starts a stream) and scaffold again."));
                }

                if (issuesCommand && issuesOneCommand(slice, trigger))
                {
                    // GH-6649: the event identifies the one aggregate the command decides against, and the automation reads
                    // nothing but what that id loads, so there is at most one command to issue: TCommand?, null for none
                    var issued = file.Use(slice.CommandType!);
                    returns.Add($"{issued}?");
                    shape.Add($"return new {issued}(...); or null to issue nothing");
                }
                else if (issuesCommand)
                {
                    // GH-6602: an automation's event fans out -- a price change touches every cart holding the product --
                    // so its handler issues one command per item on the automation's to-do list, each cascaded
                    file.Namespaces.Add("System.Collections.Generic");
                    var issued = file.Use(slice.CommandType!);
                    returns.Add($"IEnumerable<{issued}>");
                    // GH-6621: with nothing to read, the event identifies the one item there is
                    shape.Add(slice.ReadsFrom.Count == 0
                        ? $"return [new {issued}(...)];"
                        : $"return one {issued} per item on the automation's to-do list: toDo.Select(item => new {issued}(...))");
                }

                if (outgoing.Count > 0)
                {
                    file.Namespaces.Add("Wolverine");
                    returns.Add("OutgoingMessages");
                    shape.Add($"return new OutgoingMessages {{ {string.Join(", ", outgoing.Select(x => $"new {file.Use(x)}(...)"))} }};");
                }

                foreach (var produced in slice.ReadModelTypes.Where(_ => !issuesCommand))
                {
                    file.Namespaces.Add("Wolverine.Persistence");
                    var name = file.Use(produced);
                    returns.Add($"IStorageAction<{name}>");
                    shape.Add($"return Storage.Insert(new {name}(...));");
                }

                // GH-6621: what a tuple-returning handler returns, as one return of the tuple
                var returning = shape.Where(x => x.StartsWith("return ", StringComparison.Ordinal) && x.EndsWith(';')).ToList();
                if (returning.Count > 1 && returning.Count == returns.Count)
                {
                    var tuple = $"return ({string.Join(", ", returning.Select(x => x["return ".Length..^1]))});";
                    var first = shape.IndexOf(returning[0]);
                    shape.RemoveAll(returning.Contains);
                    shape.Insert(Math.Min(first, shape.Count), tuple);
                }

                if (failureNote is not null) shape.Add(failureNote);

                var returnType = returns.Count switch
                {
                    0 => "void",
                    1 => returns[0],
                    _ => $"({string.Join(", ", returns)})"
                };


                // GH-6369: a DCB slice's Load comes first, and it is only the load step. The route attributes
                // belong on the decide method: written above Load, they made Wolverine.HTTP compile Load as the
                // endpoint AND as its own load step, and every request answered 500 with CS0128
                if (isDecider)
                {
                    if (readsBoundaryBy is not null) writer.WriteLine(readsBoundaryBy);
                    writer.Write($"BLOCK:public static EventTagQuery Load({triggerName} {triggerArgument})");
                    if (deciderLoad is null)
                    {
                        foreach (var line in throwing(null, $"TODO: the tags {slice.Name} reads -- return EventTagQuery.For(command.SomeId).Or(command.OtherId);", 8)) writer.WriteLine(line);
                    }
                    else
                    {
                        foreach (var line in deciderLoad) writer.WriteLine(line);
                    }

                    writer.FinishBlock();
                    writer.BlankLine();
                }

                if (http) file.Namespaces.Add("Wolverine.Http");

                // GH-6621: a Validate only where the model declares something to refuse; one guard per refusal
                if (http && refusals.Count > 0)
                {
                    // GH-6649: IEnumerable<string>, a yield return per refusal. Wolverine.HTTP answers the messages with a 400
                    // ProblemDetails (their "errors"), and the method is a pure function a unit test calls directly
                    file.Namespaces.Add("System.Collections.Generic");

                    var validateParameters = aggregateArgument is null
                        ? new List<string> { $"{triggerName} {triggerArgument}" }
                        : new List<string> { $"{triggerName} {triggerArgument}", $"{aggregateName} {aggregateArgument}" };

                    // F10: and on every document the endpoint loads, so a refusal like "The product is out of stock" can see
                    // the Inventories it is about. GH-6684: but not a document the endpoint only passes on -- one it publishes,
                    // as RetryCartPublication sends the SubmittedCartData it loads -- which no guard decides on; the [Entity]
                    // on the endpoint already answers 404 when it is required and missing
                    validateParameters.AddRange(loadedReads.Where(x => !x.PassedOn).Select(x => x.Parameter));

                    // GH-6369: a DCB endpoint's guards decide on the model its Load query folds
                    if (deciderParameter is not null) validateParameters.Add(deciderParameter);

                    writer.Write(signature("public static IEnumerable<string> Validate", validateParameters));

                    // An HTTP endpoint refuses with the messages Validate yields, which the spec's ThenRefusedWith reads
                    writeRefusalGuards(writer, refusals, reason => $"yield return {literal(reason)};");
                    writer.FinishBlock();
                    writer.BlankLine();

                    var classNamespace = file.Namespace ?? namespaceOf(slice, trigger) ?? namespaceFor(slice);
                    var typeNamespaces = new[] { trigger, decided }.Concat(slice.ReadsFrom).Append(slice.DeciderModel)
                        .Where(x => x is not null)
                        .Select(x => _options.ResolveType(x!)?.Namespace ?? classNamespace)
                        .Append(classNamespace)
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(x => x, StringComparer.Ordinal)
                        .ToList();

                    Validations.Add(new ScaffoldValidation(slice.Name, className, classNamespace,
                        validateParameters.Select(x => (x[..x.LastIndexOf(' ')], x[(x.LastIndexOf(' ') + 1)..])).ToList(),
                        refusals.ToList(), typeNamespaces));
                }

                // No [Emits] (GH-4914): a typed return says it, and JasperFx.Events.SourceGenerator reads the
                // events every other shape constructs in its body into the emitted-events manifest (jasperfx#990)

                if (http)
                {
                    writer.WriteLine($"[WolverinePost(\"{RouteFor(identifier)}\")]");
                    // A CreationResponse is the response; anything else returned is a side effect. GH-6649 (GH-6647):
                    // Wolverine.HTTP already answers 204 when the first return is one of its own non-body types, so the
                    // attribute is written only where the first return would otherwise be the body -- an event
                    if (returns.Count > 0 && !returns[0].StartsWith("CreationResponse", StringComparison.Ordinal) &&
                        !IsNonBodyReturn(returns[0]))
                    {
                        writer.WriteLine("[EmptyResponse]");
                    }
                }

                writer.Write(signature($"public static {returnType} {(http ? "Post" : "Handle")}", parameters));
                if (refusalRecordsNothing)
                {
                    // GH-6684: only an automation issues the command, after reading its to-do list. A guard that holds now is a
                    // race with whatever changed since, not a caller to answer, so it records nothing rather than throwing
                    // the message into the error queue. The specification of each refusal expects no events
                    writer.WriteLine($"// Only an automation issues {triggerName}: when a guard holds, record nothing rather than throw, so a");
                    writer.WriteLine("// race between the automation's to-do list and this command does not end in the error queue");
                    var nothing = nothingReturned(returns);
                    writeRefusalGuards(writer, refusals, _ => nothing);
                    writer.BlankLine();
                }
                else if (!http && refusals.Count > 0)
                {
                    // A message handler refuses by throwing: ThenRefusedWith("...") binds to the exception's message
                    writeRefusalGuards(writer, refusals, reason => $"throw new InvalidOperationException({literal(reason)});");
                    writer.BlankLine();
                }

                // GH-6047: the guesses this skeleton was written from, in the file as well as in the report
                foreach (var todo in EventModelInferredHints.TodoLines(slice)) writer.WriteLine($"// {todo}");

                // GH-6621: one short TODO per decision point; the shape to write goes in the exception's message
                foreach (var todo in readTodos) writer.WriteLine(todo);
                foreach (var todo in shape.Where(x => x.StartsWith("//", StringComparison.Ordinal))) writer.WriteLine(todo);

                foreach (var line in throwing(null, TodoMessage(slice.Name, shape.Where(x => !x.StartsWith("//", StringComparison.Ordinal))), 8)) writer.WriteLine(line);
                writer.FinishBlock();

                if (refusals.Count > 0)
                {
                    Notices.Add(notice(ScaffoldNoticeCodes.RefusalGuards, ScaffoldNoticeKind.Wrote, slice.Name,
                        $"{refusals.Count} guard(s) written for the declared refusals {string.Join(", ", refusals.Select(x => $"\"{x}\""))} -- " +
                        (refusalRecordsNothing
                            ? $"each records nothing when it holds, rather than throwing: only an automation issues {slice.CommandType!.Name}, so a refusal is a " +
                              "race with its to-do list, not an error to dead-letter; the rule behind each is a TODO."
                            : $"each refuses with its message in place{(http ? ", yielded by Validate, which Wolverine.HTTP answers with a 400 ProblemDetails" : " by throwing")}; the rule behind each is a TODO."),
                        path));
                }
            }

            writer.FinishBlock();

            if (unidentifiedReads.Count > 0)
            {
                Notices.Add(notice(ScaffoldNoticeCodes.ReadWithoutIdentity, ScaffoldNoticeKind.Warning, slice.Name,
                    $"nothing the handler receives identifies the {string.Join(", ", unidentifiedReads)} it reads, so [Entity] could not load " +
                    "it and it is not a parameter (Wolverine would refuse the handler with InvalidEntityLoadUsageException). " +
                    (isAutomation(slice) ? "An automation's todo list is a query over the read model: the handler says where to query it." : "The handler says where to read it."),
                    path));
            }
        }

        /// <summary>
        ///     The source file the slice's handler is appended to: the one declaring the command it handles, when
        ///     that type exists and its file is found. Never the file declaring an event: GH-6379, an automation that
        ///     reacts to an event is a slice of its own, and the event's file may be in another chapter or module, so
        ///     its handler goes where any slice of its chapter goes, <c>Features/{Chapter}/{Slice}.cs</c>.
        /// </summary>
        private string? appendTargetFor(EventModelSliceDescriptor slice, TypeDescriptor trigger)
        {
            if (reactsToEvent(slice, trigger)) return null;

            if (_options.ResolveType(triggerTypeFor(slice, trigger)) is not { } type) return null;
            return _options.FindSourceFile(type);
        }

        // GH-6684: does the slice publish the document it reads, so pass it on rather than decide on it?
        private static bool publishes(EventModelSliceDescriptor slice, TypeDescriptor read)
            => slice.PublishedMessages.Any(x => EventModelSliceDescriptor.SameType(x, read));

        private static TypeDescriptor triggerTypeFor(EventModelSliceDescriptor slice, TypeDescriptor trigger)
            => slice.CommandType ?? trigger;

        // Is this trigger an event the automation reacts to, rather than the command it handles?
        private static bool reactsToEvent(EventModelSliceDescriptor slice, TypeDescriptor trigger)
            => slice.ConsumedEvents.Any(x => EventModelSliceDescriptor.SameType(x, trigger)) &&
               !(slice.CommandType is { } command && EventModelSliceDescriptor.SameType(command, trigger));

        // GH-6602: does the message carry the id [WriteModel] finds this aggregate's stream by -- the rule the aggregate
        // handler workflow reads it with at runtime for a real message, the member the scaffold gives a stub
        private bool carriesStreamId(TypeDescriptor message, TypeDescriptor aggregate)
            => _options.ResolveType(message) is { } type
                ? streamIdMemberOf(aggregate, type) is not null
                : stubHasMember(message.Name, "Id") || stubHasMember(message.Name, aggregate.Name + "Id");

        /// <summary>
        ///     GH-6649. The stream id a translation appends to without loading the aggregate, as the expression the handler
        ///     passes to <c>Storage.AppendEvents&lt;T&gt;</c>: the member of the message the aggregate handler workflow would
        ///     read the stream id from (the scaffold's own member on a stub), unwrapped from a strong-typed id. Null when the
        ///     message carries none, or the stream is keyed by something <c>AppendEvents</c> does not take, and the handler
        ///     keeps its <c>[WriteModel]</c>.
        /// </summary>
        private string? appendedStreamIdOf(EventModelSliceDescriptor slice, TypeDescriptor stream, TypeDescriptor trigger, SliceFile file)
        {
            var identity = identityOf(stream);
            // A Guid, a string, or a strong-typed id wrapping a Guid; anything else keeps the [WriteModel]
            if (identity.Strong ? !identity.Minted : identity.TypeName is not ("Guid" or "string")) return null;

            var member = _options.ResolveType(trigger) is { } type
                ? streamIdMemberOf(stream, type)
                : new[] { "Id", stream.Name + "Id" }.FirstOrDefault(x => stubHasMember(trigger.Name, x));
            if (member is null) return null;

            var argument = slice.CommandType is { } command && EventModelSliceDescriptor.SameType(command, trigger)
                ? "command"
                : argumentFor(file.Use(trigger));
            return identity.Raw($"{argument}.{member}");
        }

        /// <summary>
        ///     GH-6649. The shape of an <c>EventsToAppend</c> return: built with <c>events += new X(...)</c>, one line per event,
        ///     rather than a collection initializer of nested constructor calls.
        /// </summary>
        private static IEnumerable<string> eventsToAppend(IEnumerable<string> events)
        {
            yield return "var events = new EventsToAppend();";
            foreach (var e in events) yield return $"events += new {e}(...);";
            yield return "return events;";
        }

        /// <summary>
        ///     GH-6649. Can the command be accepted and record nothing? Only when the model says so, with an example
        ///     (a specification body) whose outcome is <c>NothingEmitted</c>. Otherwise the one event it emits is recorded
        ///     whenever it is accepted, so its handler returns it non-nullable.
        /// </summary>
        /// <summary>
        ///     GH-6684. The return statement of a handler that records nothing, by the types it returns: <c>return;</c>, <c>null</c>
        ///     for a nullable event or command, an empty collection for <c>EventsToAppend</c>, <c>OutgoingMessages</c> and a
        ///     sequence of commands, <c>Storage.Nothing&lt;T&gt;()</c> for a storage action.
        /// </summary>
        private static string nothingReturned(IReadOnlyList<string> returns)
        {
            if (returns.Count == 0) return "return;";

            static string nothingOf(string type) => type switch
            {
                _ when type.EndsWith('?') => "null",
                _ when type.StartsWith("IStorageAction<", StringComparison.Ordinal) => $"Storage.Nothing<{type["IStorageAction<".Length..^1]}>()",
                _ => "[]"
            };

            var values = returns.Select(nothingOf).ToList();
            return values.Count == 1 ? $"return {values[0]};" : $"return ({string.Join(", ", values)});";
        }

        private static bool mayRecordNothing(EventModelSliceDescriptor slice)
            => slice.Specifications.Any(x => x.Body?.Outcomes.Any(o => o.Kind == SpecificationOutcomeKind.NothingEmitted) == true);

        /// <summary>
        ///     GH-6649. Does an automation's event map to the one aggregate its command decides against? It does when the
        ///     event carries that aggregate's stream id and the automation reads nothing but documents keyed by a member of the
        ///     event (<c>Reads&lt;T, TEvent&gt;(x =&gt; x.Key)</c>). A read with no key is a to-do list to query -- every cart
        ///     holding a product -- so the automation fans out over it, one command per item.
        /// </summary>
        private bool issuesOneCommand(EventModelSliceDescriptor slice, TypeDescriptor trigger)
        {
            if (slice.AggregateTypes.Count != 1 || slice.StartsStream is not null) return false;
            if (slice.ReadsFrom.Any(x => slice.ReadKeyFor(x) is not { Length: > 0 })) return false;

            return carriesStreamId(trigger, slice.AggregateTypes[0]);
        }

        private string? namespaceOf(EventModelSliceDescriptor slice, TypeDescriptor trigger)
            => _options.ResolveType(triggerTypeFor(slice, trigger))?.Namespace;

        /// <summary>Apply methods for every aggregate and view the scaffolded slices need them on.</summary>
        public void ScaffoldStateTypes()
        {
            foreach (var state in _stateTypes.Values.OrderBy(x => x.Type.Name, StringComparer.Ordinal))
            {
                var path = scaffoldStateType(state);

                // GH-6124: said on every run, the one that writes the view's methods and any after it, until a
                // registered projection makes the slice derived and it is no longer scaffolded at all
                if (state.Snapshot && !state.MultiStream)
                {
                    var name = _options.ResolveType(state.Type)?.ShortNameInCode() ?? IdentifierFor(state.Type.Name);
                    Notices.Add(notice(ScaffoldNoticeCodes.RegisterViewProjection, ScaffoldNoticeKind.Edit, $"{state.Type.Name} (view)",
                        registrationAdviceFor(state.Type, name) + " Until a projection of it is registered, the model sees no code behind its slice.", path));
                }
            }
        }

        /// <summary>
        ///     GH-6621. How to register a single-stream view: with the lifecycle the model declares for it, else Inline when
        ///     a declared automation reads it -- the automation must see the view the same transaction wrote -- else Async.
        ///     A live view is folded whenever it is read, so it is registered as a live aggregation and nothing more.
        /// </summary>
        private string registrationAdviceFor(TypeDescriptor view, string name)
        {
            var (lifecycle, why) = lifecycleOf(view);
            return lifecycle switch
            {
                ScaffoldViewLifecycle.Live => $"register the view as a live aggregation{why}: opts.Projections.LiveStreamAggregation<{name}>().",
                ScaffoldViewLifecycle.Inline => $"register the view with the event store as an Inline single-stream projection{why}: opts.Projections.Snapshot<{name}>(SnapshotLifecycle.Inline).",
                _ => $"register the view with the event store as an Async single-stream projection{why}: opts.Projections.Snapshot<{name}>(SnapshotLifecycle.Async)."
            };
        }

        /// <summary>GH-6621. The lifecycle the scaffold advises for a view, and why, said after the advice.</summary>
        private (ScaffoldViewLifecycle Lifecycle, string Why) lifecycleOf(TypeDescriptor view)
        {
            if (DeclaredLifecycleOf(_model, view) is { } declared) return (declared, " (as the model declares)");

            var reader = _model.Slices.FirstOrDefault(x => isAutomation(x) && x.ReadsFrom.Any(r => EventModelSliceDescriptor.SameType(r, view)));
            if (reader is not null)
            {
                return (ScaffoldViewLifecycle.Inline, $" (the automation '{reader.Name}' reads it, so it must be current in the transaction that appends the events)");
            }

            // GH-6684: read by nothing but GET endpoints that stream it with StreamAggregate<T>, which fetches the stream's latest
            // state itself (Marten and Polecat read a stored Inline snapshot through FetchLatest when there is one; Fisher
            // aggregates live), so the view needs no snapshot of its own for them
            var readers = _model.Slices.Where(x => x.ReadsFrom.Any(r => EventModelSliceDescriptor.SameType(r, view))).ToList();
            if (readers.Count > 0 && readers.All(_streamingQueries.Contains))
            {
                var name = _options.ResolveType(view)?.ShortNameInCode() ?? IdentifierFor(view.Name);
                var endpoints = string.Join(" and ", readers.Select(x => $"GET {QueryRouteFor(x)}"));
                return (ScaffoldViewLifecycle.Live,
                    $" (it is read only through {endpoints}, whose StreamAggregate<{name}> fetches the stream's latest state itself, so it needs no snapshot)");
            }

            return (ScaffoldViewLifecycle.Async, "");
        }

        /// <summary>The Apply methods one aggregate or view needs; the file it is declared or written in, when known.</summary>
        private string? scaffoldStateType(StateType state)
        {
            var events = state.Events
                .GroupBy(x => x.Name, StringComparer.Ordinal).Select(x => x.First())
                .ToList();

            // The events that start the stream come first, as they happen first
            events = events.Where(isStarting).Concat(events.Where(e => !isStarting(e))).ToList();

            var kind = state.IsView ? "view" : "aggregate";
            var existing = _options.ResolveType(state.Type);

            // GH-6684: an aggregate nothing decides against only names its stream, so it folds nothing: no state, no Apply
            // methods duplicating the views that fold the same events, and nothing for anyone to keep in step with them
            var namesStreamOnly = !state.IsView && isOnlyAppendedTo(state.Type);
            if (namesStreamOnly && existing is not null)
            {
                Notices.Add(notice(ScaffoldNoticeCodes.AggregateNamesStreamOnly, ScaffoldNoticeKind.Exists, $"{existing.FullName} ({kind})",
                    $"no slice decides against the {existing.Name} stream -- each appends {string.Join(", ", events.Select(x => x.Name))} without " +
                    $"loading it -- so {existing.Name} only names the stream and was given no Apply methods. Add state and Apply methods " +
                    "when a slice decides against it.", _options.FindSourceFile(existing)));
                return _options.FindSourceFile(existing);
            }

            if (existing is not null)
            {
                var applied = EventModelRoles.AppliedEventsOf(existing);
                var missing = events
                    .Where(e => !applied.Any(a => EventModelSliceDescriptor.SameType(a, e)))
                    .ToList();

                if (missing.Count == 0) return _options.FindSourceFile(existing);

                // A record has nothing to fold its first event into, so it builds itself from that event
                // with a static Create: one for each event that starts its stream, or for the first event
                // it folds when none of them does
                var immutable = isRecord(existing);
                var starters = events.Where(isStarting).ToList();
                if (starters.Count == 0 && !hasCreate(existing)) starters.Add(events[0]);
                bool creates(TypeDescriptor e)
                    => immutable && starters.Any(x => EventModelSliceDescriptor.SameType(x, e));

                // GH-6649: the type's own declaration decides its shape; asked for the other one, the report says why not
                if (_options.Documents is { } documents && (documents == ScaffoldDocuments.Immutable) != immutable)
                {
                    Notices.Add(notice(ScaffoldNoticeCodes.DocumentKeepsItsShape, ScaffoldNoticeKind.Warning, $"{existing.FullName} ({kind})",
                        immutable
                            ? $"{existing.Name} is a record, so its Apply methods return the new {existing.Name} with a with expression, although the " +
                              $"scaffold was asked for {documents.ToString().ToLowerInvariant()} documents. Make it a class with settable properties to fold it in place."
                            : $"{existing.Name} is a class, so its Apply methods change it in place, although the scaffold was asked for " +
                              $"{documents.ToString().ToLowerInvariant()} documents. Make it a record, public record {existing.Name}(...), and scaffold " +
                              "again to fold it with with expressions.",
                        _options.FindSourceFile(existing)));
                }

                var signatures = string.Join("; ", missing.Select(e => creates(e)
                    ? $"public static {existing.Name} Create({e.Name} e)"
                    : immutable
                        ? $"public {existing.Name} Apply({e.Name} {applyParameterFor(e, state)})"
                        : $"public void Apply({e.Name} {applyParameterFor(e, state)})"));
                var path = _options.FindSourceFile(existing);

                // GH-4898: the methods go INTO the existing class -- the import writes aggregates and
                // views as bare stubs, and without these every spec against them fails to project. Only
                // the missing ones, each a TODO; nothing the class already has is touched.
                if (path is not null)
                {
                    var members = new SourceWriter();
                    var usings = new SortedSet<string>(StringComparer.Ordinal);
                    var self = existing.ShortNameInCode();

                    // GH-6621: every placeholder throws, so a spec over an unfilled view or aggregate fails loudly rather
                    // than reading back defaults. A record's members are init-only, so its Apply returns the new state --
                    // the immutable shape the stores fold a view or aggregate with -- rather than mutating
                    foreach (var e in missing)
                    {
                        var resolved = _options.ResolveType(e);
                        if (resolved?.Namespace is { } ns && ns != existing.Namespace) usings.Add(ns);
                        var name = resolved?.ShortNameInCode() ?? e.Name;

                        var parameter = applyParameterFor(e, state);
                        var (declaration, message) = creates(e)
                            ? ($"public static {self} Create({name} e)", $"TODO: {self}.Create({name}) -- return new {self}(...);")
                            : immutable
                                ? ($"public {self} Apply({name} {parameter})", $"TODO: {self}.Apply({name}) -- return this with {{ ... }};")
                                : ($"public void Apply({name} {parameter})", $"TODO: {self}.Apply({name})");
                        foreach (var line in throwing(declaration, message, 4)) members.WriteLine(line);
                    }

                    if (!_options.ImplicitUsings) usings.Add("System");

                    // GH-6714: a DCB decider gets [BoundaryAggregate] with its Apply methods. Not before: on a class with none
                    // it is error JFXEVT007, so a stub declared ahead of the scaffold goes in plain. GH-6748: only a decider
                    // declared in another assembly than the application's, which the source generator cannot infer
                    var marks = markBoundaryAggregate(state, existing);
                    if (marks) usings.Add(BoundaryAggregateNamespace);

                    Files.Add(new ScaffoldFile(path, members.Code())
                    {
                        InsertInto = existing.Name,
                        Usings = usings.ToArray(),
                        Attributes = marks ? [BoundaryAggregateAttribute] : []
                    });
                    Notices.Add(notice(ScaffoldNoticeCodes.ApplyMethodsAdded, ScaffoldNoticeKind.Wrote, $"{existing.FullName} ({kind})",
                        $"added {signatures} to the existing {kind}" +
                        (marks ? $" and marked it [{BoundaryAggregateAttribute}]: it is declared in another assembly than the handler, so the source " +
                                 "generator writes the evolver [DcbModel] fetches it with only when it is marked." : "."),
                        path));
                    return path;
                }

                // No source file to edit: say exactly what to add, so whoever picks this up need not guess
                Notices.Add(notice(ScaffoldNoticeCodes.ApplyMethodsByHand, ScaffoldNoticeKind.Edit, $"{existing.FullName} ({kind})",
                    $"the {kind} already exists, so it was not rewritten. Add these methods to it by hand: {signatures}" +
                    (markBoundaryAggregate(state, existing) ? $", and mark it [{BoundaryAggregateAttribute}] ({BoundaryAggregateNamespace})" : "") +
                    $". Its source file was not found; search for the declaration of {existing.Name}.",
                    path));
                return path;
            }

            var identifier = IdentifierFor(state.Type.Name);
            var filePath = pathFor(state.Home, identifier);
            if (_options.FileExists(filePath))
            {
                Notices.Add(notice(ScaffoldNoticeCodes.FileExists, ScaffoldNoticeKind.Exists, $"{state.Type.Name} ({kind})",
                    "the file already exists and was left exactly as it is.", filePath));
                return filePath;
            }

            // A name-only aggregate or view: ours to write in full
            var file = new SliceFile(this, state.Home.Namespace);
            var writer = file.Body;

            // GH-4883: an aggregate is identified as its stream is; a view keeps a Guid
            var idType = state.IsView ? "Guid" : file.Use(identityOf(state.Type));

            if (namesStreamOnly)
            {
                // GH-6684: the stream's name and its id, and nothing to fold
                writer.WriteLine($"// Only names the {identifier} stream: no slice decides against it, so it folds no events. Give it state");
                writer.WriteLine("// and Apply methods when one does");
                if ((_options.Documents ?? ScaffoldDocuments.Mutable) == ScaffoldDocuments.Immutable)
                {
                    writer.WriteLine($"public record {identifier}({idType} Id);");
                }
                else
                {
                    writer.Write($"BLOCK:public class {identifier}");
                    writer.WriteLine($"public {idType} Id {{ get; set; }}");
                    writer.FinishBlock();
                }

                add($"{state.Type.Name} ({kind})", filePath, file);
                Notices.Add(notice(ScaffoldNoticeCodes.AggregateNamesStreamOnly, ScaffoldNoticeKind.Wrote, $"{state.Type.Name} ({kind})",
                    $"no slice decides against the {identifier} stream -- each appends {string.Join(", ", events.Select(x => x.Name))} without " +
                    $"loading it -- so {identifier} only names the stream, with no Apply methods. Add state and Apply methods when a slice " +
                    "decides against it.", filePath));
                return filePath;
            }

            if ((_options.Documents ?? ScaffoldDocuments.Mutable) == ScaffoldDocuments.Immutable)
            {
                // GH-6649: an immutable document, a record the store folds as JasperFx does an immutable aggregate -- built by
                // a static Create from the event that starts it (or the first it folds), every other event an Apply returning
                // the new state. Every placeholder throws, so a spec over an unfilled view or aggregate fails loudly. Only the
                // FIRST event a stream start appends gets a Create: the others (AddItem's ItemAdded after CartCreated) happen
                // again later in the stream, and a Create would leave them nothing to be applied with
                var starters = events.Where(e => _model.Slices.Any(s => s.StartsStream is not null && s.EmittedEvents.Count > 0 &&
                                                                       EventModelSliceDescriptor.SameType(s.EmittedEvents[0], e)))
                    .ToList();
                if (starters.Count == 0 && events.Count > 0) starters.Add(events[0]);

                writer.Write($"BLOCK:public record {identifier}({idType} Id)");
                foreach (var e in events)
                {
                    var name = file.Use(e);
                    var (declaration, message) = starters.Any(x => EventModelSliceDescriptor.SameType(x, e))
                        ? ($"public static {identifier} Create({name} e)", $"TODO: {identifier}.Create({name}) -- return new {identifier}(...);")
                        : ($"public {identifier} Apply({name} {applyParameterFor(e, state)})",
                            $"TODO: {identifier}.Apply({name}) -- return this with {{ ... }};");
                    foreach (var line in throwing(declaration, message, 4)) writer.WriteLine(line);
                }

                writer.FinishBlock();
                add($"{state.Type.Name} ({kind})", filePath, file);
                return filePath;
            }

            writer.Write($"BLOCK:public class {identifier}");
            writer.WriteLine($"public {idType} Id {{ get; set; }}");
            writer.BlankLine();

            // GH-6621: every placeholder throws, so a spec over an unfilled view or aggregate fails loudly
            foreach (var e in events)
            {
                var name = file.Use(e);
                foreach (var line in throwing($"public void Apply({name} {applyParameterFor(e, state)})", $"TODO: {identifier}.Apply({name})", 4))
                {
                    writer.WriteLine(line);
                }
            }

            writer.FinishBlock();
            add($"{state.Type.Name} ({kind})", filePath, file);
            return filePath;
        }

        private const string BoundaryAggregateAttribute = "BoundaryAggregate";
        private const string BoundaryAggregateNamespace = "JasperFx.Events.Aggregation";

        // GH-6714: a DCB decider the scaffold gives Apply methods, which is not marked [BoundaryAggregate] yet. GH-6748: and
        // which the source generator cannot infer as a boundary model, because it is declared in another assembly. A
        // decider the scaffold writes whole goes in the application's project beside its handler, so it is never marked
        private bool markBoundaryAggregate(StateType state, Type existing)
            => state.Boundary && !state.IsView && needsBoundaryAggregateMark(existing);

        /// <summary>
        ///     GH-6684. Does no slice of the model -- declared or with code behind it -- decide against the aggregate? So when
        ///     every slice on its stream is a translation that declares no refusal: one records what another system reports,
        ///     appending without a load (<c>AppendEvents&lt;T&gt;</c>), or loading only to see whether the stream exists
        ///     (<c>StartsOrAppendsTo&lt;T&gt;()</c>). Any other slice on the stream -- a command or automation against it, one
        ///     that starts it, a DCB decider model -- keeps the aggregate's state and Apply methods, as before.
        /// </summary>
        private bool isOnlyAppendedTo(TypeDescriptor aggregate)
        {
            var onStream = _model.Slices.Where(slice =>
                    (slice.DeciderModel is { } decider && EventModelSliceDescriptor.SameType(decider, aggregate)) ||
                    slice.AggregateTypes.Any(x => EventModelSliceDescriptor.SameType(x, aggregate)) ||
                    (slice.StartsStream is { } started && EventModelSliceDescriptor.SameType(started, aggregate)))
                .ToList();

            return onStream.Count > 0 && onStream.All(slice =>
            {
                var pattern = slice.Pattern ?? (slice.ConsumedEvents.Count > 0 ? SlicePattern.Automation
                    : slice.CommandType is not null ? SlicePattern.Command : (SlicePattern?)null);
                return pattern == SlicePattern.Translation && slice.RejectionReasons.Count == 0 && slice.DeciderModel is null &&
                       slice.AggregateDeclaration != AggregateDeclaration.DeciderModel;
            });
        }

        /// <summary>
        ///     GH-6649. The name of an <c>Apply</c> method's event parameter: <c>_</c> when the event carries nothing to fold --
        ///     no members, or only the id of the stream it was appended to, which the store already keys the aggregate or
        ///     single-stream view by -- else <c>e</c>. A multi-stream view may group or fold by any id an event carries, and
        ///     an event declared by name only has no members yet, so both keep <c>e</c>.
        /// </summary>
        // GetProperties/GetFields on the type ResolveType hands back is IL2075 (an unannotated return value), not IL2070/IL2072
        [UnconditionalSuppressMessage("Trimming", "IL2075",
            Justification = "CLI scaffold path, run against a built-but-not-started host; never dispatch.")]
        private string applyParameterFor(TypeDescriptor e, StateType state)
        {
            if (state.MultiStream || _options.ResolveType(e) is not { } type) return "e";

            var members = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(x => (x.Name, Type: x.PropertyType))
                .Concat(type.GetFields(BindingFlags.Public | BindingFlags.Instance).Select(x => (x.Name, Type: x.FieldType)))
                .ToList();

            return members.Count switch
            {
                0 => "_",
                1 when isIdMember(members[0].Name, members[0].Type) => "_",
                _ => "e"
            };
        }

        private static bool isIdMember(string name, Type type)
        {
            if (name != "Id" && !name.EndsWith("Id", StringComparison.Ordinal)) return false;

            type = Nullable.GetUnderlyingType(type) ?? type;
            return type == typeof(Guid) || type == typeof(string) || type == typeof(int) || type == typeof(long) || isStrongTypedId(type);
        }

        // GH-4865: the members of a command that are strong-typed ids -- a type whose public Value is a Guid, a
        // string or an integer, the shape a DCB tag takes -- in declaration order
        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path, run against a built-but-not-started host; never dispatch.")]
        private static IReadOnlyList<(string Member, Type Type)> strongTypedIdMembers(Type command)
            => command.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(x => isStrongTypedId(x.PropertyType))
                .Select(x => (x.Name, x.PropertyType))
                .ToList();

        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path, run against a built-but-not-started host; never dispatch.")]
        private static bool isStrongTypedId(Type type)
        {
            if (type.IsPrimitive || type.IsEnum || type.IsGenericType || type == typeof(string) || type == typeof(Guid)) return false;
            var value = type.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
            return value?.PropertyType is { } inner
                   && (inner == typeof(Guid) || inner == typeof(string) || inner == typeof(int) || inner == typeof(long));
        }

        // The compiler gives every record a clone method; nothing else has one
        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path, run against a built-but-not-started host; never dispatch.")]
        private static bool isRecord(Type type) => type.GetMethod("<Clone>$") is not null;

        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "CLI scaffold path, run against a built-but-not-started host; never dispatch.")]
        private static bool hasCreate(Type type)
            => type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Any(x => x.Name == "Create");

        private void add(string subject, string path, SliceFile file, string? note = null)
        {
            Files.Add(new ScaffoldFile(path, file.Render()));
            Notices.Add(notice(ScaffoldNoticeCodes.FileWritten, ScaffoldNoticeKind.Wrote, subject, "scaffolded." + note, path));
        }

        // GH-4891: a folder, and a namespace, per chapter of the model -- Bobcat's ModelLayout, which has
        // no folder for a domain, so the file the scaffold adds and the ones Bobcat wrote agree
        private static bool samePath(string first, string second)
            => string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);

        private static string[] groupsOf(EventModelSliceDescriptor slice)
            => string.IsNullOrWhiteSpace(slice.Chapter) ? [] : [IdentifierFor(slice.Chapter)];

        private string namespaceFor(EventModelSliceDescriptor slice) => homeOf(slice).Namespace;

        private string namespaceFor(string[] groups)
            => string.Join(".", new[] { _options.RootNamespace }.Concat(groups));

        private string pathFor(EventModelSliceDescriptor slice, string identifier)
            => pathFor(homeOf(slice), identifier);

        private static string pathFor(Home home, string identifier)
            => home.Folder.Length == 0 ? $"{identifier}.cs" : Path.Combine(home.Folder, $"{identifier}.cs");

        private static string pathFor(string[] groups, string identifier)
            => Path.Combine(groups.Prepend(FeaturesFolder).Append($"{identifier}.cs").ToArray());

        // GH-6621 (GH-6611): where each slice's new files go, decided once per slice
        private readonly Dictionary<string, Home> _homes = new(StringComparer.Ordinal);

        /// <summary>
        ///     GH-6611. One layout: a new file goes in the folder, and the namespace, where the slice's chapter already keeps
        ///     its types -- the slice's own command, aggregate, view or decider first, then any of those a slice of the same
        ///     chapter declares -- found through the source file that declares it. <c>Features/{Chapter}/</c> in
        ///     <c>{RootNamespace}.{Chapter}</c> (GH-4891) is the fallback when no such type resolves to a file. Events and
        ///     messages never decide it -- an automation's trigger, or a file of events named for the slice that emits them,
        ///     may be another chapter's, or the very path the slice's own file would take -- nor do the views a slice reads.
        /// </summary>
        private Home homeOf(EventModelSliceDescriptor slice)
        {
            if (_homes.TryGetValue(slice.Name, out var known)) return known;

            var groups = groupsOf(slice);
            var home = homeAmong(ownTypesOf(slice))
                       ?? (string.IsNullOrWhiteSpace(slice.Chapter)
                           ? null
                           : homeAmong(_model.Slices.Where(x => !ReferenceEquals(x, slice) && string.Equals(x.Chapter, slice.Chapter, StringComparison.Ordinal))
                               .SelectMany(ownTypesOf)))
                       ?? new Home(Path.Combine(groups.Prepend(FeaturesFolder).ToArray()), namespaceFor(groups));

            _homes[slice.Name] = home;
            return home;
        }

        private static IEnumerable<TypeDescriptor> ownTypesOf(EventModelSliceDescriptor slice)
        {
            if (slice.CommandType is { } command) yield return command;
            if (slice.StartsStream is { } started) yield return started;
            foreach (var type in slice.AggregateTypes.Concat(slice.ReadModelTypes)) yield return type;
            if (slice.DeciderModel is { } decider) yield return decider;
        }

        private Home? homeAmong(IEnumerable<TypeDescriptor> types)
        {
            foreach (var type in types)
            {
                if (_options.ResolveType(type) is not { } resolved) continue;

                var folder = _options.FolderFor is { } folderFor
                    ? folderFor(resolved)
                    : _options.FindSourceFile(resolved) is { } file ? Path.GetDirectoryName(file) ?? "" : null;
                if (folder is null) continue;

                return new Home(folder, resolved.Namespace ?? _options.RootNamespace);
            }

            return null;
        }

        /// <summary>GH-6611. The folder, relative to the output directory, and the namespace a slice's new files are written in.</summary>
        private sealed record Home(string Folder, string Namespace);

        // A method's opening line as a BLOCK: directive. A signature too long to read on one line puts
        // each parameter on its own line instead
        private static string signature(string method, IReadOnlyList<string> parameters)
        {
            var oneLine = $"{method}({string.Join(", ", parameters)})";
            if (parameters.Count < 2 || oneLine.Length <= MaxSignatureLength) return "BLOCK:" + oneLine;

            // A parameter still too long for its own line puts its attribute on the line above -- and then
            // every attributed parameter does, so the signature reads one way
            var splitAttributes = parameters.Any(x => attributeLength(x) > 0 && 4 + x.Length + 1 > MaxSignatureLength);

            var lines = new List<string> { method + "(" };
            for (var i = 0; i < parameters.Count; i++)
            {
                var last = i == parameters.Count - 1;
                var parameter = parameters[i];
                var attribute = splitAttributes ? attributeLength(parameter) : 0;
                if (attribute > 0)
                {
                    lines.Add("    " + parameter[..attribute]);
                    parameter = parameter[attribute..].TrimStart();
                }

                lines.Add((last ? "BLOCK:" : "") + "    " + parameter + (last ? ")" : ","));
            }

            return string.Join("\n", lines);
        }

        // The length of a parameter's leading [Attribute(...)], or 0 when it has none
        private static int attributeLength(string parameter)
        {
            if (!parameter.StartsWith('[')) return 0;

            var depth = 0;
            for (var i = 0; i < parameter.Length; i++)
            {
                if (parameter[i] == '[') depth++;
                else if (parameter[i] == ']' && --depth == 0) return i + 1;
            }

            return 0;
        }

        // A 120-column margin, less the four columns of the method's indentation in its class
        private const int MaxSignatureLength = 116;

        private static string argumentFor(string typeName)
        {
            var name = typeName.Split('<')[0].Split('.').Last();
            var argument = char.ToLowerInvariant(name[0]) + name[1..];
            return SyntaxFacts.IsKeyword(argument) ? "@" + argument : argument;
        }

        /// <summary>
        ///     GH-6006. One guard per declared refusal: a local whose name is the reason in camelCase, false until
        ///     the rule replaces it (a variable rather than a constant, so the compiler does not report the refusal
        ///     as unreachable), and the refusal <paramref name="refuse" /> renders when it is true.
        /// </summary>
        private static void writeRefusalGuards(SourceWriter writer, IReadOnlyList<string> reasons, Func<string, string> refuse)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var reason in reasons)
            {
                var guard = guardIdentifierFor(reason, used);
                writer.WriteLine($"var {guard} = false;   // TODO: when is {literal(reason)} true?");
                writer.WriteLine($"if ({guard}) {refuse(reason)}");
            }
        }

        /// <summary>A C# identifier for a refusal reason: <c>"Course is full"</c> becomes <c>courseIsFull</c>, unique within one method.</summary>
        private static string guardIdentifierFor(string reason, HashSet<string> used)
        {
            var words = Regex.Split(reason, @"[^\p{L}\p{Nd}]+").Where(x => x.Length > 0).ToArray();
            var identifier = string.Concat(words.Select((word, index) => index == 0
                ? char.ToLowerInvariant(word[0]) + word[1..]
                : char.ToUpperInvariant(word[0]) + word[1..]));

            if (identifier.Length == 0 || char.IsDigit(identifier[0])) identifier = "refusal" + identifier;
            if (SyntaxFacts.IsKeyword(identifier)) identifier = "@" + identifier;

            var candidate = identifier;
            for (var i = 2; !used.Add(candidate); i++) candidate = identifier + i;
            return candidate;
        }

        /// <summary>
        ///     GH-6621. What a placeholder's <c>NotImplementedException</c> says: the TODO, and the shape to write in its
        ///     place -- <c>TODO: AddItem -- return new EventsToAppend { new ItemAdded(...) };</c>.
        /// </summary>
        internal static string TodoMessage(string subject, IEnumerable<string> shape)
        {
            var code = string.Join(" ", shape.Select(x => x.Trim()).Where(x => x.Length > 0));
            return code.Length == 0 ? $"TODO: {subject}" : $"TODO: {subject} -- {code}";
        }

        /// <summary>
        ///     GH-6621. A placeholder that throws, as lines no wider than the 120-column margin at <paramref name="indent" />:
        ///     on one line when it fits, else <paramref name="declaration" /> (an expression-bodied member's signature) on a
        ///     line of its own and the message split into concatenated pieces.
        /// </summary>
        private static List<string> throwing(string? declaration, string message, int indent)
        {
            const string call = "throw new NotImplementedException(";
            var single = (declaration is null ? "" : declaration + " => ") + call + literal(message) + ");";
            if (indent + single.Length <= MaxLineLength) return [single];

            var lines = new List<string>();
            string inner;
            if (declaration is not null)
            {
                var arrow = "    => " + call + literal(message) + ");";
                if (indent + arrow.Length <= MaxLineLength) return [declaration, arrow];

                lines.Add(declaration);
                lines.Add("    => " + call);
                inner = "        ";
            }
            else
            {
                lines.Add(call);
                inner = "    ";
            }

            // Each piece a literal of its own, " +" after all but the last, ");" after that
            var width = MaxLineLength - indent - inner.Length - 2;
            var pieces = new List<string>();
            var current = "";
            foreach (var word in message.Split(' '))
            {
                var candidate = current.Length == 0 ? word : current + " " + word;
                if (current.Length > 0 && literal(candidate + " ").Length > width)
                {
                    pieces.Add(current + " ");
                    current = word;
                }
                else
                {
                    current = candidate;
                }
            }

            pieces.Add(current);
            for (var i = 0; i < pieces.Count; i++)
            {
                lines.Add(inner + literal(pieces[i]) + (i < pieces.Count - 1 ? " +" : ");"));
            }

            return lines;
        }

        // The 120-column margin every scaffolded line keeps to
        private const int MaxLineLength = 120;

        private static bool isAutomation(EventModelSliceDescriptor slice)
            => (slice.Pattern ?? (slice.ConsumedEvents.Count > 0 ? SlicePattern.Automation : null)) == SlicePattern.Automation;

        /// <summary>A reason as a C# string literal.</summary>
        private static string literal(string text)
            => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        /// <summary>One file: its usings, the stub records for name-only types it is first to need, and its body.</summary>
        // GH-6621: what the SDK's ImplicitUsings brings in for a Microsoft.NET.Sdk project (and so a Web one)
        private static readonly string[] ImplicitNamespaces =
        [
            "System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading",
            "System.Threading.Tasks"
        ];

        private sealed class SliceFile
        {
            private readonly ScaffoldContext _context;
            private readonly string? _namespace;
            private readonly string? _scope;
            private readonly List<string> _stubs = new();

            // A null namespace: the code is appended into an existing file, which already has one -- appendedInto, when
            // the scaffold knows it
            public SliceFile(ScaffoldContext context, string? @namespace, string? appendedInto = null)
            {
                _context = context;
                _namespace = @namespace;
                _scope = @namespace ?? appendedInto;
            }

            // GH-6666: a type whose name is also a namespace the code sits in, or beside -- a chapter named after its
            // aggregate -- is written global::-qualified, and so needs no using
            private string? qualified(string name, string? ns)
                => _scope is not null && ns is not null && _context.NamesANamespace(name, _scope) ? GlobalName(name, ns) : null;

            /// <summary>The namespace the file declares; null for code appended to an existing file.</summary>
            public string? Namespace => _namespace;

            /// <summary>GH-7024. Whether the file declares a type that exists by name only.</summary>
            public bool HasStubs => _stubs.Count > 0;

            // GH-6621: only what the code names. System -- NotImplementedException, Guid -- unless the project's
            // ImplicitUsings brings it in already
            public SortedSet<string> Namespaces { get; } = new(StringComparer.Ordinal);

            /// <summary>GH-6621. The usings the code needs, less the ones the project's ImplicitUsings brings in.</summary>
            public string[] UsingsToAppend()
            {
                var usings = new SortedSet<string>(Namespaces, StringComparer.Ordinal);
                if (_context._options.ImplicitUsings) usings.ExceptWith(ImplicitNamespaces);
                else usings.Add("System");

                return usings.ToArray();
            }

            public SourceWriter Body { get; } = new();

            /// <summary>The name to write for <paramref name="type" />, stubbing it when no such type exists yet.</summary>
            [UnconditionalSuppressMessage("Trimming", "IL2072",
                Justification = "CLI scaffold path, run against a built-but-not-started host; never dispatch.")]
            public string Use(TypeDescriptor type)
            {
                if (_context._options.ResolveType(type) is { } real)
                {
                    if (!real.IsNested && !real.IsGenericType && qualified(real.Name, real.Namespace) is { } global) return global;

                    if (real.Namespace is { } ns && ns != _namespace) Namespaces.Add(ns);
                    return real.ShortNameInCode();
                }

                if (!_context._stateTypeNames.Contains(type.Name) && _context._stubbed.Add(type.Name))
                {
                    _stubs.Add(type.Name);
                    if (_scope is not null) _context._stubNamespaces[type.Name] = _scope;

                    // GH-4883: a stub carries the id of the aggregate it belongs to
                    if (_context._stubMembers.TryGetValue(type.Name, out var members))
                    {
                        foreach (var member in members) Use(member.Identity);
                    }
                }

                return qualified(type.Name, _context.NamespaceOfNameOnly(type.Name)) ?? type.Name;
            }

            /// <summary>The name to write for an aggregate's identity, with a using for it when it needs one (GH-4883).</summary>
            public string Use(Identity identity)
            {
                if (identity.TypeName.All(c => char.IsLetterOrDigit(c) || c == '_') && qualified(identity.TypeName, identity.Namespace) is { } global) return global;

                if (identity.Namespace is { } ns && ns != _namespace) Namespaces.Add(ns);
                return identity.TypeName;
            }

            public string Render()
            {
                var writer = new SourceWriter();
                var usings = UsingsToAppend().Where(x => x != _namespace).ToArray();
                foreach (var ns in usings) writer.UsingNamespace(ns);
                if (usings.Length > 0) writer.BlankLine();
                writer.WriteLine($"namespace {_namespace};");
                writer.BlankLine();

                writeBody(writer);
                return writer.Code();
            }

            /// <summary>The stubs and the body alone, with no usings or namespace: code to append to a file.</summary>
            public string RenderBody()
            {
                var writer = new SourceWriter();
                writeBody(writer);
                return writer.Code();
            }

            private void writeBody(SourceWriter writer)
            {
                foreach (var stub in _stubs)
                {
                    writer.WriteLine("// TODO: declared by name only -- give it its fields");
                    writer.WriteLine(_context._stubMembers.TryGetValue(stub, out var members) && members.Count > 0
                        ? $"public record {stub}({string.Join(", ", members.Select(x => $"{x.Identity.TypeName} {x.Member}"))});"
                        : $"public record {stub};");
                    writer.BlankLine();
                }

                foreach (var line in Body.Code().TrimEnd().Split('\n'))
                {
                    var text = line.TrimEnd('\r');
                    if (text.Length == 0) writer.BlankLine();
                    else writer.WriteLine(text);
                }
            }
        }

        // GH-6602: what one handler class of a slice is -- all of it, or one half of an automation that hands its
        // decision to a command of its own
        private enum HandlerPart
        {
            Whole,

            // The automation's handler for the events it reacts to: it issues the command, and decides nothing
            IssuesCommand,

            // The command's handler: it decides, as a command slice's handler would
            DecidesCommand
        }

        private sealed record StateType(TypeDescriptor Type, Home Home, bool IsView)
        {
            public List<TypeDescriptor> Events { get; } = new();

            /// <summary>GH-6124. A view some declared-only slice folds as a single-stream projection.</summary>
            public bool Snapshot { get; set; }

            /// <summary>A view some declared-only slice folds as a multi-stream projection, which has its own registration notice.</summary>
            public bool MultiStream { get; set; }

            /// <summary>
            ///     GH-6714. A DCB slice's decider model, whose evolver the source generator writes from its <c>[DcbModel]</c>
            ///     use (GH-6748). Marked <c>[BoundaryAggregate]</c> where the scaffold writes its <c>Apply</c> methods only
            ///     when it is declared in another assembly than the application's.
            /// </summary>
            public bool Boundary { get; set; }
        }
    }

    // Just the C# keywords a lower-cased type name can collide with
    private static class SyntaxFacts
    {
        private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
        {
            "event", "object", "string", "class", "record", "operator", "params", "base", "this", "checked",
            "fixed", "lock", "out", "ref", "default", "delegate", "namespace", "new", "return", "struct"
        };

        public static bool IsKeyword(string text) => Keywords.Contains(text);
    }
}
