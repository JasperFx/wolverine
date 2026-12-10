using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;

namespace Wolverine.Persistence.Codegen;

/// <summary>
/// Renders a <see cref="DeduplicationRequirement.Window" /> into a generated claim call. Every claim frame,
/// core and provider alike, goes through here so the chains agree on the overload they call.
/// </summary>
internal static class DeduplicationWindowRendering
{
    /// <summary>
    /// The window argument plus its trailing separator, or nothing at all when the chain uses the host-wide
    /// window. Nothing, rather than <c>null</c>, so a chain without a window keeps calling the original
    /// overload and its generated code is unchanged.
    /// </summary>
    public static string ArgumentFor(TimeSpan? window)
        => window.HasValue
            ? $"{typeof(TimeSpan).FullNameInCode()}.{nameof(TimeSpan.FromTicks)}({window.Value.Ticks}), "
            : string.Empty;

    /// <summary>
    /// GH-6414. The F# form of <see cref="ArgumentFor" />: an explicit <c>Nullable&lt;TimeSpan&gt;</c>, so F# picks
    /// the overload that takes the window, and an <c>L</c> on the ticks.
    /// </summary>
    public static string FSharpArgumentFor(TimeSpan? window)
        => window.HasValue ? $"{FSharpWindow(window)}, " : string.Empty;

    /// <summary>GH-6414. The window as an F# <c>Nullable&lt;TimeSpan&gt;</c> expression, empty when there is none</summary>
    public static string FSharpWindow(TimeSpan? window)
        => window.HasValue
            ? $"System.Nullable<System.TimeSpan>(System.TimeSpan.{nameof(TimeSpan.FromTicks)}({window.Value.Ticks}L))"
            : "System.Nullable<System.TimeSpan>()";

    /// <summary>GH-6414. F#'s <c>typeof&lt;T&gt;</c> for an ancillary store marker, or <c>null</c></summary>
    public static string FSharpMarker(Type? ancillaryStoreMarker)
        => ancillaryStoreMarker == null ? "null" : $"typeof<{ancillaryStoreMarker.FSharpName()}>";
}

internal static class EmbeddedDeduplicationOutcomeFrame
{
    public static void GenerateEmbedded(this Frame frame, GeneratedMethod method, ISourceWriter writer)
    {
        frame.Next = null;
        frame.GenerateCode(method, writer);
    }

    public static IEnumerable<Variable> FindEmbeddedVariables(this Frame? frame, IMethodVariables chain)
        => frame?.FindVariables(chain) ?? [];

    /// <summary>GH-6414. The F# form of <see cref="GenerateEmbedded" /></summary>
    public static void GenerateFSharpEmbedded(this Frame frame, GeneratedMethod method, ISourceWriter writer)
    {
        frame.Next = null;
        frame.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
/// GH-4180. Tests whether a required logical deduplication id is absent, producing the
/// <c>bool</c> that the chain-specific stop condition branches on.
///
/// <para>
/// Emitted only when <see cref="DeduplicationRequirement.Required" /> is set. When it is not, a
/// missing id simply means "this message is not deduplicated", and no test is generated at all.
/// </para>
/// </summary>
internal class DeduplicationIdMissingFrame : SyncFrame
{
    private readonly Variable _deduplicationId;

    public DeduplicationIdMissingFrame(Variable deduplicationId)
    {
        _deduplicationId = deduplicationId;
        Variable = new Variable(typeof(bool), "missingDeduplicationId", this);
    }

    public Variable Variable { get; }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(
            $"var {Variable.Usage} = string.IsNullOrWhiteSpace({_deduplicationId.Usage});");
        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6414. The F# form of <see cref="GenerateCode" /></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"let {Variable.Usage} = System.String.IsNullOrWhiteSpace({_deduplicationId.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        yield return _deduplicationId;
    }
}

/// <summary>
/// GH-4180. Claims the logical deduplication id, producing the <c>bool</c> that says whether this
/// execution is a duplicate.
///
/// <para>
/// The claim is an INSERT that either succeeds or trips a unique constraint — never a SELECT
/// followed by an INSERT. That distinction is the whole feature: the motivating duplicates are
/// concurrent (an operator double-click, two nodes replaying the same schedule), and a
/// check-then-act would let both through while passing every single-threaded test written against
/// it. See <see cref="Durability.IDeduplicationStore.TryClaimAsync" />.
/// </para>
///
/// <para>
/// When the id is optional and absent, the claim is skipped and execution continues — the emitted
/// guard is <c>if (!string.IsNullOrWhiteSpace(id))</c> rather than an unconditional call, so
/// unkeyed traffic on a mixed stream costs no database round trip at all.
/// </para>
/// </summary>
internal class ClaimDeduplicationIdFrame : AsyncFrame
{
    private readonly Variable _deduplicationId;
    private readonly Type? _ancillaryStoreMarker;
    private readonly string? _deduplicatorUsage;
    private readonly string? _cancellationUsage;
    private readonly TimeSpan? _window;
    private Variable? _deduplicator;
    private Variable? _cancellation;
    private Variable? _envelope;

    /// <param name="deduplicatorUsage">
    /// Explicit expression for the <see cref="IMessageDeduplicator" />, or null to resolve it as an
    /// ordinary chain variable. Wolverine's gRPC codegen supplies one: it composes generated service
    /// types out of explicit <c>InjectedField</c>s rather than the container-driven variable sources
    /// that handler and HTTP chains use, so a <c>FindVariable</c> there would come up empty.
    /// </param>
    /// <param name="cancellationUsage">
    /// Explicit expression for the cancellation token, or null to resolve it as a chain variable.
    /// gRPC supplies <c>context.CancellationToken</c> for the same reason.
    /// </param>
    /// <param name="window">
    /// The chain's <see cref="DeduplicationRequirement.Window" />, or null for the host-wide window.
    /// </param>
    public ClaimDeduplicationIdFrame(Variable deduplicationId, Type? ancillaryStoreMarker,
        string? deduplicatorUsage = null, string? cancellationUsage = null, TimeSpan? window = null)
    {
        _deduplicationId = deduplicationId;
        _ancillaryStoreMarker = ancillaryStoreMarker;
        _deduplicatorUsage = deduplicatorUsage;
        _cancellationUsage = cancellationUsage;
        _window = window;
        Variable = new Variable(typeof(bool), "isDuplicateMessage", this);
    }

    private string deduplicatorUsage => _deduplicatorUsage ?? _deduplicator!.Usage;
    private string cancellationUsage => _cancellationUsage ?? _cancellation!.Usage;

    /// <summary>
    /// <see langword="true" /> when this execution must be refused as a duplicate. Deliberately phrased
    /// as "is duplicate" rather than "was claimed" so the generated stop condition reads
    /// <c>if (isDuplicateMessage)</c>, matching every other stop condition in the codebase.
    /// </summary>
    public Variable Variable { get; }

    /// <summary>
    /// D1. Claim on behalf of the <see cref="Envelope" /> being handled, so a copy of the same envelope can take
    /// over a claim its earlier attempt stranded (see <see cref="Durability.IEnvelopeAwareDeduplicationStore" />).
    /// Only message handler chains have an envelope to hand; HTTP and gRPC chains leave this off and generate
    /// exactly what they always did.
    /// </summary>
    public bool ClaimForEnvelope { get; init; }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var marker = _ancillaryStoreMarker == null
            ? "null"
            : $"typeof({_ancillaryStoreMarker.FullNameInCode()})";

        writer.Write($"var {Variable.Usage} = false;");
        writer.Write($"BLOCK:if (!string.IsNullOrWhiteSpace({_deduplicationId.Usage}))");

        if (ClaimForEnvelope)
        {
            var window = _window.HasValue
                ? $"{typeof(TimeSpan).FullNameInCode()}.{nameof(TimeSpan.FromTicks)}({_window.Value.Ticks})"
                : "null";

            writer.Write(
                $"{Variable.Usage} = !(await {typeof(MessageDeduplicatorExtensions).FullNameInCode()}.{nameof(MessageDeduplicatorExtensions.TryClaimForEnvelopeAsync)}({deduplicatorUsage}, {_deduplicationId.Usage}, {_envelope!.Usage}, {window}, {marker}, {cancellationUsage}).ConfigureAwait(false));");
        }
        else
        {
            writer.Write(
                $"{Variable.Usage} = !(await {deduplicatorUsage}.{nameof(IMessageDeduplicator.TryClaimAsync)}({_deduplicationId.Usage}, {DeduplicationWindowRendering.ArgumentFor(_window)}{marker}, {cancellationUsage}).ConfigureAwait(false));");
        }

        writer.FinishBlock();

        Next?.GenerateCode(method, writer);
    }

    /// <summary>
    /// GH-6414. The F# form: the claim is one expression, so an absent optional id answers "claimed" without a round
    /// trip, and the duplicate flag is its negation.
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var marker = DeduplicationWindowRendering.FSharpMarker(_ancillaryStoreMarker);
        var deduplicator = _deduplicatorUsage ?? _deduplicator!.FSharpUsage;
        var cancellation = _cancellationUsage ?? _cancellation!.FSharpUsage;

        var claim = ClaimForEnvelope
            ? $"{typeof(MessageDeduplicatorExtensions).FSharpName()}.{nameof(MessageDeduplicatorExtensions.TryClaimForEnvelopeAsync)}({deduplicator}, {_deduplicationId.FSharpUsage}, {_envelope!.FSharpUsage}, {DeduplicationWindowRendering.FSharpWindow(_window)}, {marker}, {cancellation})"
            : $"{deduplicator}.{nameof(IMessageDeduplicator.TryClaimAsync)}({_deduplicationId.FSharpUsage}, {DeduplicationWindowRendering.FSharpArgumentFor(_window)}{marker}, {cancellation})";

        writer.Write(
            $"let! {Variable.Usage}Claimed = if System.String.IsNullOrWhiteSpace({_deduplicationId.FSharpUsage}) then System.Threading.Tasks.ValueTask<bool>(true) else {claim}");
        writer.Write($"let {Variable.Usage} = not {Variable.Usage}Claimed");

        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        yield return _deduplicationId;

        if (_deduplicatorUsage == null)
        {
            _deduplicator = chain.FindVariable(typeof(IMessageDeduplicator));
            yield return _deduplicator;
        }

        if (_cancellationUsage == null)
        {
            _cancellation = chain.FindVariable(typeof(CancellationToken));
            yield return _cancellation;
        }

        if (ClaimForEnvelope)
        {
            _envelope = chain.FindVariable(typeof(Envelope));
            yield return _envelope;
        }
    }
}

/// <summary>
/// GH-4180. Releases the logical deduplication claim when execution failed, so that a retry is not
/// discarded as a duplicate of its own failed attempt.
///
/// <para>
/// GH-4505. Emitted into every chain whose claim was written by <see cref="IMessageDeduplicator" />,
/// which is to say every chain that does NOT have a store able to write the claim inside the handler's
/// own transaction. That is not the same as "non-transactional": a <c>[Transactional]</c> chain on a
/// plain RDBMS message store still claims on a separate connection, and its first failed attempt would
/// permanently poison the id without this. A chain whose provider supplies
/// <see cref="TransactionalDeduplication" /> instead gets no release frame at all, because a rollback
/// takes the uncommitted claim with it and there is nothing to give back.
/// </para>
///
/// <para>
/// Without this, the first failed attempt permanently poisons the id: every retry is refused as a
/// duplicate, the work is silently never done, and the logs show a successful deduplication rather
/// than a lost message. That is a strictly worse outcome than not having the feature.
/// </para>
/// </summary>
internal class ReleaseDeduplicationIdOnFailureFrame : AsyncFrame
{
    private readonly Variable _deduplicationId;
    private readonly Type? _ancillaryStoreMarker;
    private readonly string? _deduplicatorUsage;
    private readonly string? _cancellationUsage;
    private Variable? _deduplicator;
    private Variable? _cancellation;

    /// <inheritdoc cref="ClaimDeduplicationIdFrame(Variable, Type, string, string, TimeSpan?)" />
    public ReleaseDeduplicationIdOnFailureFrame(Variable deduplicationId, Type? ancillaryStoreMarker,
        string? deduplicatorUsage = null, string? cancellationUsage = null)
    {
        _deduplicationId = deduplicationId;
        _ancillaryStoreMarker = ancillaryStoreMarker;
        _deduplicatorUsage = deduplicatorUsage;
        _cancellationUsage = cancellationUsage;
    }

    private string deduplicatorUsage => _deduplicatorUsage ?? _deduplicator!.Usage;
    private string cancellationUsage => _cancellationUsage ?? _cancellation!.Usage;

    public Frame? RecordClaimKept { get; init; }

    /// <summary>The claimed id, for a subclass that needs it before the try block.</summary>
    protected Variable DeduplicationId => _deduplicationId;

    /// <summary>Usage of the <see cref="IMessageDeduplicator" />, for a subclass emitting its own call.</summary>
    protected string DeduplicatorUsage => deduplicatorUsage;

    /// <summary><c>typeof(...)</c> for the ancillary store, or <c>null</c>, rendered for codegen.</summary>
    protected string AncillaryStoreMarkerUsage => _ancillaryStoreMarker == null
        ? "null"
        : $"typeof({_ancillaryStoreMarker.FullNameInCode()})";

    /// <summary>GH-6414. F# usage of the <see cref="IMessageDeduplicator" />.</summary>
    protected string FSharpDeduplicatorUsage => _deduplicatorUsage ?? _deduplicator!.FSharpUsage;

    /// <summary>GH-6414. F#'s <c>typeof&lt;...&gt;</c> for the ancillary store, or <c>null</c>.</summary>
    protected string FSharpAncillaryStoreMarkerUsage => DeduplicationWindowRendering.FSharpMarker(_ancillaryStoreMarker);

    /// <summary>GH-6414. The F# form of <see cref="writeBeforeTry" /></summary>
    protected virtual void writeFSharpBeforeTry(ISourceWriter writer)
    {
    }

    /// <summary>
    /// GH-6414. The F# release condition on a path that did NOT throw, or null when only a throw releases the claim.
    /// The thrown path releases in the <c>with</c> handler, so the throw flag of <see cref="BuildReleaseCondition" /> has
    /// no F# counterpart.
    /// </summary>
    protected virtual string? BuildFSharpReleaseConditionWithoutThrow() => null;

    /// <summary>
    /// GH-4547. Hook for a chain type whose failure response is FLUSHED before this frame's finally can
    /// run, and which therefore has to arrange the compensating release earlier. Emitted immediately
    /// before the try block, so the claim already exists.
    /// </summary>
    protected virtual void writeBeforeTry(ISourceWriter writer)
    {
    }

    /// <summary>
    /// Name of the <c>bool</c> the generated code sets when execution threw. Chain types that can fail
    /// without throwing widen the release test around it — see <see cref="BuildReleaseCondition" />.
    /// </summary>
    protected const string ThrewFlag = "deduplicatedExecutionThrew";

    /// <summary>GH-6414. Name of the exception the F# <c>with</c> handler catches, in place of <see cref="ThrewFlag" />.</summary>
    protected const string FSharpExceptionName = "deduplicatedExecutionException";

    /// <summary>
    /// The condition under which the claim is given back. A throw is the only failure a message handler
    /// or a gRPC method has; HTTP endpoints also stop on an error status without throwing, and override
    /// this to say so. GH-4501.
    /// </summary>
    protected virtual string BuildReleaseCondition() => ThrewFlag;

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var marker = _ancillaryStoreMarker == null
            ? "null"
            : $"typeof({_ancillaryStoreMarker.FullNameInCode()})";

        // try/catch/finally rather than a bare catch, because the failures this compensates for are not
        // all exceptions: an HTTP chain refused by a ProblemDetails 400 or a 404 on a missing aggregate
        // leaves through a plain `return`, which a catch block never sees. The flag carries the throw
        // case into the same finally, where `return` lands too.
        //
        // `throw;` rather than `throw e;` so the original stack trace survives to the error policies --
        // this frame compensates for a failure, it does not handle one, and swallowing here would turn
        // every handler exception into a silent success.
        writeBeforeTry(writer);

        writer.Write($"var {ThrewFlag} = false;");
        writer.Write("BLOCK:try");
        Next?.GenerateCode(method, writer);
        writer.FinishBlock();

        writer.Write("BLOCK:catch");
        writer.Write($"{ThrewFlag} = true;");
        writer.Write("throw;");
        writer.FinishBlock();

        writer.Write("BLOCK:finally");
        writer.Write(
            $"BLOCK:if ({BuildReleaseCondition()} && !string.IsNullOrWhiteSpace({_deduplicationId.Usage}))");
        writer.Write(
            $"await {deduplicatorUsage}.{nameof(IMessageDeduplicator.ReleaseAsync)}({_deduplicationId.Usage}, {marker}, {cancellationUsage}).ConfigureAwait(false);");
        writer.FinishBlock();

        if (RecordClaimKept != null)
        {
            writer.Write($"BLOCK:else if (!string.IsNullOrWhiteSpace({_deduplicationId.Usage}))");
            RecordClaimKept.GenerateEmbedded(method, writer);
            writer.FinishBlock();
        }

        writer.FinishBlock();
    }

    /// <summary>
    /// GH-6414. The F# form. A computation expression's <c>try ... finally</c> cannot <c>do!</c> (FS0793), so C#'s
    /// finally is split into the two paths it covers, as <c>ReleaseUnansweredDeduplicatedResponseFrame</c> does:
    /// the normal path, every early exit included, ends the <c>try</c> body with the release guard (an aborting frame
    /// renders the rest of the chain in its own <c>else</c>, so execution falls through to it), and the throwing path
    /// releases in a <c>with</c> handler that rethrows through <c>ExceptionDispatchInfo</c>, since <c>reraise()</c> is
    /// illegal inside a computation expression (FS0413).
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var id = _deduplicationId.FSharpUsage;
        var cancellation = _cancellationUsage ?? _cancellation!.FSharpUsage;
        var release =
            $"do! {FSharpDeduplicatorUsage}.{nameof(IMessageDeduplicator.ReleaseAsync)}({id}, {FSharpAncillaryStoreMarkerUsage}, {cancellation})";

        writeFSharpBeforeTry(writer);

        writer.Write("BLOCK:try");
        if (Next != null)
        {
            Next.GenerateFSharpCode(method, writer);
        }
        else
        {
            writer.Write("()");
        }

        var condition = BuildFSharpReleaseConditionWithoutThrow();
        if (condition != null)
        {
            writer.Write($"BLOCK:if {condition} && not (System.String.IsNullOrWhiteSpace({id})) then");
            writer.Write(release);
            writer.FinishBlock();

            if (RecordClaimKept != null)
            {
                writer.Write($"BLOCK:elif not (System.String.IsNullOrWhiteSpace({id})) then");
                RecordClaimKept.GenerateFSharpEmbedded(method, writer);
                writer.FinishBlock();
            }
        }
        else if (RecordClaimKept != null)
        {
            writer.Write($"BLOCK:if not (System.String.IsNullOrWhiteSpace({id})) then");
            RecordClaimKept.GenerateFSharpEmbedded(method, writer);
            writer.FinishBlock();
        }

        writer.FinishBlock();

        writer.Write($"BLOCK:with {FSharpExceptionName} ->");
        writer.Write($"BLOCK:if not (System.String.IsNullOrWhiteSpace({id})) then");
        writer.Write(release);
        writer.FinishBlock();
        writer.Write(
            $"{typeof(System.Runtime.ExceptionServices.ExceptionDispatchInfo).FSharpName()}.Capture({FSharpExceptionName}).Throw()");
        writer.FinishBlock();
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        yield return _deduplicationId;

        if (_deduplicatorUsage == null)
        {
            _deduplicator = chain.FindVariable(typeof(IMessageDeduplicator));
            yield return _deduplicator;
        }

        if (_cancellationUsage == null)
        {
            _cancellation = chain.FindVariable(typeof(CancellationToken));
            yield return _cancellation;
        }

        foreach (var variable in FindAdditionalVariables(chain))
        {
            yield return variable;
        }

        foreach (var variable in RecordClaimKept.FindEmbeddedVariables(chain))
        {
            yield return variable;
        }
    }

    /// <summary>
    /// Hook for a subclass whose <see cref="BuildReleaseCondition" /> reads something else in the chain.
    /// </summary>
    protected virtual IEnumerable<Variable> FindAdditionalVariables(IMethodVariables chain)
        => Array.Empty<Variable>();
}
