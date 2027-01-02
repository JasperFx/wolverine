using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence;
using Wolverine.Runtime;

namespace Wolverine.Core.FSharpContracts;

/// <summary>
///     The "milestone 0" contract for the F# code-generation foundation (issue GH-2969). A generated
///     adapter implements this interface; the foundation fixture exercises the smallest possible real
///     Wolverine frame (<see cref="Wolverine.Runtime.Handlers.MessageContextFrame" />) emitting F#.
/// </summary>
/// <remarks>
///     <see cref="Run" /> takes the <see cref="IWolverineRuntime" /> as a method argument purely so the
///     hand-built <c>GeneratedAssembly</c> can resolve it as an in-scope variable for
///     <c>MessageContextFrame</c> without standing up the full handler-discovery pipeline. Phase A swaps
///     this hand-built assembly for a real <c>HandlerGraph</c> rendering and richer F# handlers.
/// </remarks>
public interface IFoundationProbe
{
    void Run(IWolverineRuntime runtime);
}

// -----------------------------------------------------------------------------
// Phase A handler surface (issue GH-2969): the smallest in-process handler that
// exercises message extraction, simple validation (abort), and a cascading
// message. The driver discovers NameHandler, renders its real Wolverine handler
// chain to F#, and the fixture compiles the generated adapter against these
// public types. (Authoring handlers in F# is the separate concern of #2968;
// this audit only proves the codegen frames emit F#.)
// -----------------------------------------------------------------------------

/// <summary>The command handled by <see cref="NameHandler" />. The <c>[Audit]</c> member also
/// exercises <c>AuditToActivityFrame</c>.</summary>
public record CreateName([property: Audit] string Name);

/// <summary>The event cascaded back out by <see cref="NameHandler" />.</summary>
public record NameCreated(string Name);

/// <summary>
///     A minimal async in-process handler with simple validation + a cascading return. Produces, in
///     chain order: message extraction, OTel tags, a <c>Validate</c> continuation (abort-if-invalid),
///     the handler call, and a cascaded <see cref="NameCreated" />. Exercises the abort guard inside a
///     <c>task { }</c> body.
/// </summary>
public class NameHandler
{
    public IEnumerable<string> Validate(CreateName command)
    {
        return string.IsNullOrWhiteSpace(command.Name)
            ? new[] { "Name is required" }
            : Array.Empty<string>();
    }

    public NameCreated Handle(CreateName command)
    {
        return new NameCreated(command.Name);
    }
}

/// <summary>The command handled by <see cref="CheckThingHandler" />.</summary>
public record CheckThing(string Value);

/// <summary>
///     A synchronous handler whose <c>Before</c> returns a <see cref="RequirementResult" />, exercising
///     <c>RequirementResultHandlerFrame</c> and the non-<c>task { }</c> abort path (the method returns
///     <c>Task</c> and the abort branch yields <c>Task.CompletedTask</c>).
/// </summary>
public class CheckThingHandler
{
    public RequirementResult Before(CheckThing command)
    {
        return string.IsNullOrEmpty(command.Value)
            ? new RequirementResult(HandlerContinuation.Stop, new[] { "Value is required" })
            : RequirementResult.AllGood();
    }

    public void Handle(CheckThing command)
    {
    }
}

/// <summary>The command handled by <see cref="GateHandler" />.</summary>
public record Gate(bool Ok);

/// <summary>
///     A synchronous handler whose <c>Before</c> returns a <see cref="HandlerContinuation" />,
///     exercising <c>HandlerContinuationFrame</c>.
/// </summary>
public class GateHandler
{
    public HandlerContinuation Before(Gate command)
    {
        return command.Ok ? HandlerContinuation.Continue : HandlerContinuation.Stop;
    }

    public void Handle(Gate command)
    {
    }
}

// -----------------------------------------------------------------------------
// Phase B (issue GH-2969): a minimal in-memory stateful saga. Start creates the
// saga state; Handle continues it. Exercises the Wolverine.Persistence.Sagas
// frame set (saga-id resolution, create-new, load/assert-exists, store-or-delete)
// against the default in-memory saga store — no external persistence.
// -----------------------------------------------------------------------------

// -----------------------------------------------------------------------------
// TryFinallyWrapperFrame exercise (issue GH-2969): registering TickMiddleware
// with both Before and Finally methods against TickHandler triggers the
// TryFinallyWrapperFrame code path in MiddlewarePolicy.wrapBeforeFrame.
// -----------------------------------------------------------------------------

/// <summary>Command handled by <see cref="TickHandler" />.</summary>
public record Tick(int Id);

/// <summary>
///     Middleware with a <c>Finally</c> method; when registered against <see cref="TickHandler" />
///     it causes <see cref="Wolverine.Middleware.TryFinallyWrapperFrame" /> to wrap the Before call.
/// </summary>
public class TickMiddleware
{
    public void Before() { }
    public void Finally() { }
}

/// <summary>Minimal handler to produce a chain that receives <see cref="TickMiddleware" />.</summary>
public class TickHandler
{
    public void Handle(Tick command) { }
}

/// <summary>Starts a <see cref="CountingSaga" />.</summary>
public record StartCount(string Id);

/// <summary>Continues a <see cref="CountingSaga" />.</summary>
public record IncrementCount(string Id);

/// <summary>A minimal stateful saga over the in-memory store.</summary>
public class CountingSaga : Saga
{
    public string? Id { get; set; }
    public int Count { get; set; }

    public static CountingSaga Start(StartCount command)
    {
        return new CountingSaga { Id = command.Id };
    }

    public void Handle(IncrementCount command)
    {
        Count++;
        if (Count >= 3)
        {
            MarkCompleted();
        }
    }
}

// -----------------------------------------------------------------------------
// GH-5556: a saga with a Compensate method gets a Fault<T> chain whose
// CompensateSagaFrame must render as F#.
// -----------------------------------------------------------------------------

/// <summary>Starts a <see cref="StockSaga" />.</summary>
public record StartStock(string Id);

/// <summary>Handled by <see cref="StockSaga" />, and compensated when it fails.</summary>
public record ReserveStock(string Id);

/// <summary>Cascaded by <see cref="StockSaga" />'s Compensate method.</summary>
public record StockReleased(string Id);

/// <summary>A minimal saga with a Compensate method over the in-memory store.</summary>
public class StockSaga : Saga
{
    public string? Id { get; set; }

    public static StockSaga Start(StartStock command)
    {
        return new StockSaga { Id = command.Id };
    }

    public void Handle(ReserveStock command)
    {
    }

    public StockReleased Compensate(ReserveStock failed, ExceptionInfo ex)
    {
        MarkCompleted();
        return new StockReleased(Id!);
    }
}

// -----------------------------------------------------------------------------
// GH-5665: a saga that records its message history gets a RecordSagaHistoryFrame
// in its start, continue and retained-NotFound branches, which must render as F#.
// -----------------------------------------------------------------------------

/// <summary>Starts a <see cref="HistoryRecordingSaga" />.</summary>
public record StartHistoryRecording(string Id);

/// <summary>Handled by <see cref="HistoryRecordingSaga" />, and by its NotFound once it completed.</summary>
public record ContinueHistoryRecording(string Id);

/// <summary>A minimal retained saga that records its message history over the in-memory store.</summary>
[RecordSagaHistory]
[RetainWhenCompleted(Days = 1)]
public class HistoryRecordingSaga : Saga
{
    public string? Id { get; set; }

    public static HistoryRecordingSaga Start(StartHistoryRecording command)
    {
        return new HistoryRecordingSaga { Id = command.Id };
    }

    public void Handle(ContinueHistoryRecording command)
    {
        MarkCompleted();
    }

    public static void NotFound(ContinueHistoryRecording command)
    {
    }
}

// -----------------------------------------------------------------------------
// A saga whose StartOrHandle both starts and continues it. The message loads the
// saga like any other, and when there is none, CreateMissingSagaFrame creates the
// saga state in the saga-missing branch before the same method runs on it.
// -----------------------------------------------------------------------------

/// <summary>Starts a <see cref="TallySaga" />, or adds to the one already running.</summary>
public record AddToTally(string Id, int Amount);

/// <summary>Cascaded by <see cref="TallySaga" /> each time it is added to.</summary>
public record TallyChanged(string Id, int Total);

/// <summary>A saga started or continued by the same message, over the in-memory store.</summary>
public class TallySaga : Saga
{
    public string? Id { get; set; }
    public int Total { get; set; }

    public TallyChanged StartOrHandle(AddToTally command)
    {
        Id ??= command.Id;
        Total += command.Amount;
        if (Total >= 100)
        {
            MarkCompleted();
        }

        return new TallyChanged(Id, Total);
    }
}

// -----------------------------------------------------------------------------
// GH-6323: a generic saga's FullName holds a backtick, which SourceWriter rewrites
// to a double quote. SetSagaIdFromSagaFrame (start) and SetSagaIdFrame (continue)
// tag the saga type, so its F# has to embed the name as an escaped string literal.
// -----------------------------------------------------------------------------

/// <summary>Starts a <see cref="GenericCountingSaga{T}" />.</summary>
public record StartGenericCount(string Id);

/// <summary>Continues a <see cref="GenericCountingSaga{T}" />.</summary>
public record IncrementGenericCount(string Id);

/// <summary>A closed generic saga over the in-memory store.</summary>
public class GenericCountingSaga<T> : Saga
{
    public string? Id { get; set; }
    public int Count { get; set; }

    public static GenericCountingSaga<T> Start(StartGenericCount command)
    {
        return new GenericCountingSaga<T> { Id = command.Id };
    }

    public void Handle(IncrementGenericCount command)
    {
        Count++;
        if (Count >= 3)
        {
            MarkCompleted();
        }
    }
}

// -----------------------------------------------------------------------------
// GH-6753: documented middleware with no F# rendering before 7.4. [AlwaysPublishResponse],
// [WolverineLogging(MessageStartingLevel = ...)] with an audited member, and a Result type
// registered with UseResultType<T>() returned from a Before method and from the handler.
// -----------------------------------------------------------------------------

/// <summary>Answered with a response that is also published.</summary>
public record AskForAnswer(string Question);

/// <summary>The response to <see cref="AskForAnswer" />.</summary>
public record Answer(string Text);

public class AskForAnswerHandler
{
    [AlwaysPublishResponse]
    public Answer Handle(AskForAnswer command) => new(command.Question);
}

/// <summary>Logged as it starts, with its audited member.</summary>
public record VerboseCommand([property: Audit] string Name);

public class VerboseCommandHandler
{
    [WolverineLogging(MessageStartingLevel = Microsoft.Extensions.Logging.LogLevel.Information)]
    public void Handle(VerboseCommand command)
    {
    }
}

/// <summary>A message with files attached to it.</summary>
public record FilesAttached;

public class FilesAttachedHandler
{
    public void Handle(FilesAttached command, IMessageAttachments attachments)
    {
    }
}

/// <summary>A Result type registered with UseResultType</summary>
public record OperationResult(bool Succeeded, object? Value, string[] Errors)
{
    public static OperationResult Ok(object? value = null) => new(true, value, []);
    public static OperationResult Fail(string error) => new(false, null, [error]);
}

/// <summary>Checked by a Before method returning an <see cref="OperationResult" />.</summary>
public record CheckedOperation(int Amount);

/// <summary>Cascaded out of a successful <see cref="OperationResult" />.</summary>
public record OperationDone(int Amount);

public class CheckedOperationHandler
{
    public OperationResult Before(CheckedOperation command) =>
        command.Amount > 0 ? OperationResult.Ok() : OperationResult.Fail("Amount must be positive");

    public OperationResult Handle(CheckedOperation command) => OperationResult.Ok(new OperationDone(command.Amount));
}

// -----------------------------------------------------------------------------
// GH-6753: sagas on the lightweight saga tables of a relational message store, rendered
// by Wolverine.Core.FSharpTests from a host persisting messages with SQLite.
// -----------------------------------------------------------------------------

/// <summary>Starts a <see cref="LightweightOrderSaga" />.</summary>
public record StartLightweightOrder(Guid Id);

/// <summary>Continues a <see cref="LightweightOrderSaga" />.</summary>
public record PackLightweightOrder(Guid LightweightOrderSagaId);

/// <summary>Finishes a <see cref="LightweightOrderSaga" />.</summary>
public record ShipLightweightOrder(Guid LightweightOrderSagaId);

/// <summary>A saga kept in the lightweight saga tables: inserted, updated and deleted.</summary>
public class LightweightOrderSaga : Saga
{
    public Guid Id { get; set; }
    public bool Packed { get; set; }

    public static LightweightOrderSaga Start(StartLightweightOrder command) => new() { Id = command.Id };

    public void Handle(PackLightweightOrder command) => Packed = true;

    public void Handle(ShipLightweightOrder command) => MarkCompleted();
}

/// <summary>Starts a <see cref="LightweightResequencer" />.</summary>
public record StartLightweightResequencer(Guid Id);

/// <summary>Handled in order by a <see cref="LightweightResequencer" />.</summary>
public record LightweightStep(Guid LightweightResequencerId, int? Order) : SequencedMessage;

/// <summary>A resequencer saga, whose handlers are guarded by ShouldProceed.</summary>
public class LightweightResequencer : ResequencerSaga<LightweightStep>
{
    public Guid Id { get; set; }
    public int Steps { get; set; }

    public static LightweightResequencer Start(StartLightweightResequencer command) => new() { Id = command.Id };

    public void Handle(LightweightStep step) => Steps++;
}
