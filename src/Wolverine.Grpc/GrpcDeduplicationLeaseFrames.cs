using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Persistence;
using Wolverine.Persistence.Codegen;

namespace Wolverine.Grpc;

/// <summary>
/// GH-6809. Renders a lease or window into a generated call: <c>System.TimeSpan.FromTicks(...)</c>, or <c>null</c>.
/// </summary>
internal static class GrpcDeduplicationLeaseRendering
{
    public static string Render(TimeSpan? value)
        => value.HasValue
            ? $"{typeof(TimeSpan).FullNameInCode()}.{nameof(TimeSpan.FromTicks)}({value.Value.Ticks})"
            : "null";

    public static string Marker(Type? ancillaryStoreMarker)
        => ancillaryStoreMarker == null ? "null" : $"typeof({ancillaryStoreMarker.FullNameInCode()})";
}

/// <summary>
/// GH-6809. The claim a gRPC <c>[Deduplicated]</c> method makes: on a lease, through
/// <see cref="MessageDeduplicatorExtensions.TryClaimWithLeaseAsync" />, which is the ordinary claim for the whole
/// window when no lease applies. Produces the same <c>isDuplicateMessage</c> flag
/// <see cref="ClaimDeduplicationIdFrame" /> does, so the refusal that follows is unchanged.
/// </summary>
/// <remarks>
/// Takes the deduplicator and the cancellation token as expressions for the reason
/// <see cref="ClaimDeduplicationIdFrame" /> documents: gRPC service types are built from injected fields.
/// </remarks>
internal class ClaimGrpcDeduplicationIdWithLeaseFrame : AsyncFrame
{
    private readonly Variable _deduplicationId;
    private readonly Type? _ancillaryStoreMarker;
    private readonly string _deduplicatorUsage;
    private readonly string _cancellationUsage;
    private readonly TimeSpan? _lease;
    private readonly TimeSpan? _window;

    public ClaimGrpcDeduplicationIdWithLeaseFrame(Variable deduplicationId, Type? ancillaryStoreMarker,
        string deduplicatorUsage, string cancellationUsage, TimeSpan? lease, TimeSpan? window)
    {
        _deduplicationId = deduplicationId;
        _ancillaryStoreMarker = ancillaryStoreMarker;
        _deduplicatorUsage = deduplicatorUsage;
        _cancellationUsage = cancellationUsage;
        _lease = lease;
        _window = window;
        Variable = new Variable(typeof(bool), "isDuplicateMessage", this);
    }

    /// <summary><see langword="true" /> when this call must be refused as a duplicate.</summary>
    public Variable Variable { get; }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-6809: claim the key on a lease, extended to the deduplication window on success");
        writer.Write($"var {Variable.Usage} = false;");
        writer.Write($"BLOCK:if (!string.IsNullOrWhiteSpace({_deduplicationId.Usage}))");
        writer.Write(
            $"{Variable.Usage} = !(await {typeof(MessageDeduplicatorExtensions).FullNameInCode()}.{nameof(MessageDeduplicatorExtensions.TryClaimWithLeaseAsync)}({_deduplicatorUsage}, {_deduplicationId.Usage}, {GrpcDeduplicationLeaseRendering.Render(_lease)}, {GrpcDeduplicationLeaseRendering.Render(_window)}, {GrpcDeduplicationLeaseRendering.Marker(_ancillaryStoreMarker)}, {_cancellationUsage}).ConfigureAwait(false));");
        writer.FinishBlock();

        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6893</summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-6809: claim the key on a lease, extended to the deduplication window on success");
        writer.Write($"let mutable {Variable.Usage} = false");
        writer.Write($"BLOCK:if not (System.String.IsNullOrWhiteSpace({_deduplicationId.FSharpUsage})) then");
        writer.Write(
            $"let! {Variable.Usage}_Claimed = {typeof(MessageDeduplicatorExtensions).FSharpName()}.{nameof(MessageDeduplicatorExtensions.TryClaimWithLeaseAsync)}({_deduplicatorUsage}, {_deduplicationId.FSharpUsage}, {DeduplicationWindowRendering.FSharpWindow(_lease)}, {DeduplicationWindowRendering.FSharpWindow(_window)}, {DeduplicationWindowRendering.FSharpMarker(_ancillaryStoreMarker)}, {_cancellationUsage})");
        writer.Write($"{Variable.Usage} <- not {Variable.Usage}_Claimed");
        writer.FinishBlock();

        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        yield return _deduplicationId;
    }
}

/// <summary>
/// GH-6809. Written where a call that succeeded keeps its claim: extends a leased claim to the deduplication window,
/// through <see cref="MessageDeduplicatorExtensions.ExtendLeasedClaimAsync" />, then writes whatever else the kept
/// claim records (the outcome count). Only ever embedded in the release frame's <c>finally</c>.
/// </summary>
internal class ExtendGrpcDeduplicationLeaseFrame : SyncFrame
{
    private readonly Variable _deduplicationId;
    private readonly Type? _ancillaryStoreMarker;
    private readonly string _deduplicatorUsage;
    private readonly TimeSpan? _lease;
    private readonly TimeSpan? _window;
    private readonly Frame? _then;

    public ExtendGrpcDeduplicationLeaseFrame(Variable deduplicationId, Type? ancillaryStoreMarker,
        string deduplicatorUsage, TimeSpan? lease, TimeSpan? window, Frame? then)
    {
        _deduplicationId = deduplicationId;
        _ancillaryStoreMarker = ancillaryStoreMarker;
        _deduplicatorUsage = deduplicatorUsage;
        _lease = lease;
        _window = window;
        _then = then;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(
            $"await {typeof(MessageDeduplicatorExtensions).FullNameInCode()}.{nameof(MessageDeduplicatorExtensions.ExtendLeasedClaimAsync)}({_deduplicatorUsage}, {_deduplicationId.Usage}, {GrpcDeduplicationLeaseRendering.Render(_lease)}, {GrpcDeduplicationLeaseRendering.Render(_window)}, {GrpcDeduplicationLeaseRendering.Marker(_ancillaryStoreMarker)}).ConfigureAwait(false);");

        _then?.GenerateEmbedded(method, writer);

        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6893</summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(
            $"do! {typeof(MessageDeduplicatorExtensions).FSharpName()}.{nameof(MessageDeduplicatorExtensions.ExtendLeasedClaimAsync)}({_deduplicatorUsage}, {_deduplicationId.FSharpUsage}, {DeduplicationWindowRendering.FSharpWindow(_lease)}, {DeduplicationWindowRendering.FSharpWindow(_window)}, {DeduplicationWindowRendering.FSharpMarker(_ancillaryStoreMarker)})");

        _then?.GenerateFSharpEmbedded(method, writer);

        Next?.GenerateFSharpCode(method, writer);
    }

    // The id is already a dependency of the release frame this is embedded in
    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
        => _then.FindEmbeddedVariables(chain);
}
