using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Persistence.Codegen;
using Wolverine.Util;

namespace Wolverine.Http.Policies;

/// <summary>
/// GH-4180. The HTTP answer to a failed logical deduplication check.
///
/// <para>
/// Unlike a message handler, an HTTP endpoint owes its caller an answer, so a refusal is a status
/// code with a <c>ProblemDetails</c> body rather than a silent discard. This also gives HTTP the
/// request/reply half of idempotency for free: the second caller gets a meaningful response without
/// Wolverine having to store and replay the original one, which is the much larger Stripe-style
/// idempotency-key feature the issue deliberately scoped out.
/// </para>
///
/// <para>
/// 409 Conflict is the default for a duplicate, and 400 for a missing-but-required key. An
/// application that considers a replayed create benign can ask for 200 or 204 instead —
/// see <c>[Deduplicated]</c>'s HTTP options.
/// </para>
/// </summary>
internal class DeduplicationProblemDetailsFrame : AsyncFrame
{
    private readonly Variable _condition;
    private readonly int _statusCode;
    private readonly string _message;
    private readonly Frame? _recordDuplicate;
    private readonly string? _comment;
    private Variable? _httpContext;

    /// <param name="comment">
    ///     The generated comment. GH-5947 writes this frame for a write with no aggregate identity too, which is no
    ///     deduplication check.
    /// </param>
    public DeduplicationProblemDetailsFrame(Variable condition, int statusCode, string message,
        Frame? recordDuplicate = null, string? comment = null)
    {
        _condition = condition;
        _statusCode = statusCode;
        _message = message;
        _recordDuplicate = recordDuplicate;
        _comment = comment;
        uses.Add(condition);
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment(_comment ?? $"GH-4180: {_statusCode} for a failed logical deduplication check");
        writer.Write($"BLOCK:if ({_condition.Usage})");
        _recordDuplicate?.GenerateEmbedded(method, writer);

        writer.Write(
            $"await {nameof(HttpHandler.WriteProblems)}({_statusCode}, {_message.ToStringLiteral()}, {_httpContext!.Usage}, null);");
        writer.Write("return;");

        writer.FinishBlock();

        Next?.GenerateCode(method, writer);
    }

    /// <summary>
    ///     GH-6414. The F# form. F# has no early return, so the rest of the chain renders in the <c>else</c> branch.
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment(_comment ?? $"GH-4180: {_statusCode} for a failed logical deduplication check");
        writer.Write($"BLOCK:if {_condition.FSharpUsage} then");
        _recordDuplicate?.GenerateFSharpEmbedded(method, writer);
        writer.Write(
            $"do! this.{nameof(HttpHandler.WriteProblems)}({_statusCode}, {_message.ToStringLiteral()}, {_httpContext!.FSharpUsage}, null)");
        writer.FinishBlock();

        writer.Write("BLOCK:else");
        if (Next != null)
        {
            Next.GenerateFSharpCode(method, writer);
        }
        else
        {
            writer.Write("()");
        }

        writer.FinishBlock();
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _httpContext = chain.FindVariable(typeof(HttpContext));
        yield return _httpContext;

        foreach (var variable in _recordDuplicate.FindEmbeddedVariables(chain))
        {
            yield return variable;
        }
    }
}

/// <summary>
/// GH-4501. The HTTP failure path for a logical deduplication claim.
///
/// <para>
/// An idempotency key is supposed to mean "this succeeded once", not "this was attempted once". A
/// message handler or a gRPC method only fails by throwing, which the base frame's catch block already
/// compensates for — but an HTTP chain also stops on an error status without throwing: a
/// FluentValidation 400, a <c>ProblemDetails</c> 409 from a <c>Validate</c> method, a
/// <c>[WriteAggregate]</c> 404 on a missing stream. The handler never ran and nothing was written, yet
/// the claim outlived the request; the caller that never saw the failure and retried under the same key
/// was then told "already done" for work that never happened.
/// </para>
///
/// <para>
/// 400 and up, rather than "not 2xx": a 3xx is an answer, not a refusal, and a POST that redirects to
/// the resource it just created has succeeded exactly once and must keep its claim.
/// </para>
/// </summary>
internal class ReleaseDeduplicationIdOnHttpFailureFrame : ReleaseDeduplicationIdOnFailureFrame
{
    private Variable? _httpResponse;
    private Variable? _httpContext;

    // Not the request's token: a caller that hung up on a failure is the one that will retry, and a cancelled
    // release would leave its claim in place.
    public ReleaseDeduplicationIdOnHttpFailureFrame(Variable deduplicationId, Type? ancillaryStoreMarker)
        : base(deduplicationId, ancillaryStoreMarker,
            cancellationUsage: $"{typeof(CancellationToken).FullNameInCode()}.{nameof(CancellationToken.None)}")
    {
    }

    // Or the endpoint never ran: middleware ended the request early, even with a success code.
    protected override string BuildReleaseCondition()
    {
        var ran = $"{typeof(HttpHandler).FullNameInCode()}.{nameof(HttpHandler.DeduplicatedEndpointRan)}({_httpContext!.Usage})";
        return $"({ThrewFlag} || {_httpResponse!.Usage}.{nameof(HttpResponse.StatusCode)} >= 400 || !{ran})";
    }

    /// <summary>
    /// GH-4547. The finally alone is too late: WriteProblems flushes the failure response and only then
    /// does the finally run the DELETE, so a prompt retry under the same key can beat the release and be
    /// refused as a duplicate for work that never happened. Registering an OnStarting callback here --
    /// before the try, so the claim already exists -- closes the window, because those callbacks are
    /// awaited before the response headers go out. The finally stays for the paths where no response ever
    /// starts.
    /// </summary>
    protected override void writeBeforeTry(ISourceWriter writer)
    {
        writer.WriteComment("GH-4547: release the claim BEFORE a failure response is flushed to the caller");
        writer.Write(
            $"{typeof(HttpHandler).FullNameInCode()}.{nameof(HttpHandler.ReleaseDeduplicationClaimBeforeFailureResponse)}({_httpContext!.Usage}, {DeduplicatorUsage}, {DeduplicationId.Usage}, {AncillaryStoreMarkerUsage});");
    }

    /// <summary>GH-6414. The F# release condition on a path that did not throw: an error status, or the endpoint never ran</summary>
    protected override string BuildFSharpReleaseConditionWithoutThrow()
    {
        var ran = $"{typeof(HttpHandler).FSharpName()}.{nameof(HttpHandler.DeduplicatedEndpointRan)}({_httpContext!.FSharpUsage})";
        return $"({_httpResponse!.FSharpUsage}.{nameof(HttpResponse.StatusCode)} >= 400 || not ({ran}))";
    }

    /// <summary>GH-6414. The F# form of <see cref="writeBeforeTry" /></summary>
    protected override void writeFSharpBeforeTry(ISourceWriter writer)
    {
        writer.WriteComment("GH-4547: release the claim BEFORE a failure response is flushed to the caller");
        writer.Write(
            $"{typeof(HttpHandler).FSharpName()}.{nameof(HttpHandler.ReleaseDeduplicationClaimBeforeFailureResponse)}({_httpContext!.FSharpUsage}, {FSharpDeduplicatorUsage}, {DeduplicationId.FSharpUsage}, {FSharpAncillaryStoreMarkerUsage})");
    }

    protected override IEnumerable<Variable> FindAdditionalVariables(IMethodVariables chain)
    {
        _httpResponse = chain.FindVariable(typeof(HttpResponse));
        yield return _httpResponse;

        _httpContext = chain.FindVariable(typeof(HttpContext));
        yield return _httpContext;
    }
}

/// <summary>
/// GH-4180. Bare status-code variant, for applications that treat a replayed request as benign and
/// want a 200 or 204 with no body rather than a 409 with a problem document.
/// </summary>
internal class DeduplicationStatusCodeFrame : SyncFrame
{
    private readonly Variable _condition;
    private readonly int _statusCode;
    private readonly Frame? _recordDuplicate;
    private Variable? _httpResponse;

    public DeduplicationStatusCodeFrame(Variable condition, int statusCode, Frame? recordDuplicate = null)
    {
        _condition = condition;
        _statusCode = statusCode;
        _recordDuplicate = recordDuplicate;
        uses.Add(condition);
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment($"GH-4180: {_statusCode} for an already-handled logical deduplication id");
        writer.Write($"BLOCK:if ({_condition.Usage})");
        _recordDuplicate?.GenerateEmbedded(method, writer);
        writer.Write($"{_httpResponse!.Usage}.{nameof(HttpResponse.StatusCode)} = {_statusCode};");

        if (method.AsyncMode == AsyncMode.ReturnCompletedTask)
        {
            writer.Write($"return {typeof(Task).FullNameInCode()}.{nameof(Task.CompletedTask)};");
        }
        else
        {
            writer.Write("return;");
        }

        writer.FinishBlock();

        Next?.GenerateCode(method, writer);
    }

    /// <summary>
    ///     GH-6414. The F# form. F# has no early return, so the rest of the chain renders in the <c>else</c> branch.
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var abort = Wolverine.Configuration.FSharpEmitHelpers.AbortExpression(method);

        writer.WriteComment($"GH-4180: {_statusCode} for an already-handled logical deduplication id");
        writer.Write($"BLOCK:if {_condition.FSharpUsage} then");
        _recordDuplicate?.GenerateFSharpEmbedded(method, writer);
        writer.Write($"{_httpResponse!.FSharpUsage}.{nameof(HttpResponse.StatusCode)} <- {_statusCode}");
        writer.Write(abort);
        writer.FinishBlock();

        writer.Write("BLOCK:else");
        if (Next != null)
        {
            Next.GenerateFSharpCode(method, writer);
        }
        else
        {
            writer.Write(abort);
        }

        writer.FinishBlock();
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _httpResponse = chain.FindVariable(typeof(HttpResponse));
        yield return _httpResponse;

        foreach (var variable in _recordDuplicate.FindEmbeddedVariables(chain))
        {
            yield return variable;
        }
    }
}

internal class RecordHttpDeduplicationOutcomeFrame : SyncFrame
{
    private readonly DeduplicatedExecutionOutcome _outcome;
    private Variable? _httpContext;

    public RecordHttpDeduplicationOutcomeFrame(DeduplicatedExecutionOutcome outcome)
    {
        _outcome = outcome;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(
            $"{typeof(HttpHandler).FullNameInCode()}.{nameof(HttpHandler.RecordDeduplicationOutcome)}({_httpContext!.Usage}, {typeof(DeduplicatedExecutionOutcome).FullNameInCode()}.{_outcome});");

        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6414. The F# form of <see cref="GenerateCode" /></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(
            $"{typeof(HttpHandler).FSharpName()}.{nameof(HttpHandler.RecordDeduplicationOutcome)}({_httpContext!.FSharpUsage}, {typeof(DeduplicatedExecutionOutcome).FSharpName()}.{_outcome})");

        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _httpContext = chain.FindVariable(typeof(HttpContext));
        yield return _httpContext;
    }
}
